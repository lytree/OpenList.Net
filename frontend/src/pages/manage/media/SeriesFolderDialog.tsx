import { computed, defineComponent, onMounted, ref } from "vue"
import { http } from "~/api/client"
import FolderPickerDialog from "~/components/FolderPickerDialog"
import { t } from "~/i18n"
import {
  toast, UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter,
  UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiInput,
} from "~/ui"

interface Preview {
  version: string
  total: number
  unnumbered: number
  rows: { path: string; destination: string; season?: number; episode?: number }[]
}

export default defineComponent({
  props: {
    id: { type: Number, required: true },
    root: { type: String, required: true },
    name: { type: String, required: true },
  },
  emits: ["close", "changed"],
  setup(props, { emit }) {
    const url = "/media/manage/library/libraries/" + props.id + "/series-folders"
    const paths = ref<string[]>([])
    const path = ref("")
    const picker = ref(false)
    const busy = ref(true)
    const preview = ref<Preview>()
    const selected = computed(() => path.value.trim().replace(/\/{2,}/g, "/").replace(/(.+)\/$/, "$1"))
    const enabled = computed(() => !paths.value.includes(selected.value))
    const action = computed(() => t(enabled.value ? "media.manage.series_apply" : "media.manage.series_remove"))
    function choose(dir: string) {
      path.value = dir
      preview.value = undefined
    }
    async function load() {
      const res = await http.get<string[]>(url)
      if (res.code === 200) paths.value = res.data ?? []
      else toast.error(res.message)
    }
    onMounted(async () => {
      try { await load() } finally { busy.value = false }
    })
    async function submit() {
      if (busy.value || !selected.value) return
      busy.value = true
      try {
        const res = await http.post<Preview>(url, {
          path: selected.value, enabled: enabled.value, version: preview.value?.version,
        })
        if (res.code !== 200) {
          preview.value = undefined
          toast.error(res.message === "root_conflict" ? t("media.retention.root_conflict") : res.message)
          if (res.code === 409) await load()
        } else if (!preview.value) {
          preview.value = res.data
        } else {
          toast.success(t("media.manage.series_saved"))
          choose("")
          emit("changed")
          await load()
        }
      } finally { busy.value = false }
    }
    return () => (
      <>
        <UiDialog open={true} onOpenChange={(open: boolean) => { if (!open) emit("close") }}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "620px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.manage.series_folders")} · {props.name}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div style={{ display: "grid", gap: "12px", overflowWrap: "anywhere" }}>
                  <div>{t("media.manage.series_hint")}</div>
                  {paths.value.map(dir => (
                    <div key={dir} style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                      <span class="ol-mono" style={{ flex: 1 }}>{dir}</span>
                      <UiButton size="small" disabled={busy.value} onClick={() => { choose(dir); void submit() }}>
                        {t("media.manage.series_undo_preview")}
                      </UiButton>
                    </div>
                  ))}
                  <div style={{ display: "flex", gap: "8px" }}>
                    <UiInput modelValue={path.value} disabled={busy.value} placeholder={props.root}
                      aria-label={t("media.field_path")} onUpdate:modelValue={choose} />
                    <UiButton disabled={busy.value} onClick={() => picker.value = true}>{t("media.manage.series_pick")}</UiButton>
                  </div>
                  {preview.value && (
                    <>
                      <strong>{action.value} · {t("media.manage.series_count", { count: preview.value.total })}</strong>
                      {preview.value.total === 0 && <div>{t("media.manage.series_empty")}</div>}
                      {preview.value.unnumbered > 0 && <div>{t("media.manage.series_unknown", { count: preview.value.unnumbered })}</div>}
                      <div style={{ maxHeight: "32vh", overflowY: "auto" }}>
                        {preview.value.rows.map(row => (
                          <div key={row.path} style={{ padding: "4px 0" }}>
                            {row.path.slice(selected.value.length).replace(/^\//, "")} → {row.season != null
                              ? "S" + row.season + "E" + (row.episode ?? "?") : row.destination}
                          </div>
                        ))}
                      </div>
                      <div class="ol-field-help">{t("media.manage.series_notes")}</div>
                    </>
                  )}
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiButton onClick={() => emit("close")}>{t("media.cancel")}</UiButton>
                <UiButton variant="default" loading={busy.value} disabled={!selected.value || busy.value} onClick={submit}>
                  {preview.value ? action.value : t("media.manage.series_preview")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
        <FolderPickerDialog visible={picker.value} initialDir={props.root} title={t("media.manage.series_pick")}
          onUpdate:visible={(value: boolean) => picker.value = value} onChosen={choose} />
      </>
    )
  },
})
