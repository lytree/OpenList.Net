import { computed, ref, watchEffect } from "vue"

/**
 * 主题（浅色 / 深色 / 跟随系统）。
 *
 * 机制：深色模式由 `<html class="dark">` 触发，`styles/tokens.scss` 在
 * `html.dark` 下重写整份 `--ol-*` 变量；自研 `src/ui` 的 `--ui-*`
 * 全部派生自这些变量，所以这里只负责维护这个 class，不需要逐个组件改色。
 */
export type ThemeMode = "light" | "dark" | "auto"

const STORAGE_KEY = "theme-mode"

const media = window.matchMedia("(prefers-color-scheme: dark)")

const mode = ref<ThemeMode>(readMode())
const systemDark = ref(media.matches)

media.addEventListener?.("change", (e) => {
  systemDark.value = e.matches
})

function readMode(): ThemeMode {
  const saved = localStorage.getItem(STORAGE_KEY)
  return saved === "light" || saved === "dark" || saved === "auto" ? saved : "auto"
}

const isDark = computed(() =>
  mode.value === "auto" ? systemDark.value : mode.value === "dark",
)

watchEffect(() => {
  const root = document.documentElement
  root.classList.toggle("dark", isDark.value)
  root.style.colorScheme = isDark.value ? "dark" : "light"
  // vxe-table 的调色板挂在这个属性上（见 styles/vxe-theme.scss）
  root.setAttribute("data-vxe-ui-theme", isDark.value ? "dark" : "light")
})

function setMode(next: ThemeMode) {
  mode.value = next
  localStorage.setItem(STORAGE_KEY, next)
}

function toggle() {
  setMode(isDark.value ? "light" : "dark")
}

export function useTheme() {
  return { mode, isDark, setMode, toggle }
}
