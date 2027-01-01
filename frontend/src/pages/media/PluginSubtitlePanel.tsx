import { computed, defineComponent, onUnmounted, ref, watch, type PropType } from "vue"
import { UiButton, UiSelect, UiSelectOption, UiTag, toast } from "~/ui"
import { mediaPluginSubtitleEnabled, mediaPluginSubtitleSearch, mediaPluginSubtitleVerify, type MediaFile, type PluginSubtitleOffer } from "~/api/media"
import { t } from "~/i18n"
import { getToken } from "~/api/client"

export default defineComponent({
  name: "PluginSubtitlePanel",
  props: {
    itemId: { type: Number, required: true },
    files: { type: Array as PropType<MediaFile[]>, required: true },
    language: { type: String, required: true },
    active: { type: Boolean, required: true },
    selectedFileId: { type: Number, default: 0 },
    libraryId: { type: Number, default: 0 },
  },
  setup(props) {
    const enabled = ref(false), loading = ref(false), searched = ref(false)
    const selected = ref(0), applying = ref("")
    const candidates = ref<PluginSubtitleOffer[]>([])
    const fileOptions = computed(() => props.files.filter(f => f.id > 0 && !!f.path))
    let generation = 0
    let activeRequest: AbortController | undefined
    function reset() {
      generation++; activeRequest?.abort(); loading.value = false; applying.value = ""
      candidates.value = []; searched.value = false
    }
    watch([() => props.active, () => props.itemId, () => props.libraryId], async ([active]) => {
      reset(); enabled.value = false
      if (!active) return
      selected.value = fileOptions.value.some(f => f.id === props.selectedFileId) ? props.selectedFileId
        : fileOptions.value.length === 1 ? fileOptions.value[0]!.id : 0
      const seen = generation, token = getToken()
      const request = new AbortController(); activeRequest = request
      try {
        const resp = await mediaPluginSubtitleEnabled(request.signal)
        if (generation === seen && token === getToken()) enabled.value = resp.code === 200 && resp.data === true
      } catch { /* legacy subtitle dialog remains available */ }
    }, { immediate: true })
    watch([() => props.language, selected], () => { if (enabled.value) reset() })
    watch(getToken, () => { reset(); enabled.value = false; selected.value = 0 }, { flush: "sync" })
    onUnmounted(reset)

    async function search() {
      if (!enabled.value || !selected.value || loading.value) return
      reset(); const seen = generation, token = getToken()
      const request = new AbortController(); activeRequest = request
      loading.value = true
      try {
        const resp = await mediaPluginSubtitleSearch(props.itemId, selected.value, props.language, request.signal, props.libraryId)
        if (seen !== generation || token !== getToken()) return
        searched.value = true
        if (resp.code === 200) candidates.value = resp.data ?? []
        else toast.error(resp.message || t("media.subtitle_plugin_unavailable"))
      } catch { if (seen === generation) toast.error(t("media.subtitle_plugin_unavailable")) }
      finally { if (seen === generation) loading.value = false }
    }
    async function verify(candidate: PluginSubtitleOffer) {
      if (!selected.value || applying.value) return
      const seen = generation, token = getToken(), fileId = selected.value
      const request = new AbortController(); activeRequest?.abort(); activeRequest = request
      applying.value = candidate.ticket
      try {
        const resp = await mediaPluginSubtitleVerify(props.itemId, fileId, candidate.ticket, request.signal, props.libraryId)
        if (seen !== generation || token !== getToken()) return
        candidates.value = candidates.value.filter(c => c.ticket !== candidate.ticket)
        const value = resp.data
        if (resp.code !== 200 || !value?.contentBase64 || value.contentBase64.length > 3 * 1024 * 1024) {
          toast.error(resp.message || t("media.subtitle_plugin_unavailable")); return
        }
        const bytes = Uint8Array.from(atob(value.contentBase64), c => c.charCodeAt(0))
        const url = URL.createObjectURL(new Blob([bytes], { type: "text/plain;charset=utf-8" }))
        const link = document.createElement("a")
        link.href = url; link.download = value.fileName; link.rel = "noopener"; link.click()
        setTimeout(() => URL.revokeObjectURL(url), 1000)
        toast.success(t("media.subtitle_plugin_verified"))
      } catch { if (seen === generation) toast.error(t("media.subtitle_plugin_unavailable")) }
      finally { if (seen === generation) applying.value = "" }
    }
    return () => enabled.value && props.active ? (
      <section class="ol-dialog-stack">
        <div class="ol-dialog-hint">{t("media.subtitle_plugin_hint")}</div>
        <div class="ol-media-tools">
          <UiSelect modelValue={String(selected.value)} size="xs" style={{ minWidth: "160px" }}
            onUpdate:modelValue={(value: string) => selected.value = Number(value)}>
            <UiSelectOption value="0" label={t("media.subtitle_plugin_select_file")} />
            {fileOptions.value.map(f => <UiSelectOption key={f.id} value={String(f.id)} label={f.path.split("/").at(-1) || String(f.id)} />)}
          </UiSelect>
          <UiButton size="sm" variant="outline" disabled={!selected.value} loading={loading.value} onClick={() => void search()}>
            {t("media.subtitle_plugin_search")}
          </UiButton>
        </div>
        {searched.value && !loading.value && candidates.value.length === 0 && <div class="ol-dialog-hint">{t("media.subtitle_empty")}</div>}
        {candidates.value.map(c => <div class="ol-subtitle-row" key={c.ticket}>
          <div class="ol-subtitle-name">{c.version}{c.season != null && c.episode != null ? ` · S${c.season} E${c.episode}` : ""}</div>
          <UiTag size="small">{c.language}</UiTag><UiTag size="small">{c.format.toUpperCase()}</UiTag>
          <UiButton size="sm" variant="outline" loading={applying.value === c.ticket} onClick={() => void verify(c)}>
            {t("media.subtitle_plugin_download_candidate")}
          </UiButton>
        </div>)}
      </section>
    ) : null
  },
})