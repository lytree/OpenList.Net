import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { confirmGraphOwnership, previewGraphOwnership, type GraphOwnershipPreview, type GraphStatus } from "~/api/media/resourceGraph"
import { UiAlert, UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiSelect, UiSelectOption } from "~/ui"
import { t } from "~/i18n"

export default defineComponent({
  name: "ResourceGraphOwnershipDialog",
  props: { status: { type: Object as PropType<GraphStatus>, required: true },
    onClose: { type: Function, required: true }, onChanged: { type: Function, required: true } },
  setup(props) {
    const tr = (key: string) => t("media.resource_graph." + key)
    const target = ref(0), busy = ref(false), completed = ref(false), error = ref("")
    const preview = ref<GraphOwnershipPreview | null>(null)
    const pending = ref<{ item: number, previewId: string, requestId: string, token: string } | null>(null)
    // Freeze initial status so a parent reload cannot silently switch the selected operation.
    const snapshot = props.status
    const options = computed(() => (snapshot.memberships ?? []).filter(row =>
      row.status === "included" && !row.reason && row.libraryId !== snapshot.primaryLibraryId &&
      (snapshot.legacyLibraryId === snapshot.primaryLibraryId || row.libraryId === snapshot.legacyLibraryId)))
    const locked = computed(() => busy.value || pending.value !== null)
    let generation = 0
    watch(getToken, () => {
      generation++; pending.value = null; preview.value = null; busy.value = false; completed.value = true
      error.value = tr("resource_graph_session_changed")
    })
    onBeforeUnmount(() => { generation++ })
    function close() { if (!locked.value) props.onClose() }
    async function makePreview() {
      if (locked.value || completed.value || snapshot.ownershipRevision == null ||
          !options.value.some(x => x.libraryId === target.value)) return
      const seq = ++generation, token = getToken()
      busy.value = true; error.value = ""; preview.value = null
      try {
        const r = await previewGraphOwnership(snapshot.itemId, target.value, snapshot.ownershipRevision)
        if (seq !== generation || token !== getToken()) return
        if (r.code === 200 && r.data?.visibility === "shadow_only" && r.data.productionAuthorityUnchanged &&
          r.data.itemId === snapshot.itemId && r.data.fromLibraryId === snapshot.primaryLibraryId &&
          r.data.legacyLibraryId === snapshot.legacyLibraryId && r.data.targetLibraryId === target.value &&
          r.data.ownershipRevision === snapshot.ownershipRevision) preview.value = r.data
        else error.value = tr("transfer_preview_failed")
      } catch { if (seq === generation) error.value = tr("transfer_preview_failed") }
      finally { if (seq === generation) busy.value = false }
    }
    async function confirm() {
      if (busy.value || completed.value || !preview.value) return
      if (pending.value && pending.value.token !== getToken()) { error.value = tr("resource_graph_session_changed"); return }
      const cmd = pending.value ?? { item: snapshot.itemId, previewId: preview.value.previewId,
        requestId: crypto.randomUUID(), token: getToken() }
      const seq = ++generation
      pending.value = cmd; busy.value = true; error.value = ""
      try {
        const r = await confirmGraphOwnership(cmd.item, cmd.previewId, cmd.requestId)
        if (seq !== generation || cmd.token !== getToken()) return
        if (r.code === 200 && r.data?.itemId === snapshot.itemId && r.data.primaryLibraryId === preview.value.targetLibraryId &&
            r.data.legacyLibraryId === snapshot.legacyLibraryId && r.data.fromLibraryId === snapshot.primaryLibraryId &&
            r.data.consumerStatus === preview.value.consumerStatus) {
          pending.value = null; completed.value = true; preview.value = null
          await props.onChanged()
          return
        }
        if (r.code === undefined || r.code >= 500 || r.code === 200) { error.value = tr("unknown_receipt"); return }
        pending.value = null; preview.value = null; error.value = tr("transfer_preview_failed")
      } catch { if (seq === generation) error.value = tr("unknown_receipt") }
      finally { if (seq === generation) busy.value = false }
    }
    return () => <UiDialog open={true} dismissible={!locked.value} closeOnEscape={!locked.value}
      onOpenChange={(open:boolean)=>{if(!open)close()}}>
      <UiDialogPortal><UiDialogBackdrop/>
        <UiDialogPopup class="ol-resource-graph-dialog" closable={!locked.value}>
          <UiDialogHeader><UiDialogTitle>{tr("transfer_shadow_owner")}</UiDialogTitle></UiDialogHeader>
          <UiDialogBody><div class="ol-dialog-stack">
            <UiAlert type="warning" title={tr("transfer_shadow_warning")} closable={false}/>
            <section class="ol-graph-facts">
              <div>{tr("production_owner")} {snapshot.legacyLibraryName ?? "#" + snapshot.legacyLibraryId}</div>
              <div>{tr("shadow_owner")} {snapshot.primaryLibraryName ?? "#" + snapshot.primaryLibraryId}</div>
              <label>{tr("transfer_target")}</label>
              <UiSelect modelValue={target.value || undefined} placeholder={tr("transfer_target")}
                  disabled={locked.value || completed.value} onUpdate:modelValue={(v:string|number|undefined)=>{
                    if(locked.value || completed.value)return; target.value=Number(v)||0; preview.value=null; error.value=""
                  }}>
                {options.value.map(row=><UiSelectOption key={row.libraryId} value={row.libraryId} label={row.libraryName ?? "#" + row.libraryId}/>)}
              </UiSelect>
            </section>
            {preview.value && <section class="ol-graph-facts" data-ownership-preview>
              <strong>{tr("review")}</strong><div>{preview.value.fromLibraryName} → {preview.value.targetLibraryName}</div>
              <div>{tr("planned_sources")} {preview.value.targetPlannedSourceCount}</div>
              <div>{tr("expiry")} {new Date(preview.value.expiresAt).toLocaleTimeString()}</div>
            </section>}
            {error.value && <UiAlert type="error" title={error.value} closable={false}/>}
            {completed.value && !error.value && <UiAlert type="success" title={tr("transfer_shadow_recorded")} closable={false}/>}
          </div></UiDialogBody>
          <UiDialogFooter>
            <UiButton disabled={locked.value} onClick={close}>{t("global.close")}</UiButton>
            {!preview.value && !completed.value && <UiButton disabled={locked.value || !target.value} loading={busy.value}
                onClick={()=>void makePreview()}>{tr("preview")}</UiButton>}
            {preview.value && <UiButton type="primary" disabled={busy.value} loading={busy.value}
                onClick={()=>void confirm()}>{pending.value && !busy.value ? tr("retry_exact") : tr("confirm_shadow_transfer")}</UiButton>}
          </UiDialogFooter>
        </UiDialogPopup>
      </UiDialogPortal>
    </UiDialog>
  }
})
