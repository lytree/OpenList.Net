import { defineComponent, ref, watch, onUnmounted, type PropType } from "vue"
import { UiButton, UiIcon } from "~/ui"
import { Document, Download } from "~/ui/icons"
import { humanSize } from "~/utils/format"
import { t } from "~/i18n"
import { getToken } from "~/api/client"
import { fsPluginPreview, fsPluginPreviewAvailability } from "~/api/fs"
import type { PreviewChildProps } from "./types"

/**
 * 下载兜底页。
 *
 * 每个文件都一定有这个预览器（排在最后）：既覆盖「类型不支持」的情况，
 * 也覆盖「用户就是想下载」的情况。
 */
export default defineComponent({
  name: "DownloadPreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    download_url: { type: String, required: true },
    path: { type: String, default: "" },
    directoryPassword: { type: String, default: "" },
  },
  setup(props) {
    const supported = ref(false)
    const loading = ref(false)
    const contentText = ref("")
    const imageUrl = ref("")
    let generation = 0
    let request: AbortController | undefined
    function resetPreview() {
      generation++
      request?.abort()
      if (imageUrl.value) URL.revokeObjectURL(imageUrl.value)
      imageUrl.value = ""
      contentText.value = ""
      supported.value = false
      loading.value = false
    }
    watch([() => props.path, () => props.directoryPassword, () => !!getToken()], async ([path, password, signedIn]) => {
      resetPreview()
      if (!path || !signedIn) return
      const seen = generation
      const controller = new AbortController()
      request = controller
      try {
        const resp = await fsPluginPreviewAvailability(path, password, controller.signal)
        if (seen === generation) supported.value = resp.code === 200 && !!resp.data?.available
      } catch { /* existing download fallback remains visible */ }
    }, { immediate: true })
    onUnmounted(resetPreview)
    async function renderPlugin() {
      if (!supported.value || loading.value) return
      const seen = generation
      request?.abort()
      const controller = new AbortController()
      request = controller
      loading.value = true
      try {
        const resp = await fsPluginPreview(props.path, props.directoryPassword, controller.signal)
        if (seen !== generation) return
        if (imageUrl.value) URL.revokeObjectURL(imageUrl.value)
        imageUrl.value = ""; contentText.value = ""
        const value = resp.data
        if (resp.code !== 200 || !value?.available || !value.contentBase64 || value.contentBase64.length > 3 * 1024 * 1024) {
          supported.value = false
          return
        }
        const bytes = Uint8Array.from(atob(value.contentBase64), c => c.charCodeAt(0))
        if (value.kind === "text") contentText.value = new TextDecoder("utf-8", { fatal: true }).decode(bytes)
        else if (value.kind === "png" || value.kind === "jpeg")
          imageUrl.value = URL.createObjectURL(new Blob([bytes], { type: "image/" + value.kind }))
      } catch {
        if (seen === generation) supported.value = false
      } finally { if (seen === generation) loading.value = false }
    }

    function download() {
      const a = document.createElement("a")
      a.href = props.download_url
      a.download = props.obj.name
      a.rel = "noopener"
      document.body.appendChild(a)
      a.click()
      a.remove()
    }

    return () => (
      <div class="ol-download-preview">
        <UiIcon size={64} class="ol-download-icon">
          <Document />
        </UiIcon>
        <div class="ol-download-name" title={props.obj.name}>
          {props.obj.name}
        </div>
        <div class="ol-preview-hint">{humanSize(props.obj.size)}</div>
        <div class="ol-download-actions">
          <UiButton type="primary" onClick={download}>
            <UiIcon style={{ marginRight: "4px" }}>
              <Download />
            </UiIcon>
            {t("home.preview.download")}
          </UiButton>
          <UiButton onClick={() => window.open(props.download_url, "_blank", "noopener")}>
            {t("home.preview.open_in_new_window")}
          </UiButton>
        </div>
        {supported.value && <UiButton loading={loading.value} onClick={() => void renderPlugin()}>{t("home.preview.plugin_preview")}</UiButton>}
        {contentText.value && <pre class="ol-preview-hint" style={{ whiteSpace: "pre-wrap", overflowWrap: "anywhere", maxWidth: "100%" }}>{contentText.value}</pre>}
        {imageUrl.value && <img src={imageUrl.value} alt={t("home.preview.plugin_preview")} style={{ maxWidth: "100%", maxHeight: "60vh", objectFit: "contain" }} />}
        {!contentText.value && !imageUrl.value && <p class="ol-preview-hint">{t("home.preview.no_inline_preview")}</p>}
      </div>
    )
  },
})
