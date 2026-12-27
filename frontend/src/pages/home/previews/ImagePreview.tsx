import { computed, defineComponent, onBeforeUnmount, onMounted, ref, Teleport, watch, type PropType } from "vue"
import { UiButton, UiIcon, UiSpace } from "~/ui"
import { RefreshLeft, RefreshRight } from "~/ui/icons"
import { t } from "~/i18n"
import { hasBlockingOverlay, isTypingTarget } from "~/composables/useShortcuts"
import type { Obj } from "~/api/types"
import type { PreviewChildProps } from "./types"

/** 图片视图：滚轮/双指缩放、拖动、双击复位、旋转；导航由宿主管理。 */
export default defineComponent({
  name: "ImagePreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    src: { type: String, required: true },
    toolbarTarget: Object as PropType<HTMLElement>,
    rotateTarget: Object as PropType<HTMLElement>,
    playlist: { type: Array as PropType<Obj[]>, default: () => [] },
    playlistPlay: { type: Function as PropType<(index: number) => void>, default: undefined },
    manualStep: { type: Function as PropType<(direction: -1 | 1) => void>, default: undefined },
  },
  setup(props) {
    const scale = ref(1), rotate = ref(0), tx = ref(0), ty = ref(0)
    const dragging = ref(false), failed = ref(false)
    const pointers = new Map<number, { x: number; y: number }>()
    let startX = 0, startY = 0, originX = 0, originY = 0
    let pinchDistance = 0, pinchScale = 1

    const clamp = (value: number) => Math.min(8, Math.max(0.1, value))
    function zoomBy(factor: number) {
      scale.value = clamp(Number((scale.value * factor).toFixed(3)))
    }
    function reset() {
      scale.value = 1; rotate.value = 0; tx.value = 0; ty.value = 0
      dragging.value = false; pinchDistance = 0; pointers.clear()
    }
    // 同文件名跨不同目录也必须复位。
    watch([() => props.src, () => props.obj.name], () => { reset(); failed.value = false })

    const currentIndex = computed(() => props.playlist.findIndex(item => item.name === props.obj.name))
    const canNavigate = computed(() => props.playlist.length > 1 && currentIndex.value >= 0)
    const canManualNavigate = computed(() => canNavigate.value || (!!props.manualStep && currentIndex.value >= 0))
    function manualNavigate(direction: -1 | 1) {
      if (props.manualStep) props.manualStep(direction)
      else if (canNavigate.value) {
        const total = props.playlist.length
        props.playlistPlay?.((currentIndex.value + direction + total) % total)
      }
    }

    function onKeydown(event: KeyboardEvent) {
      if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey ||
          isTypingTarget(event.target) || hasBlockingOverlay()) return
      if (canManualNavigate.value && (event.key === "ArrowLeft" || event.key === "ArrowRight")) {
        event.preventDefault()
        manualNavigate(event.key === "ArrowLeft" ? -1 : 1)
      } else if (event.key === "0") reset()
      else if (event.key === "r") rotate.value += 90
      else if (event.key === "R") rotate.value -= 90
    }
    onMounted(() => window.addEventListener("keydown", onKeydown))
    onBeforeUnmount(() => { window.removeEventListener("keydown", onKeydown); pointers.clear() })

    function onWheel(e: WheelEvent) {
      e.preventDefault()
      if (e.deltaY) zoomBy(e.deltaY < 0 ? 1.12 : 1 / 1.12)
    }
    function beginGesture() {
      const points = [...pointers.values()]
      if (points.length >= 2) {
        pinchDistance = Math.hypot(points[0]!.x - points[1]!.x, points[0]!.y - points[1]!.y)
        pinchScale = scale.value
        dragging.value = false
      } else {
        pinchDistance = 0
        dragging.value = points.length === 1 && scale.value > 1
        if (dragging.value) {
          startX = points[0]!.x; startY = points[0]!.y
          originX = tx.value; originY = ty.value
        }
      }
    }
    function onPointerDown(e: PointerEvent) {
      if (e.pointerType === "mouse" && (e.button !== 0 || scale.value <= 1)) return
      pointers.set(e.pointerId, { x: e.clientX, y: e.clientY })
      ;(e.currentTarget as HTMLElement).setPointerCapture?.(e.pointerId)
      beginGesture()
    }
    function onPointerMove(e: PointerEvent) {
      if (!pointers.has(e.pointerId)) return
      pointers.set(e.pointerId, { x: e.clientX, y: e.clientY })
      const points = [...pointers.values()]
      if (points.length >= 2 && pinchDistance > 0) {
        const distance = Math.hypot(points[0]!.x - points[1]!.x, points[0]!.y - points[1]!.y)
        scale.value = clamp(Number((pinchScale * distance / pinchDistance).toFixed(3)))
      } else if (dragging.value) {
        tx.value = originX + e.clientX - startX
        ty.value = originY + e.clientY - startY
      }
    }
    function onPointerUp(e: PointerEvent) {
      if (!pointers.delete(e.pointerId)) return
      beginGesture()
      const stage = e.currentTarget as HTMLElement
      if (stage.hasPointerCapture?.(e.pointerId)) stage.releasePointerCapture(e.pointerId)
    }

    return () => (
      <div class="ol-image-preview">
        <Teleport to={props.toolbarTarget ?? "body"} disabled={!props.toolbarTarget}>
          <div class="ol-preview-toolbar">
            <UiSpace size="small">
              <span title={t("home.preview.rotate_left")}><UiButton size="small" aria-label={t("home.preview.rotate_left")} onClick={() => (rotate.value -= 90)}>
                <UiIcon><RefreshLeft /></UiIcon>
              </UiButton></span>
              <Teleport to={props.rotateTarget ?? "body"} disabled={!props.rotateTarget}>
                <span title={t("media.rotate")}><UiButton size="small" aria-label={t("media.rotate")} onClick={() => (rotate.value += 90)}>
                  <UiIcon><RefreshRight /></UiIcon>
                </UiButton></span>
              </Teleport>
            </UiSpace>
            {!props.toolbarTarget && canManualNavigate.value && (
              <UiSpace size="small">
                <UiButton onClick={() => manualNavigate(-1)}>{t("home.preview.prev")}</UiButton>
                <UiButton onClick={() => manualNavigate(1)}>{t("home.preview.next")}</UiButton>
              </UiSpace>
            )}
            {!props.toolbarTarget && canManualNavigate.value && <span class="ol-preview-hint">{currentIndex.value + 1} / {props.playlist.length}</span>}
            <span class="ol-preview-hint ol-image-scale">{Math.round(scale.value * 100)}%</span>
          </div>
        </Teleport>
        <div class={dragging.value ? "ol-image-stage is-dragging" : "ol-image-stage"}
          onWheel={onWheel} onPointerdown={onPointerDown} onPointermove={onPointerMove}
          onPointerup={onPointerUp} onPointercancel={onPointerUp} {...{ onLostpointercapture: onPointerUp }}
          onDblclick={() => (scale.value === 1 ? (scale.value = 2) : reset())}>
          {failed.value ? <div class="ol-preview-empty">{t("home.preview.failed_load_img")}</div> : (
            <img key={props.src} class="ol-image-canvas" src={props.src} alt={props.obj.name} draggable={false}
              style={{
                transform: `translate(${tx.value}px, ${ty.value}px) scale(${scale.value}) rotate(${rotate.value}deg)`,
                cursor: scale.value > 1 ? (dragging.value ? "grabbing" : "grab") : "default",
              }} onError={() => { failed.value = true }} />
          )}
        </div>
      </div>
    )
  },
})
