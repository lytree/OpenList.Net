import { nextTick, onBeforeUnmount, watch } from "vue"

const STORAGE_PREFIX = "openlist.scroll:"

/**
 * 列表页滚动位置记忆（会话级）：从详情页返回时恢复到离开前的位置。
 *
 * 用 sessionStorage 而不是路由 query：位置是临时的浏览状态，刷新/分享链接时
 * 不应该把随机像素值带进 URL。数据就绪（`ready` 变真）后等一帧再恢复，
 * 保证网格已经渲染出足够高度，否则 `scrollTo` 会被截断在顶部。
 */
export function useScrollMemory(key: () => string, ready: () => boolean) {
  if (typeof window === "undefined" || typeof sessionStorage === "undefined") return

  const storageKey = (value: string) => STORAGE_PREFIX + value
  let currentKey = key()
  let restored = false
  let frame = 0

  function read(keyValue: string): number {
    try {
      return Number(sessionStorage.getItem(storageKey(keyValue))) || 0
    } catch {
      return 0
    }
  }

  function write(keyValue: string) {
    try {
      sessionStorage.setItem(storageKey(keyValue), String(Math.max(0, Math.round(window.scrollY || 0))))
    } catch {
      // 隐私模式 / 配额满：滚动记忆是增强能力，失败就算了
    }
  }

  function saveNow() {
    if (frame) {
      cancelAnimationFrame(frame)
      frame = 0
    }
    write(currentKey)
  }

  function onScroll() {
    if (frame) return
    frame = requestAnimationFrame(() => {
      frame = 0
      write(currentKey)
    })
  }

  function restore() {
    if (restored || !ready()) return
    restored = true
    const y = read(currentKey)
    if (y > 0) {
      try {
        window.scrollTo(0, y)
      } catch {
        // jsdom 等环境没有实现 scrollTo：忽略
      }
    }
  }

  window.addEventListener("scroll", onScroll, { passive: true })

  watch(
    [key, ready],
    () => {
      const nextKey = key()
      if (nextKey !== currentKey) {
        write(currentKey)
        currentKey = nextKey
        restored = false
      }
      if (ready()) {
        void nextTick(() => requestAnimationFrame(restore))
      }
    },
    { immediate: true },
  )

  onBeforeUnmount(() => {
    window.removeEventListener("scroll", onScroll)
    saveNow()
  })
}
