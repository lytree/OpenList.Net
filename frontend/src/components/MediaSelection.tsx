import { ref, computed } from "vue"
import { UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, toast } from "~/ui"
import { readMedia, requestKey, writeMedia } from "~/api/media/workflow"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"

type Row = { path: string; reason?: string; size: number }
type Plan = { previewId: string; rows: Row[]; original?: string }
type Choices = { original: string; choices: Row[]; incomplete: boolean }

export function useMediaSelection(refresh: () => Promise<void>) {
  const plan = ref<Plan>(), candidates = ref<Choices>()
  const page = ref(1), selected = ref(new Set<string>()), busy = ref(false), open = ref(false)
  const custom = ref("")
  let library = 0, fileId: number | undefined, request = "", ticket = 0
  const visible = computed(() => plan.value?.rows.slice((page.value-1)*20,page.value*20) ?? [])
  function close() { ticket++; open.value = busy.value = false }
  async function preview(id: number, paths: string[], file?: number) {
    const generation = ++ticket
    busy.value = true
    try {
      const result = await writeMedia<Plan>(`libraries/${id}/selection/preview`, { paths, fileId: file, filesOnly: true })
      if (generation !== ticket) return
      if (result.code !== 200 || !result.data) return toast.error(result.message)
      plan.value = result.data
      library = id
      fileId = file
      page.value = 1
      request = ""
      selected.value = new Set()
      open.value = true
    } finally { if (generation === ticket) busy.value = false }
  }
  async function relink(id: number, file: number) {
    const generation = ++ticket
    library = id
    fileId = file
    plan.value = candidates.value = undefined
    custom.value = ""
    open.value = busy.value = true
    try {
      const result = await readMedia<Choices>(`files/${file}/relink/candidates`)
      if (generation !== ticket) return
      if (result.code !== 200 || !result.data) return toast.warning(result.message)
      candidates.value = result.data
    } finally { if (generation === ticket) busy.value = false }
  }
  async function submit() {
    if (busy.value || !plan.value || !selected.value.size) return
    busy.value = true
    request ||= requestKey()
    try {
      const result = await writeMedia<{applied:string[]; skipped:string[]}>(`libraries/${library}/selection/confirm`, {
        previewId:plan.value.previewId, requestId:request, paths:[...selected.value],
      })
      if (result.code !== 200 || !result.data) return toast.error(result.message)
      toast.info(t("media.flow.result",{count:result.data.applied.length,skipped:result.data.skipped.length}))
      close()
      await refresh()
    } finally { busy.value = false }
  }
  function dialog() {
    if (!open.value) return null
    const label = t(fileId ? "media.flow.relink" : "media.flow.add")
    return <UiDialog open={true} onOpenChange={(value:boolean) => { if (!value && !busy.value) close() }}>
      <UiDialogPortal><UiDialogBackdrop/><UiDialogPopup style={{"--ui-dialog-width":"min(660px, 94vw)"}}>
        <UiDialogHeader><UiDialogTitle>{label}</UiDialogTitle></UiDialogHeader>
        <UiDialogBody>
          <div class="ol-dialog-stack" style={{overflowWrap:"anywhere",maxHeight:"60vh",overflowY:"auto"}}>
            {fileId && <p>{plan.value?.original ?? candidates.value?.original} · {t("media.flow.check_identity")}</p>}
            {busy.value && <p role="status">{t("global.loading")}</p>}
            {!plan.value && fileId && <>
              {candidates.value?.incomplete && <p>{t("media.flow.partial")}</p>}
              {candidates.value?.choices.map(row => <button key={row.path} disabled={busy.value} onClick={() => void preview(library,[row.path],fileId)}>
                {row.path} · {humanSize(row.size)}
              </button>)}
              <input placeholder={t("media.flow.target")} value={custom.value} onInput={e => custom.value=(e.target as HTMLInputElement).value}/>
              <UiButton disabled={busy.value || !custom.value.trim()} onClick={() => void preview(library,[custom.value.trim()],fileId)}>{t("media.flow.inspect")}</UiButton>
            </>}
            {plan.value && <>
              <p>{t("media.flow.select_count",{total:plan.value.rows.length,available:plan.value.rows.filter(r => !r.reason).length})}</p>
              {!fileId && <UiButton size="small" disabled={busy.value} onClick={() => {
                request = ""
                for (const row of visible.value) if (!row.reason) selected.value.add(row.path)
              }}>{t("media.flow.select_page")}</UiButton>}
              {visible.value.map(row => <label key={row.path}>
                <input type="checkbox" disabled={!!row.reason || busy.value} checked={selected.value.has(row.path)} onChange={() => {
                  request = ""
                  if (!selected.value.delete(row.path)) selected.value.add(row.path)
                }}/>
                {row.path} · {row.reason ? t("media.flow." + row.reason) : humanSize(row.size)}
              </label>)}
              {plan.value.rows.length > 20 && <div>
                <UiButton disabled={page.value===1} onClick={() => page.value--}>‹</UiButton> {page.value}
                <UiButton disabled={page.value*20>=plan.value.rows.length} onClick={() => page.value++}>›</UiButton>
              </div>}
            </>}
          </div>
        </UiDialogBody>
        <UiDialogFooter>
          <UiButton disabled={busy.value && !!plan.value} onClick={close}>{t("global.cancel")}</UiButton>
          {plan.value && <UiButton type="primary" disabled={!selected.value.size || busy.value} onClick={submit}>{label} · {selected.value.size}</UiButton>}
        </UiDialogFooter>
      </UiDialogPopup></UiDialogPortal>
    </UiDialog>
  }
  return {preview,relink,dialog,close,busy}
}
