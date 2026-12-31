import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { confirmGraphMembership, getGraphMembershipTargets, previewGraphMembership, type GraphFile, type GraphMembershipPreview, type GraphMembershipTarget, type GraphMembershipAction, type GraphMembership } from "~/api/media/resourceGraph"
import { UiAlert, UiButton, UiCheckbox, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"

const errors = new Set(["resource_graph_writes_closed", "resource_graph_protected", "resource_graph_unauthorized",
  "resource_graph_busy", "resource_graph_owner_changed", "resource_graph_session_changed", "resource_graph_request_conflict",
  "resource_graph_preview_changed", "resource_graph_confirmation_changed", "resource_graph_limit", "resource_graph_invalid",
  "resource_graph_membership_exists", "resource_graph_target_unverified", "resource_graph_target_visibility_conflict",
  "resource_graph_target_changed", "resource_graph_membership_source_unverified", "resource_graph_source_changed",
  "resource_graph_receipt_review_required", "resource_graph_membership_changed", "resource_graph_scope_unchanged", "resource_graph_primary_remove_requires_transfer"])

export default defineComponent({
  name: "ResourceGraphMembershipDialog",
  props: {
    itemId: { type: Number, required: true },
    files: { type: Array as PropType<GraphFile[]>, required: true },
    operation: { type: String as PropType<GraphMembershipAction>, default: "include" },
    membership: { type: Object as PropType<GraphMembership | null>, default: null },
    onClose: { type: Function, required: true },
    onChanged: { type: Function, required: true },
  },
  setup(props) {
    const tr = (key: string) => t("media.resource_graph." + key)
    const errorText = (reason?: string | null) => tr(errors.has(reason ?? "") ? reason! : "load_failed")
    const targets = ref<GraphMembershipTarget[]>([])
    const targetId = ref(0)
    const mode = ref<"" | "metadata_only" | "explicit_sources">("")
    const chosen = ref<Set<number>>(new Set())
    const preview = ref<GraphMembershipPreview | null>(null)
    const pending = ref<{ previewId: string; requestId: string; token: string; item: number; action: GraphMembershipAction } | null>(null)
    const busy = ref(false)
    const completed = ref(false)
    const fixed = computed(() => props.operation !== "include")
    const removing = computed(() => props.operation === "remove")
    const title = computed(() => tr(removing.value ? "remove_library" : fixed.value ? "change_scope" : "include_library"))
    const error = ref("")
    const notice = ref("")
    const noticeType = ref<"success" | "warning">("success")
    let seq = 0
    const eligibleFiles = computed(() => props.files.filter(f => f.resourceId && f.availability === "Available"))
    const locked = computed(() => busy.value || !!pending.value)
    const target = computed(() => targets.value.find(x => x.libraryId === targetId.value))
    const valid = computed(() => !completed.value && targetId.value > 0 && (removing.value ||
      ((fixed.value || !!target.value && !target.value.reason) &&
      (mode.value === "metadata_only" || mode.value === "explicit_sources" && chosen.value.size > 0 && chosen.value.size <= 16))))

    const reset = () => { targetId.value = props.membership?.libraryId ?? 0; mode.value = ""; chosen.value = new Set(); preview.value = null }
    async function load() {
      if (pending.value) return
      const generation = ++seq
      const token = getToken()
      busy.value = true; error.value = ""; targets.value = []; reset()
      if (fixed.value) { busy.value = false; return }
      try {
        const result = await getGraphMembershipTargets(props.itemId)
        if (generation !== seq || token !== getToken()) return
        if (result.code === 200 && result.data?.visibility === "shadow_only") targets.value = result.data.targets
        else error.value = errorText(result.message)
      } catch { if (generation === seq) error.value = tr("load_failed") }
      finally { if (generation === seq) busy.value = false }
    }
    void load()
    watch(getToken, () => {
      seq++; pending.value = null; busy.value = false; completed.value = false
      noticeType.value = "warning"; notice.value = tr("resource_graph_session_changed")
      void load()
    })
    onBeforeUnmount(() => { seq++ })
    const close = () => { if (!locked.value) props.onClose() }
    function changed() { preview.value = null; error.value = ""; notice.value = "" }
    function setTarget(value: string | number | undefined) {
      if (locked.value || completed.value || fixed.value) return
      targetId.value = Number(value) || 0; changed()
    }
    function setMode(value: string | number | undefined) {
      if (locked.value || completed.value || (value !== "metadata_only" && value !== "explicit_sources")) return
      mode.value = value; chosen.value = new Set(); changed()
    }
    function toggle(fileId: number, selected: boolean) {
      if (locked.value || completed.value || !eligibleFiles.value.some(x => x.fileId === fileId)) return
      const next = new Set(chosen.value)
      if (selected) { if (next.size >= 16) return; next.add(fileId) } else next.delete(fileId)
      chosen.value = next; changed()
    }
    async function makePreview() {
      if (locked.value || !valid.value) return
      const generation = ++seq
      const token = getToken()
      const files = removing.value || mode.value === "metadata_only" ? [] : [...chosen.value].sort((a,b)=>a-b)
      preview.value = null; error.value = ""; notice.value = ""; busy.value = true
      try {
        const result = await previewGraphMembership(props.itemId, targetId.value, files, props.operation)
        if (generation !== seq || token !== getToken()) return
        if (result.code === 200 && result.data?.visibility === "shadow_only" &&
            result.data.itemId === props.itemId && result.data.targetLibraryId === targetId.value &&
            result.data.mode === (removing.value ? "remove" : mode.value) &&
            (props.operation === "include" ? result.data.operation === "include" || result.data.operation === "reinclude" : result.data.operation === props.operation) && JSON.stringify(result.data.sources.map(x => x.fileId).sort((a,b)=>a-b)) === JSON.stringify(files))
          preview.value = result.data
        else error.value = errorText(result.message)
      } catch { if (generation === seq) error.value = tr("load_failed") }
      finally { if (generation === seq) busy.value = false }
    }
    async function confirm() {
      if (busy.value || !preview.value) return
      if (pending.value && pending.value.token !== getToken()) { error.value = tr("resource_graph_session_changed"); return }
      const command = pending.value ?? { previewId: preview.value.previewId, requestId: crypto.randomUUID(), token: getToken(), item: props.itemId, action: props.operation }
      const generation = ++seq
      pending.value = command; busy.value = true; error.value = ""; notice.value = ""
      try {
        const result = await confirmGraphMembership(command.item, command.previewId, command.requestId, command.action)
        if (seq !== generation || command.token !== getToken()) return
        if (result.code === 200 && result.data?.itemId === command.item && result.data.libraryId === preview.value?.targetLibraryId && (!removing.value || result.data.status === "excluded")) {
          pending.value = null; noticeType.value = "success"; notice.value = tr(removing.value ? "membership_removed" : fixed.value ? "scope_changed" : "membership_confirmed")
          await props.onChanged()
          if (fixed.value) { completed.value = true; preview.value = null }
          else await load()
          return
        }
        if (result.code === undefined || result.code >= 500 || result.code === 200) { error.value = tr("unknown_receipt"); return }
        pending.value = null; preview.value = null; error.value = errorText(result.message)
      } catch { if (seq === generation) error.value = tr("unknown_receipt") }
      finally { if (seq === generation) busy.value = false }
    }
    return () => <UiDialog open={true} dismissible={!locked.value} closeOnEscape={!locked.value} onOpenChange={(open: boolean)=>{if(!open)close()}}>
      <UiDialogPortal><UiDialogBackdrop />
        <UiDialogPopup class="ol-resource-graph-dialog" closable={!locked.value}>
          <UiDialogHeader><UiDialogTitle>{title.value}</UiDialogTitle></UiDialogHeader>
          <UiDialogBody><div class="ol-dialog-stack">
            <UiAlert type="info" title={tr(removing.value ? "remove_scope_notice" : "membership_shadow_notice")} closable={false}/>
            {error.value && <UiAlert type="error" title={error.value} closable={false}/>}
            {notice.value && <UiAlert type={noticeType.value} title={notice.value} closable={false}/>}
            {!completed.value && <section class="ol-graph-facts">
              <label>{tr("target_library")}</label>
              {fixed.value ? <div><UiTag>{props.membership?.libraryName ?? "#" + targetId.value}</UiTag><div class="ol-field-help">{tr("current_scope")} {props.membership?.plannedFileIds.length ?? 0}</div></div> : <UiSelect modelValue={targetId.value || undefined} placeholder={tr("select_target")} disabled={locked.value} onUpdate:modelValue={setTarget}>
                {targets.value.map(x=><UiSelectOption key={x.libraryId} value={x.libraryId}
                  label={x.name + " · " + tr(x.private ? "private_library" : "public_library") + (x.reinclude ? " · " + tr("reinclude") : "") + (x.reason ? " · " + errorText(x.reason) : "")}
                  disabled={!!x.reason}/>)}
              </UiSelect>}
              {!removing.value && <><label>{tr("membership_mode")}</label>
              <UiSelect modelValue={mode.value || undefined} placeholder={tr("select_mode")} disabled={locked.value} onUpdate:modelValue={setMode}>
                <UiSelectOption value="metadata_only" label={tr("metadata_only")}/>
                <UiSelectOption value="explicit_sources" label={tr("explicit_sources")}/>
              </UiSelect>
              {mode.value==="explicit_sources" && <div class="ol-dialog-stack">
                {!eligibleFiles.value.length && <div class="ol-field-help">{tr("no_linked_sources")}</div>}
                {eligibleFiles.value.map(file=><div class="ol-graph-source ol-graph-selection" key={file.fileId}>
                  <UiCheckbox aria-label={file.path} modelValue={chosen.value.has(file.fileId)}
                    disabled={locked.value || !chosen.value.has(file.fileId) && chosen.value.size>=16}
                    onUpdate:modelValue={(selected:boolean)=>toggle(file.fileId,selected)}/>
                  <div class="ol-graph-path">{file.path}<div class="ol-field-help">{humanSize(file.size)}</div></div>
                </div>)}
                <div class="ol-field-help">{chosen.value.size}/16</div>
              </div>}
              </>}
              <UiButton loading={busy.value && !pending.value} disabled={locked.value || !valid.value} onClick={()=>void makePreview()}>{tr(removing.value ? "review_removal" : "preview")}</UiButton>
            </section>}
            {preview.value && <section class="ol-graph-facts" data-membership-preview>
              <strong>{tr(removing.value ? "review_removal" : "review")}</strong>
              <div>{tr("primary_library")} <UiTag size="small">{preview.value.primaryLibraryName}</UiTag></div>
              <div>{tr("target_library")} <UiTag size="small">{preview.value.targetLibraryName}</UiTag> {preview.value.targetPrivate != null && " · " + tr(preview.value.targetPrivate ? "private_library" : "public_library")}</div>
              {removing.value ? <div>{tr("current_scope")} {preview.value.plannedSourceCount ?? 0}</div> : <div>{tr(preview.value.mode)}</div>}
              {preview.value.sources.map(s=><div key={s.fileId} class="ol-graph-path">{s.path}</div>)}
              <div class="ol-field-help">{tr("expiry")} {new Date(preview.value.expiresAt).toLocaleTimeString()}</div>
              <div class="ol-field-help">{tr("no_grant")}</div>
            </section>}
          </div></UiDialogBody>
          <UiDialogFooter>
            <UiButton disabled={locked.value} onClick={close}>{t("global.close")}</UiButton>
            {!completed.value && <UiButton disabled={locked.value} onClick={()=>void load()}>{tr("refresh")}</UiButton>}
            {preview.value && <UiButton type="primary" loading={busy.value} disabled={busy.value} onClick={()=>void confirm()}>
              {pending.value && !busy.value ? tr("retry_exact") : tr(removing.value ? "confirm_removal" : fixed.value ? "confirm_scope" : "confirm_inclusion")}
            </UiButton>}
          </UiDialogFooter>
        </UiDialogPopup>
      </UiDialogPortal>
    </UiDialog>
  },
})
