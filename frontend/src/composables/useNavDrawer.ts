import { nextTick, ref, watch } from "vue"
import { useRoute } from "vue-router"

/** 三个门面的抽屉共享键盘行为，桌面常驻侧栏不限制焦点。 */
export function useNavDrawer(breakpoint = 900) {
  const route = useRoute()
  const open = ref(false)
  const panel = ref<HTMLElement>()
  let trigger: HTMLElement | null = null

  function close() {
    open.value = false
  }

  function onKeydown(event: KeyboardEvent) {
    if (event.key === "Escape") {
      event.preventDefault()
      close()
    } else if (event.key === "Tab" && panel.value) {
      const items = Array.from(panel.value.querySelectorAll<HTMLElement>("a[href],button:enabled,[tabindex='0']"))
        .filter(item => item.getClientRects().length)
      const first = items[0]
      const last = items.at(-1)
      if (!first || !last) return
      if (!panel.value.contains(document.activeElement) || document.activeElement === (event.shiftKey ? first : last)) {
        event.preventDefault()
        const next = event.shiftKey ? last : first
        next.focus()
      }
    }
  }

  async function toggleDrawer(event: MouseEvent, target = "a[href],button:enabled") {
    if (open.value) return close()
    trigger = event.currentTarget as HTMLElement
    open.value = true
    await nextTick()
    panel.value?.querySelector<HTMLElement>(target)?.focus()
  }

  watch(() => route.fullPath, close)
  watch(open, (visible, _, cleanup) => {
    if (!visible) {
      trigger?.focus({ preventScroll: true })
      return
    }
    const desktop = window.matchMedia(`(min-width: ${breakpoint + 1}px)`)
    window.addEventListener("keydown", onKeydown)
    desktop.addEventListener("change", close)
    cleanup(() => {
      window.removeEventListener("keydown", onKeydown)
      desktop.removeEventListener("change", close)
    })
  })
  return { open, panel, toggleDrawer }
}
