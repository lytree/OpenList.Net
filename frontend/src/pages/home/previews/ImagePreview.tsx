import { computed, defineComponent, onBeforeUnmount, onMounted, ref, Teleport, watch, type PropType } from "vue"
import { UiButton, UiIcon, UiSpace } from "~/ui"
import { RefreshLeft, RefreshRight, ZoomIn, ZoomOut } from "~/ui/icons"
import { t } from "~/i18n"
import { hasBlockingOverlay, isTypingTarget } from "~/composables/useShortcuts"
import type { Obj } from "~/api/types"
import type { PreviewChildProps } from "./types"

/**
 * 图片预览。
 *
 * 不用 `el-image` 自带的 `preview-src-list` 灯箱：灯箱是「覆盖全屏的另一个图层」，
 * 会丢掉宿主工具栏（切换预览器/下载）。这里在同一块舞台里做缩放/旋转/平移，
 * 双击在「适应窗口」与 1:1 之间切换。
 *
 * 「上一张 / 下一张」的列表由宿主注入（同目录图片和视频），导航本身也由宿主改 URL 完成，
 * 因此本组件不需要知道路径拼接与预览器保持逻辑。
 *
 * **键盘**：←/→ 切图，+/- 缩放，0 复位，r/R 顺时针/逆时针旋转 ——
 * 预览是整块内容，监听挂在 window 上；输入框、弹窗与带修饰键的组合一律让位。
 */
export default defineComponent({
  name: "ImagePreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    src: { type: String, required: true },
    playing: Boolean,
    toolbarTarget: Object as PropType<HTMLElement>,
    playlist: { type: Array as PropType<Obj[]>, default: () => [] },
    playlistPlay: { type: Function as PropType<(index: number) => void>, default: undefined },
    manualStep: { type: Function as PropType<(direction: -1 | 1) => void>, default: undefined },
  },
  emits: { playingChange: (_playing: boolean) => true },
  setup(props, { emit }) {
    const scale = ref(1)
    const rotate = ref(0)
    const tx = ref(0)
    const ty = ref(0)
    const dragging = ref(false)
    const failed = ref(false)

    let startX = 0
    let startY = 0
    let originX = 0
    let originY = 0

    const clamp = (value: number) => Math.min(8, Math.max(0.1, value))

    function zoomBy(factor: number) {
      scale.value = clamp(Number((scale.value * factor).toFixed(3)))
    }

    function reset() {
      scale.value = 1
      rotate.value = 0
      tx.value = 0
      ty.value = 0
    }

    // 切到同目录的下一张时组件实例不变（只有 props 变化），视图状态必须归零，
    // 否则会带着上一张的缩放/旋转看新图。
    watch(
      () => props.obj.name,
      () => {
        reset()
        failed.value = false
      },
    )

    // 播放列表里找不到当前文件时（目录列表尚未就绪）隐藏切图按钮
    const currentIndex = computed(() =>
      props.playlist.findIndex((item) => item.name === props.obj.name),
    )

    function playAt(index: number) {
      props.playlistPlay?.(index)
    }

    function playPrev() {
      const total = props.playlist.length
      if (total <= 1 || currentIndex.value < 0) return
      playAt((currentIndex.value - 1 + total) % total)
    }

    function playNext() {
      const total = props.playlist.length
      if (total <= 1 || currentIndex.value < 0) return
      playAt((currentIndex.value + 1) % total)
    }

    /** 列表里能找到当前文件、且不止一张时，键盘切图才有效。 */
    const canNavigate = computed(() => props.playlist.length > 1 && currentIndex.value >= 0)
    const canManualNavigate = computed(() => canNavigate.value || (!!props.manualStep && currentIndex.value >= 0))
    function manualNavigate(direction: -1 | 1) {
      if (props.manualStep) props.manualStep(direction)
      else if (direction === -1) playPrev()
      else playNext()
    }

    const intervalKey = "preview.slideSeconds"
    const valid = (seconds: number) => Number.isInteger(seconds) && seconds >= 1 && seconds <= 3600
    const saved = Number(localStorage.getItem(intervalKey))
    const duration = ref(valid(saved) ? saved : 5)
    const ready = ref(false)
    let remaining = duration.value * 1000
    watch([() => props.src, () => props.obj.name], () => { ready.value = false })
    // 暂停保留剩余时间，换图或修改时长时重新计时。
    watch([() => props.src, () => props.obj.name, duration, () => props.playing, ready, canNavigate],
      ([src, name, seconds, playing, loaded, enabled], previous, cleanup) => {
        if (src !== previous[0] || name !== previous[1] || seconds !== previous[2]) remaining = seconds * 1000
        if (!playing || !loaded || !enabled) return
        const start = Date.now()
        const timer = window.setTimeout(playNext, remaining)
        cleanup(() => {
          window.clearTimeout(timer)
          remaining = Math.max(0, remaining - (Date.now() - start))
        })
      })

    function changeDuration(event: Event) {
      const input = event.target as HTMLInputElement
      if (valid(input.valueAsNumber)) {
        duration.value = input.valueAsNumber
        localStorage.setItem(intervalKey, input.value)
      }
      input.value = String(duration.value)
    }

    function onKeydown(event: KeyboardEvent) {
      // 已被别人消费（例如播放器的空格）或带修饰键的组合（Ctrl+0 是浏览器缩放）都不碰
      if (event.defaultPrevented) return
      if (event.ctrlKey || event.metaKey || event.altKey) return
      if (isTypingTarget(event.target) || hasBlockingOverlay()) return

      if (canManualNavigate.value && (event.key === "ArrowLeft" || event.key === "ArrowRight")) {
        event.preventDefault()
        manualNavigate(event.key === "ArrowLeft" ? -1 : 1)
        return
      }

      switch (event.key) {
        case "+":
        case "=":
          event.preventDefault()
          zoomBy(1.2)
          return
        case "-":
        case "_":
          event.preventDefault()
          zoomBy(1 / 1.2)
          return
        case "0":
          reset()
          return
        case "r":
          rotate.value += 90
          return
        case "R":
          rotate.value -= 90
          return
        default:
          return
      }
    }

    onMounted(() => window.addEventListener("keydown", onKeydown))
    onBeforeUnmount(() => window.removeEventListener("keydown", onKeydown))

    function onWheel(e: WheelEvent) {
      // 向上滚放大；按住 Ctrl 时浏览器会缩放整页，这里一并拦掉
      e.preventDefault()
      zoomBy(e.deltaY < 0 ? 1.12 : 1 / 1.12)
    }

    function onPointerDown(e: PointerEvent) {
      if (scale.value <= 1) return
      dragging.value = true
      startX = e.clientX
      startY = e.clientY
      originX = tx.value
      originY = ty.value
      ;(e.currentTarget as HTMLElement).setPointerCapture?.(e.pointerId)
    }

    function onPointerMove(e: PointerEvent) {
      if (!dragging.value) return
      tx.value = originX + (e.clientX - startX)
      ty.value = originY + (e.clientY - startY)
    }

    function onPointerUp(e: PointerEvent) {
      dragging.value = false
      ;(e.currentTarget as HTMLElement).releasePointerCapture?.(e.pointerId)
    }

    return () => (
      <div class="ol-image-preview">
        <Teleport to={props.toolbarTarget ?? "body"} disabled={!props.toolbarTarget}>
        <div class="ol-preview-toolbar">
          <UiSpace size="small">
            <UiButton onClick={() => zoomBy(1 / 1.2)}>
              <UiIcon>
                <ZoomOut />
              </UiIcon>
            </UiButton>
            <UiButton onClick={() => zoomBy(1.2)}>
              <UiIcon>
                <ZoomIn />
              </UiIcon>
            </UiButton>
            <UiButton onClick={() => (rotate.value -= 90)}>
              <UiIcon>
                <RefreshLeft />
              </UiIcon>
            </UiButton>
            <UiButton onClick={() => (rotate.value += 90)}>
              <UiIcon>
                <RefreshRight />
              </UiIcon>
            </UiButton>
            <UiButton onClick={reset}>{t("home.preview.reset_zoom")}</UiButton>
          </UiSpace>
          {!props.toolbarTarget && canManualNavigate.value && (
            <UiSpace size="small">
              <UiButton onClick={() => manualNavigate(-1)}>{t("home.preview.prev")}</UiButton>
              <UiButton onClick={() => manualNavigate(1)}>{t("home.preview.next")}</UiButton>
            </UiSpace>
          )}
          {!props.toolbarTarget && canManualNavigate.value && (
            <span class="ol-preview-hint">
              {currentIndex.value + 1} / {props.playlist.length}
            </span>
          )}
          {canNavigate.value && <>
            <UiButton aria-pressed={props.playing} onClick={() => emit("playingChange", !props.playing)}>
              {t(props.playing ? "media.run_pause" : "home.preview.slideshow")}
            </UiButton>
            <label title={t("home.preview.slide_seconds")}>
              <input type="number" min={1} max={3600} step={1} value={duration.value}
                aria-label={t("home.preview.slide_seconds")} onChange={changeDuration}
                style={{ width: "5em", color: "inherit", background: "transparent", border: "1px solid currentColor", borderRadius: "6px", padding: "4px" }} /> s
            </label>
          </>}
          <span class="ol-preview-hint">{Math.round(scale.value * 100)}%</span>
          {/* 快捷键提示：符号本身与语言无关，说明放在原生 title 里。 */}
          <span class="ol-preview-hint" title={t("home.preview.keyboard_hint")}>
            ← → · + − · 0 · R
          </span>
        </div>

        </Teleport>
        <div
          class={dragging.value ? "ol-image-stage is-dragging" : "ol-image-stage"}
          onWheel={onWheel}
          onPointerdown={onPointerDown}
          onPointermove={onPointerMove}
          onPointerup={onPointerUp}
          onPointercancel={onPointerUp}
          onDblclick={() => (scale.value === 1 ? (scale.value = 2) : reset())}
        >
          {failed.value ? (
            <div class="ol-preview-empty">{t("home.preview.failed_load_img")}</div>
          ) : (
            <img
              key={props.src}
              onLoad={() => { ready.value = true }}
              class="ol-image-canvas"
              src={props.src}
              alt={props.obj.name}
              draggable={false}
              style={{
                transform: `translate(${tx.value}px, ${ty.value}px) scale(${scale.value}) rotate(${rotate.value}deg)`,
                cursor: scale.value > 1 ? (dragging.value ? "grabbing" : "grab") : "default",
              }}
              onError={() => { failed.value = true; ready.value = true }}
            />
          )}
        </div>
      </div>
    )
  },
})
