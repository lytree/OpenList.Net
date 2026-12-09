import { defineComponent, onMounted, onUnmounted, ref, watch, type PropType } from "vue"
import { DanmakuEngine } from "./danmaku/engine"
import { danmakuSettings } from "./danmaku/settings"
import type { DanmakuItem } from "./danmaku/types"

/**
 * 弹幕画布层。
 *
 * 定位在播放器外壳里、Video.js 容器之上，`pointer-events: none` —— 所有点击都穿过去
 * 交给 Video.js 的「单击暂停 / 双击全屏」，弹幕自己不抢事件。
 *
 * 时间由外部注入（`getTime`）而不是监听 `timeupdate`：那个事件每秒只有 4 次，
 * 用它驱动会一顿一顿地跳。父组件在内部按 `performance.now()` 做插值，这里逐帧读。
 */
export default defineComponent({
  name: "DanmakuLayer",
  props: {
    /** 当前片源可用的弹幕（本地文件 + 在线拉取合并后的结果）。 */
    items: { type: Array as PropType<DanmakuItem[]>, default: () => [] },
    /** 播放器当前时间（秒，含插值）。每帧调用一次，实现要足够轻。 */
    getTime: { type: Function as PropType<() => number>, required: true },
  },
  setup(props) {
    const canvasRef = ref<HTMLCanvasElement | null>(null)
    let engine: DanmakuEngine | null = null
    let frameId = 0
    let observer: ResizeObserver | null = null

    function tick() {
      frameId = requestAnimationFrame(tick)
      engine?.render(props.getTime())
    }

    /** 有数据且开关打开才跑渲染循环；否则停掉，空转的 clearRect 也不便宜。 */
    function syncLoop() {
      const active = props.items.length > 0 && danmakuSettings.enabled
      if (active && frameId === 0) {
        frameId = requestAnimationFrame(tick)
      } else if (!active && frameId !== 0) {
        cancelAnimationFrame(frameId)
        frameId = 0
        engine?.clear()
      }
    }

    function measure() {
      const canvas = canvasRef.value
      const box = canvas?.parentElement
      if (!canvas || !box) return
      const rect = box.getBoundingClientRect()
      engine?.resize(rect.width, rect.height, window.devicePixelRatio || 1)
    }

    onMounted(() => {
      const canvas = canvasRef.value
      if (!canvas) return
      engine = new DanmakuEngine(canvas)
      engine.setSettings(danmakuSettings)
      engine.setItems(props.items)
      measure()
      // 容器尺寸会变（窗口缩放、进全屏、宽屏模式），跟着重排
      const box = canvas.parentElement
      if (box && typeof ResizeObserver !== "undefined") {
        observer = new ResizeObserver(measure)
        observer.observe(box)
      }
      syncLoop()
    })

    onUnmounted(() => {
      if (frameId !== 0) cancelAnimationFrame(frameId)
      frameId = 0
      observer?.disconnect()
      observer = null
      engine = null
    })

    watch(
      () => props.items,
      (items) => {
        engine?.setItems(items)
        syncLoop()
      },
    )

    watch(
      danmakuSettings,
      (settings) => {
        engine?.setSettings(settings)
        syncLoop()
      },
      { deep: true },
    )

    return () => <canvas ref={canvasRef} class="ol-danmaku-canvas" aria-hidden="true" />
  },
})
