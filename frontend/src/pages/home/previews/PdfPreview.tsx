import { defineComponent, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, type PropType } from "vue"
import * as pdfjs from "pdfjs-dist"
import type { PDFDocumentProxy, RenderTask } from "pdfjs-dist"
import workerUrl from "pdfjs-dist/build/pdf.worker.min.mjs?url"
import { UiAlert, UiButton } from "~/ui"
import { t } from "~/i18n"
import type { PreviewChildProps } from "./types"

// worker 交给 Vite 作为独立资源产出：不进主包，也不依赖 CDN。
pdfjs.GlobalWorkerOptions.workerSrc = workerUrl

/**
 * PDF 预览（pdf.js 自绘）。
 *
 * 不使用 `<iframe>` 交给浏览器内置阅读器：Android 上的 Chromium 系浏览器
 * （Chrome / Edge）不会在 iframe 里内嵌 PDF，只会空白或触发下载。
 * 这里直接取 PDF 字节用 pdf.js 栅格化到 canvas，桌面与移动端行为一致。
 *
 * 保留「在新窗口打开」入口作为兜底：加密 PDF、超大文件或渲染异常时，
 * 用户仍可交给系统阅读器处理。
 */
export default defineComponent({
  name: "PdfPreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    src: { type: String, required: true },
    download_url: { type: String, required: true },
  },
  setup(props) {
    const canvasRef = ref<HTMLCanvasElement | null>(null)
    const wrapRef = ref<HTMLDivElement | null>(null)

    const loading = ref(true)
    const error = ref("")
    const pageNo = ref(1)
    const pageCount = ref(0)
    const zoom = ref(1)
    const doc = shallowRef<PDFDocumentProxy | null>(null)

    /** 自增令牌 + RenderingCancelledException：快速翻页/缩放时后一次渲染会覆盖前一次。 */
    let renderToken = 0
    let renderTask: RenderTask | null = null
    let resizeTimer: ReturnType<typeof setTimeout> | null = null
    let observer: ResizeObserver | null = null

    function cancelRender() {
      try {
        renderTask?.cancel()
      } catch {
        // 已结束的渲染任务再次 cancel 会抛，忽略即可。
      }
      renderTask = null
    }

    /** 把当前页渲染到 canvas；缩放基准是「容器宽度铺满」，再乘以用户的缩放倍率。 */
    async function renderCurrent() {
      const document = doc.value
      const canvas = canvasRef.value
      const wrap = wrapRef.value
      if (!document || !canvas || !wrap) return

      const token = ++renderToken
      cancelRender()

      try {
        const page = await document.getPage(pageNo.value)
        if (token !== renderToken) return

        const base = page.getViewport({ scale: 1 })
        const available = Math.max(200, Math.min(wrap.clientWidth - 24, 840))
        const fitHeight = Math.max(200, wrap.clientHeight - 24) / base.height
        const viewport = page.getViewport({ scale: Math.min(available / base.width, fitHeight) * zoom.value })

        const dpr = Math.min(window.devicePixelRatio || 1, 2)
        canvas.width = Math.max(1, Math.floor(viewport.width * dpr))
        canvas.height = Math.max(1, Math.floor(viewport.height * dpr))
        canvas.style.width = `${Math.floor(viewport.width)}px`
        canvas.style.height = `${Math.floor(viewport.height)}px`

        const ctx = canvas.getContext("2d")
        if (!ctx) return
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0)

        const task = page.render({ canvasContext: ctx, viewport })
        renderTask = task
        await task.promise
        if (renderTask === task) renderTask = null
      } catch (err) {
        if ((err as { name?: string } | null)?.name === "RenderingCancelledException") return
        if (token !== renderToken) return
        error.value = t("home.preview.pdf_failed")
      }
    }

    async function load() {
      loading.value = true
      error.value = ""
      pageNo.value = 1
      pageCount.value = 0
      zoom.value = 1
      renderToken++
      cancelRender()

      try {
        await doc.value?.destroy()
        doc.value = null
        const task = pdfjs.getDocument({ url: props.src })
        const loaded = await task.promise
        doc.value = loaded
        pageCount.value = loaded.numPages
        await nextTick()
        await renderCurrent()
      } catch (err) {
        error.value =
          (err as { name?: string } | null)?.name === "PasswordException"
            ? t("home.preview.pdf_password")
            : t("home.preview.pdf_failed")
      } finally {
        loading.value = false
      }
    }

    function movePage(delta: number) {
      const next = pageNo.value + delta
      if (next < 1 || next > pageCount.value) return
      pageNo.value = next
      void renderCurrent()
    }

    function setZoom(value: number) {
      zoom.value = Math.min(3, Math.max(0.5, value))
      void renderCurrent()
    }

    function openExternal() {
      window.open(props.download_url, "_blank", "noopener")
    }

    onMounted(() => {
      void load()
      if (wrapRef.value) {
        observer = new ResizeObserver(() => {
          if (resizeTimer) clearTimeout(resizeTimer)
          resizeTimer = setTimeout(() => void renderCurrent(), 150)
        })
        observer.observe(wrapRef.value)
      }
    })

    onBeforeUnmount(() => {
      renderToken++
      cancelRender()
      if (resizeTimer) clearTimeout(resizeTimer)
      observer?.disconnect()
      observer = null
      void doc.value?.destroy()
      doc.value = null
    })

    return () => (
      <div class="ol-pdf-preview">
        <div class="ol-pdf-toolbar">
          <UiButton
            size="small"
            disabled={loading.value || pageNo.value <= 1}
            onClick={() => movePage(-1)}
          >
            {t("home.preview.pdf_prev")}
          </UiButton>
          <span class="ol-pdf-page">
            {pageCount.value > 0 ? `${pageNo.value} / ${pageCount.value}` : "- / -"}
          </span>
          <UiButton
            size="small"
            disabled={loading.value || pageNo.value >= pageCount.value}
            onClick={() => movePage(1)}
          >
            {t("home.preview.pdf_next")}
          </UiButton>
          <span class="ol-pdf-sep" aria-hidden="true" />
          <UiButton
            size="small"
            text={true}
            aria-label={t("home.preview.pdf_zoom_out")}
            disabled={loading.value || zoom.value <= 0.5}
            onClick={() => setZoom(zoom.value - 0.25)}
          >
            −
          </UiButton>
          <button
            type="button"
            class="ol-pdf-zoom"
            title={t("home.preview.pdf_reset")}
            onClick={() => setZoom(1)}
          >
            {Math.round(zoom.value * 100)}%
          </button>
          <UiButton
            size="small"
            text={true}
            aria-label={t("home.preview.pdf_zoom_in")}
            disabled={loading.value || zoom.value >= 3}
            onClick={() => setZoom(zoom.value + 0.25)}
          >
            +
          </UiButton>
          <span class="ol-pdf-spacer" />
          <UiButton size="small" text={true} type="primary" onClick={openExternal}>
            {t("home.preview.pdf_open")}
          </UiButton>
        </div>

        {loading.value ? <div class="ol-pdf-hint">{t("home.preview.pdf_loading")}</div> : null}
        {error.value ? (
          <div class="ol-pdf-error">
            <UiAlert type="warning" showIcon={true} closable={false} title={error.value} />
            <UiButton size="small" type="primary" onClick={openExternal}>
              {t("home.preview.pdf_open")}
            </UiButton>
          </div>
        ) : null}

        <div
          ref={wrapRef}
          class="ol-pdf-canvas-wrap"
          style={{ display: !loading.value && !error.value ? "" : "none" }}
        >
          <canvas ref={canvasRef} />
        </div>
      </div>
    )
  },
})
