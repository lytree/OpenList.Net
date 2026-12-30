import { defineComponent, onMounted, ref } from "vue"
import FolderPickerDialog from "~/components/FolderPickerDialog"
import { requestKey } from "~/api/media/workflow"
import { mediaConfirmRootDrafts, mediaListRootDrafts, mediaPreviewRootDrafts, type RootDrafts, type RootDraftPreview } from "~/api/media/roots"
import { t } from "~/i18n"
import { toast, UiAlert, UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter,
  UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiInput, UiTag } from "~/ui"

export default defineComponent({
  props: { id: { type: Number, required: true }, name: { type: String, required: true } },
  emits: ["close"],
  setup(props, { emit }) {
    const state = ref<RootDrafts>()
    const paths = ref<string[]>([])
    const input = ref("")
    const busy = ref(false)
    const picker = ref(false)
    const preview = ref<RootDraftPreview>()
    const requestId = ref("")
    const error = ref("")
    const tr = (key: string) => t("media.manage.root_" + key)
    function invalidate() { preview.value = undefined; requestId.value = "" }
    function change(next: string[]) { paths.value = next; invalidate() }
    function accept(data: RootDrafts) { state.value = data; change(data.drafts.map(root => root.path)) }
    async function load() {
      busy.value = true
      error.value = ""
      try {
        const res = await mediaListRootDrafts(props.id)
        if (res.code === 200 && res.data) accept(res.data)
        else error.value = res.message
      } catch { error.value = tr("failed") }
      finally { busy.value = false }
    }
    onMounted(load)
    function add() {
      if (!input.value || busy.value || paths.value.length >= 32) return
      if (!paths.value.includes(input.value)) change([...paths.value, input.value])
      input.value = ""
    }
    async function stage() {
      if (busy.value || !state.value) return
      busy.value = true
      error.value = ""
      try {
        if (!preview.value) {
          const res = await mediaPreviewRootDrafts(props.id, paths.value)
          if (res.code !== 200 || !res.data) { error.value = res.message; return }
          preview.value = res.data
          requestId.value = requestKey()
        } else {
          const res = await mediaConfirmRootDrafts(props.id, preview.value.previewId, requestId.value)
          if (res.code !== 200 || !res.data) { error.value = res.message; invalidate(); return }
          accept(res.data)
          toast.success(tr("saved"))
        }
      } catch { error.value = tr("failed") }
      finally { busy.value = false }
    }
    return () => <>
      <UiDialog open={true} onOpenChange={open => { if (!open && !busy.value) emit("close") }}>
        <UiDialogPortal><UiDialogBackdrop />
          <UiDialogPopup style={{ "--ui-dialog-width": "620px" }}>
            <UiDialogHeader><UiDialogTitle>{tr("title")} · {props.name}</UiDialogTitle></UiDialogHeader>
            <UiDialogBody>
              <div style={{ display: "grid", gap: "10px", overflowWrap: "anywhere" }}>
                <UiAlert type="warning" title={tr("hint")} closable={false} />
                {error.value && <UiAlert type="error" title={error.value} closable={false} />}
                {state.value ? <>
                  <div style={{ display: "flex", gap: "8px", alignItems: "center", flexWrap: "wrap" }}>
                    <strong>{tr("primary")}</strong> <span class="ol-mono" style={{ flex: 1 }}>{state.value.primary.path}</span>
                    {state.value.primary.valid === false
                      ? <UiTag type="danger">{tr("identity_conflict")}</UiTag>
                      : state.value.primary.version != null && <span title={state.value.primary.identity}><UiTag type="info">{tr("version")} {state.value.primary.version}</UiTag></span>}
                  </div>
                  <div><strong>{tr("drafts")}</strong></div>
                  {paths.value.map(path => <div key={path} style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                    <span class="ol-mono" style={{ flex: 1 }}>{path}</span>
                    {state.value?.drafts.some(root => root.path === path && root.conflict) && <UiTag type="warning">{tr("conflict")}</UiTag>}
                    <UiButton size="small" disabled={busy.value} onClick={() => change(paths.value.filter(p => p !== path))}>{tr("remove")}</UiButton>
                  </div>)}
                  <div style={{ display: "flex", flexWrap: "wrap", gap: "8px" }}>
                    <UiInput modelValue={input.value} disabled={busy.value} aria-label={tr("path")} placeholder="/storage/folder"
                      onUpdate:modelValue={value => input.value = value} />
                    <UiButton size="small" disabled={busy.value} onClick={() => picker.value = true}>{tr("pick")}</UiButton>
                    <UiButton size="small" disabled={busy.value || !input.value || paths.value.length >= 32} onClick={add}>{tr("add")}</UiButton>
                  </div>
                  {preview.value && <div style={{ borderTop: "1px solid var(--ol-border)", paddingTop: "8px" }}>
                    <strong>{tr("review")}</strong>
                    {preview.value.add.map(path => <div key={"+" + path}>＋ {path}</div>)}
                    {preview.value.remove.map(path => <div key={"-" + path}>− {path}</div>)}
                    {preview.value.keep.map(path => <div key={"=" + path}>＝ {path}</div>)}
                  </div>}
                </> : <UiButton disabled={busy.value} onClick={load}>{tr("reload")}</UiButton>}
              </div>
            </UiDialogBody>
            <UiDialogFooter>
              <UiButton disabled={busy.value} onClick={() => emit("close")}>{t("media.cancel")}</UiButton>
              <UiButton type="primary" loading={busy.value} disabled={!state.value || state.value.primary.valid === false || busy.value || Boolean(input.value)} onClick={stage}>
                {tr(preview.value ? "confirm" : "preview")}
              </UiButton>
            </UiDialogFooter>
          </UiDialogPopup>
        </UiDialogPortal>
      </UiDialog>
      <FolderPickerDialog visible={picker.value} initialDir="/" title={tr("pick")}
        onUpdate:visible={value => picker.value = value} onChosen={value => input.value = value} />
    </>
  },
})
