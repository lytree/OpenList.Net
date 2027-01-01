import { computed, defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { confirmGraphAssociation, getResourceGraph, previewGraphAssociation, type GraphPreview, type GraphFile, type GraphStatus, type GraphMembership, type GraphMembershipAction } from "~/api/media/resourceGraph"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiIcon, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { humanSize } from "~/utils/format"
import ResourceGraphMembershipDialog from "./ResourceGraphMembershipDialog"
import ResourceGraphIdentityPanel from "./ResourceGraphIdentityPanel"
import ResourceGraphOwnershipDialog from "./ResourceGraphOwnershipDialog"
import ReaderGrantPanel from "./ReaderGrantPanel"
import PrimaryMetadataPanel from "./PrimaryMetadataPanel"
import { Delete, Edit } from "~/ui/icons"

const knownErrors = new Set(["resource_graph_writes_closed", "resource_graph_protected", "resource_graph_not_found",
  "resource_graph_unauthorized", "resource_graph_busy", "resource_graph_source_unverified", "resource_graph_source_changed",
  "resource_graph_already_linked", "resource_graph_owner_changed", "resource_graph_unit_changed", "resource_graph_progress_review_required",
  "resource_graph_session_changed", "resource_graph_request_conflict", "resource_graph_preview_changed",
  "resource_graph_confirmation_changed", "resource_graph_limit", "resource_graph_invalid", "resource_graph_receipt_review_required", "resource_graph_target_unverified", "resource_graph_target_visibility_conflict", "resource_graph_consumer_migration_pending", "resource_identity_review_required"])

export default defineComponent({
  name: "ResourceGraphDialog",
  props: { itemId: { type: Number, required: true }, open: { type: Boolean, default: false },
    onClose: { type: Function, required: true } },
  setup(props) {
    const tr = (key: string) => t("media.resource_graph." + key)
    const errorText = (reason?: string | null) => tr(knownErrors.has(reason ?? "") ? reason! : "load_failed")
    const status = ref<GraphStatus | null>(null)
    const fileId = ref(0)
    const selectedUnit = ref("")
    const preview = ref<GraphPreview | null>(null)
    const error = ref("")
    const notice = ref("")
    const noticeType = ref<"success" | "warning">("success")
    const busy = ref(false)
    const membershipOpen = ref(false)
    const readerLocked = ref(false)
    const ownershipDialog = ref<GraphStatus | null>(null)
    const identityFile=ref<GraphFile|null>(null)
    const membershipOperation = ref<GraphMembershipAction>("include")
    const membershipTarget = ref<GraphMembership | null>(null)
    const pending = ref<{ item: number; previewId: string; requestId: string; token: string } | null>(null)
    let sequence = 0
    const available = computed(() => (status.value?.files ?? []).filter(file => !file.resourceId && file.availability === "Available"))
    const selectionLocked = computed(() => busy.value || readerLocked.value || membershipOpen.value || ownershipDialog.value !== null || identityFile.value!==null || pending.value !== null || status.value?.enabled !== true)

    function openMembership(operation: GraphMembershipAction, link: GraphMembership | null = null) {
      if (selectionLocked.value) return
      membershipOperation.value = operation; membershipTarget.value = link; membershipOpen.value = true
    }
    function resetSelection() { fileId.value = 0; selectedUnit.value = ""; preview.value = null }
    async function load() {
      if (!props.open || pending.value || identityFile.value || readerLocked.value) return
      const seq = ++sequence
      const item = props.itemId
      const token = getToken()
      busy.value = true
      error.value = ""
      status.value = null
      resetSelection()
      try {
        const result = await getResourceGraph(item)
        if (seq !== sequence || token !== getToken() || item !== props.itemId) return
        if (result.code === 200 && result.data?.visibility === "shadow_only") status.value = result.data
        else error.value = errorText(result.message)
      } catch { if (seq === sequence) error.value = tr("load_failed") }
      finally { if (seq === sequence) busy.value = false }
    }
    watch(() => [props.open, props.itemId], () => {
      sequence++
      if (props.open) void load()
      else if (!pending.value) { status.value = null; resetSelection(); notice.value = ""; busy.value = false }
    }, { immediate: true })
    watch(getToken, () => {
      sequence++
      pending.value = null
      identityFile.value=null
      readerLocked.value=false
      resetSelection()
      status.value = null
      busy.value = false
      noticeType.value = "warning"
      notice.value = tr("resource_graph_session_changed")
      if (props.open) void load()
    })
    onBeforeUnmount(() => { sequence++ })
    function close() { if (!busy.value && !pending.value && !membershipOpen.value && !ownershipDialog.value && !identityFile.value && !readerLocked.value) props.onClose() }
    function changeFile(value: string | number | undefined) {
      if (selectionLocked.value) return
      fileId.value = Number(value) || 0
      preview.value = null
      error.value = ""
      notice.value = ""
    }
    function changeUnit(value: string | number | undefined) {
      if (selectionLocked.value) return
      selectedUnit.value = String(value ?? "")
      preview.value = null
      error.value = ""
    }
    async function makePreview() {
      if (selectionLocked.value || !available.value.some(f => f.fileId === fileId.value)) return
      const seq = ++sequence
      const token = getToken()
      busy.value = true; error.value = ""; notice.value = ""; preview.value = null
      try {
        const result = await previewGraphAssociation(props.itemId, fileId.value, selectedUnit.value)
        if (seq !== sequence || token !== getToken()) return
        if (result.code === 200 && result.data?.visibility === "shadow_only" && result.data.itemId === props.itemId &&
            result.data.fileId === fileId.value) preview.value = result.data
        else error.value = errorText(result.message)
      } catch { if (seq === sequence) error.value = tr("load_failed") }
      finally { if (seq === sequence) busy.value = false }
    }
    async function confirm() {
      if (busy.value || !preview.value || (!pending.value && !status.value?.enabled)) return
      if (pending.value && pending.value.token !== getToken()) { error.value = tr("resource_graph_session_changed"); return }
      const cmd = pending.value ?? { item: props.itemId, previewId: preview.value.previewId,
        requestId: crypto.randomUUID(), token: getToken() }
      pending.value = cmd
      busy.value = true; error.value = ""; notice.value = ""
      const seq = ++sequence
      try {
        const result = await confirmGraphAssociation(cmd.item, cmd.previewId, cmd.requestId)
        if (seq !== sequence || cmd.token !== getToken()) return
        if (result.code === 200 && result.data?.itemId === cmd.item && result.data.fileId === preview.value?.fileId) {
          pending.value = null
          noticeType.value = "success"
          notice.value = tr("confirmed")
          await load()
          return
        }
        if (result.code === undefined || result.code >= 500 || result.code === 200) {
          error.value = tr("unknown_receipt"); return
        }
        pending.value = null; preview.value = null
        error.value = errorText(result.message)
      } catch { if (seq === sequence) error.value = tr("unknown_receipt") }
      finally { if (seq === sequence) busy.value = false }
    }

    return () => <><UiDialog open={props.open} dismissible={!busy.value && !pending.value && !identityFile.value && !readerLocked.value} closeOnEscape={!busy.value && !pending.value && !identityFile.value && !readerLocked.value} onOpenChange={(open: boolean) => { if (!open) close() }}>
      <UiDialogPortal>
        <UiDialogBackdrop />
        <UiDialogPopup class="ol-resource-graph-dialog" closable={!busy.value && !pending.value && !identityFile.value && !readerLocked.value}>
          <UiDialogHeader><UiDialogTitle>{tr("title")}</UiDialogTitle></UiDialogHeader>
          <UiDialogBody>
            <div class="ol-dialog-stack">
              <UiAlert type="info" title={tr("shadow_notice")} closable={false} />
              {error.value && <UiAlert type="error" title={error.value} closable={false} />}
              {notice.value && <UiAlert type={noticeType.value} title={notice.value} closable={false} />}
              {status.value?.reason && <UiAlert type="warning" title={errorText(status.value.reason)} closable={false} />}
              {status.value?.primaryLibraryId != null && <section class="ol-graph-facts">
                <strong>{status.value.title}</strong>
                <div>{tr(status.value.legacyLibraryId !== status.value.primaryLibraryId ? "shadow_owner" : "primary_library")} <UiTag size="small">{status.value.primaryLibraryName ?? "#" + status.value.primaryLibraryId}</UiTag></div>
                {status.value.legacyLibraryId !== status.value.primaryLibraryId && <div>{tr("production_owner")} {status.value.legacyLibraryName ?? "#" + status.value.legacyLibraryId}</div>}
                <div class="ol-field-help">{tr("ownership_revision")} {status.value.ownershipRevision ?? "—"}</div>
                {(status.value.memberships ?? []).map(link => <div key={link.libraryId} class="ol-graph-membership-row">
                  <div class="ol-field-help ol-graph-path">
                    {tr(link.status === "excluded" ? "removed_membership" : "membership")} {link.libraryName ?? "#" + link.libraryId}
                    {" · "}{tr("planned_sources")} {link.plannedFileIds.length}
                    {link.reason && <div>{errorText(link.reason)}</div>}
                  </div>
                  {status.value?.enabled && link.status === "included" && link.libraryId !== status.value.primaryLibraryId &&
                    <div class="ol-graph-membership-actions">
                      {!link.reason && <span title={tr("change_scope")}><UiButton size="small" text={true} disabled={selectionLocked.value}
                        aria-label={tr("change_scope") + " " + (link.libraryName ?? link.libraryId)}
                        onClick={() => openMembership("replace_sources", link)}><UiIcon><Edit /></UiIcon></UiButton></span>}
                      <span title={tr("remove_library")}><UiButton size="small" text={true} disabled={selectionLocked.value}
                        aria-label={tr("remove_library") + " " + (link.libraryName ?? link.libraryId)}
                        onClick={() => openMembership("remove", link)}><UiIcon><Delete /></UiIcon></UiButton></span>
                    </div>}
                </div>)}
              </section>}
              {status.value?.readerGrantsEnabled===true && <ReaderGrantPanel status={status.value} onLockChanged={(v:boolean)=>{readerLocked.value=v}}/>}
              {status.value?.primaryLibraryId && <PrimaryMetadataPanel libraryId={status.value.primaryLibraryId} itemId={props.itemId} files={status.value.files??[]}/>}
              {(status.value?.files ?? []).map(file => <div key={file.fileId} class="ol-graph-source">
                <div class="ol-graph-path"><strong>{file.path}</strong><div class="ol-field-help">{humanSize(file.size)} · #{file.fileId} · {tr("availability_" + file.availability.toLowerCase())}</div></div>
                <UiTag size="small" type={file.resourceId ? "success" : "info"}>{file.resourceId ? tr("linked") : tr("unlinked")}</UiTag>
                {status.value?.identityEnabled&&file.resourceId&&<UiButton size="small" disabled={selectionLocked.value} onClick={()=>{identityFile.value=file;preview.value=null}}>{tr("identity_open")}</UiButton>}
              </div>)}
              {identityFile.value&&<ResourceGraphIdentityPanel itemId={props.itemId} file={identityFile.value} onClose={()=>{identityFile.value=null}} onCompleted={(state:string)=>{identityFile.value=null;noticeType.value="success";notice.value=tr("identity_"+state);void load()}}/>}
              {status.value?.enabled && <section class="ol-graph-facts">
                <label>{tr("source")}</label>
                <UiSelect modelValue={fileId.value || undefined} disabled={selectionLocked.value} placeholder={tr("select_source")} onUpdate:modelValue={changeFile}>
                  {available.value.map(file => <UiSelectOption key={file.fileId} value={file.fileId} label={file.path} />)}
                </UiSelect>
                <label>{tr("unit")}</label>
                <UiSelect modelValue={selectedUnit.value || "__new"} disabled={selectionLocked.value} onUpdate:modelValue={(value: string | number | undefined) => changeUnit(value === "__new" ? "" : value)}>
                  <UiSelectOption value="__new" label={tr("new_unit")} />
                  {(status.value.units ?? []).map(unit => <UiSelectOption key={unit.unitId} value={unit.unitId} label={unit.versionLabel || tr("existing_unit") + " " + unit.unitId.slice(0, 8)} />)}
                </UiSelect>
                <UiButton loading={busy.value && !pending.value} disabled={selectionLocked.value || !fileId.value} onClick={() => void makePreview()}>{tr("preview")}</UiButton>
              </section>}
              {preview.value && <section class="ol-graph-facts" data-graph-preview>
                <strong>{tr("review")}</strong>
                <div class="ol-graph-path">{preview.value.path}</div>
                <div>{tr("primary_library")} #{preview.value.primaryLibraryId} · {tr(preview.value.mode)}</div>
                <div class="ol-field-help">{tr("expiry")} {new Date(preview.value.expiresAt).toLocaleTimeString()}</div>
                <div class="ol-field-help">{tr("no_grant")}</div>
              </section>}
            </div>
          </UiDialogBody>
          <UiDialogFooter>
            <UiButton disabled={busy.value || pending.value !== null||!!identityFile.value||readerLocked.value} onClick={close}>{t("global.close")}</UiButton>
            {!pending.value && <UiButton disabled={busy.value||!!identityFile.value||readerLocked.value} onClick={() => void load()}>{tr("refresh")}</UiButton>}
            {status.value?.enabled && status.value.ownershipRevision != null && !pending.value && <UiButton disabled={busy.value||!!identityFile.value||readerLocked.value} onClick={()=>openMembership("include")}>{tr("include_library")}</UiButton>}
            {status.value?.transferEnabled && !pending.value && (status.value.memberships ?? []).some(x => x.status === "included" && !x.reason && x.libraryId !== status.value?.primaryLibraryId && (status.value?.legacyLibraryId === status.value?.primaryLibraryId || x.libraryId === status.value?.legacyLibraryId)) && <UiButton disabled={busy.value || membershipOpen.value || !!ownershipDialog.value||!!identityFile.value||readerLocked.value} onClick={()=>{notice.value="";error.value="";ownershipDialog.value=status.value}}>{tr("transfer_shadow_owner")}</UiButton>}
            {preview.value && <UiButton type="primary" loading={busy.value} disabled={busy.value||readerLocked.value}
              onClick={() => void confirm()}>{pending.value && !busy.value ? tr("retry_exact") : tr("confirm")}</UiButton>}
          </UiDialogFooter>
        </UiDialogPopup>
      </UiDialogPortal>
    </UiDialog>
      {ownershipDialog.value && <ResourceGraphOwnershipDialog status={ownershipDialog.value} onClose={()=>{ownershipDialog.value=null}} onChanged={load} />}
      {membershipOpen.value && <ResourceGraphMembershipDialog itemId={props.itemId} files={status.value?.files ?? []} operation={membershipOperation.value} membership={membershipTarget.value} onClose={()=>{membershipOpen.value=false;membershipTarget.value=null}} onChanged={load} />}
    </>
  },
})
