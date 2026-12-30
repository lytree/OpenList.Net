import { computed, defineComponent, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import { UiAlert, UiButton, UiCard, UiFormField, UiInput, UiSelect, UiSelectOption, toast } from "~/ui"
import { mediaListLibraries, type MediaLibrary } from "~/api/media"
import { mediaSetFileDisplay } from "~/api/media/association"
import { requestKey } from "~/api/media/workflow"
import { consumeMediaManagement, eligibleMediaLibraries } from "~/composables/mediaManagementIntent"
import { useMediaSelection } from "~/components/MediaSelection"
import { t } from "~/i18n"
import "./mediaManagement.scss"

export default defineComponent({
  name: "MediaImportWorkbench",
  setup() {
    const router = useRouter()
    const intent = consumeMediaManagement()
    const libraries = ref<MediaLibrary[]>([])
    const pathsText = ref(intent?.kind === "import" ? intent.paths.join("\n") : "")
    const paths = computed(() => [...new Set(pathsText.value.split(/\r?\n/).map(p => p.trim()).filter(Boolean))])
    const choices = computed(() => eligibleMediaLibraries(libraries.value, paths.value))
    const libraryId = ref<number>()
    const loading = ref(false)
    const error = ref("")
    const completed = ref(false)
    const displayBusy = ref(false)
    const displayRequest = requestKey()
    const selection = useMediaSelection(async () => {
      completed.value = true
      if (intent?.kind === "import") localStorage.setItem("files.showMedia", "1")
    })
    async function load() {
      loading.value = true
      error.value = ""
      try {
        const result = await mediaListLibraries()
        if (result.code !== 200 || !result.data) { error.value = result.message; return }
        libraries.value = result.data
      } finally { loading.value = false }
    }
    onMounted(() => { if (!intent || intent.kind === "import") void load() })
    function returnToSource() {
      const from = intent?.returnTo
      void router.push(from && (from.startsWith("/files") || from.startsWith("/media")) ? from : { name: "files" })
    }
    async function preview() {
      if (!paths.value.length || paths.value.length > 100) { error.value = t("media.flow.limit"); return }
      if (paths.value.some(p => !p.startsWith("/") || p.includes("\\") || p.includes("//") || p.split("/").some(s => s === "." || s === ".."))) {
        error.value = t("media.workbench.invalid_path"); return
      }
      if (!choices.value.some(l => l.id === libraryId.value)) { error.value = t("media.workbench.choose_library"); return }
      error.value = ""
      completed.value = false
      await selection.preview(libraryId.value!, paths.value)
    }
    async function display() {
      if (intent?.kind !== "display" || displayBusy.value || completed.value) return
      displayBusy.value = true
      error.value = ""
      try {
        const link = intent.link
        const r = await mediaSetFileDisplay(link.fileId, { libraryId: link.libraryId, itemId: link.itemId, path: link.path,
          revision: link.revision, hidden: !link.hidden, requestId: displayRequest })
        if (r.code !== 200) { error.value = r.message; return }
        completed.value = true
        localStorage.setItem("files.showMedia", "1")
        toast.success(t("media.workbench.confirmed"))
      } finally { displayBusy.value = false }
    }
    return () => (
      <div class="ol-media-management">
        <header class="ol-media-management-heading">
          <div><h2>{t(intent?.kind === "relink" ? "media.flow.relink" : "media.workbench.title")}</h2>
            <p>{t("media.workbench.description")}</p></div>
          <UiButton size="small" onClick={returnToSource}>{t("media.workbench.return_source")}</UiButton>
        </header>
        <UiAlert type="info" showIcon={true} title={t("media.workbench.no_move")} />
        {error.value && <UiAlert type="error" title={error.value} />}
        {completed.value && <UiAlert type="success" title={t("media.workbench.confirmed")} />}
        {intent?.kind === "display" ? <UiCard shadow="never">
          <h3>{t(intent.link.hidden ? "ops.restore_display" : "ops.hide_display")}</h3>
          <p class="ol-media-management-path">{intent.link.path}</p>
          <p>{t("ops.display_hint")}</p>
          <UiButton type="primary" disabled={displayBusy.value || completed.value} loading={displayBusy.value} onClick={() => void display()}>
            {t(intent.link.hidden ? "ops.restore_display" : "ops.hide_display")}
          </UiButton>
        </UiCard> : intent?.kind === "relink" ? <UiCard shadow="never">
          <h3>{t("media.flow.relink")}</h3>
          <p>{t("media.flow.check_identity")}</p>
          <UiButton type="primary" disabled={selection.busy.value} onClick={() => void selection.relink(intent.libraryId, intent.fileId)}>{t("media.flow.inspect")}</UiButton>
        </UiCard> : <div class="ol-media-management-grid">
          <UiCard shadow="never">
            <h3>{t("media.workbench.files")}</h3>
            <p>{t("media.workbench.file_hint")}</p>
            <UiInput type="textarea" aria-label={t("media.workbench.files")} rows={Math.min(12, Math.max(4, paths.value.length))}
              modelValue={pathsText.value} onUpdate:modelValue={(value: string) => { pathsText.value = value; libraryId.value = undefined; completed.value = false }}/>
            <p>{t("media.flow.select_count",{total:paths.value.length,available:paths.value.length})}</p>
          </UiCard>
          <UiCard shadow="never">
            <h3>{t("media.workbench.target")}</h3>
            <UiFormField label={t("media.workbench.target")}>
              <UiSelect modelValue={libraryId.value} disabled={loading.value} placeholder={t("media.workbench.choose_library")}
                onUpdate:modelValue={(v: number) => { libraryId.value = v; completed.value = false }}>
                {choices.value.map(lib => <UiSelectOption key={lib.id} value={lib.id} label={lib.name + " · " + lib.path}/>)}
              </UiSelect>
            </UiFormField>
            {choices.value.length === 0 && <p>{t("media.flow.no_library")}</p>}
            <p>{t("media.workbench.explicit_target")}</p>
            <div class="ol-media-management-actions">
              <UiButton size="small" disabled={loading.value} onClick={() => void load()}>{t("global.refresh")}</UiButton>
              <UiButton type="primary" disabled={loading.value || selection.busy.value || !libraryId.value || !paths.value.length} onClick={() => void preview()}>{t("media.workbench.preview")}</UiButton>
            </div>
          </UiCard>
        </div>}
        {selection.dialog()}
      </div>
    )
  },
})
