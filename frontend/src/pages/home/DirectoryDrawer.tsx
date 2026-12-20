import { defineComponent, ref, watch } from "vue"
import { fsList } from "~/api/fs"
import { t } from "~/i18n"
import { useUserStore } from "~/stores/user"
import { pathJoin } from "~/utils/path"

function readPaths(key: string): string[] {
  try {
    const paths = JSON.parse(localStorage.getItem(key) || "[]")
    return Array.isArray(paths) ? paths.filter(p => typeof p === "string" && p.startsWith("/")) : []
  } catch { return [] }
}

export default defineComponent({
  name: "DirectoryDrawer",
  props: { directory: String, password: String },
  emits: { navigate: (_path: string) => true },
  setup(props, { emit }) {
    const user = useUserStore()
    const dialog = ref<HTMLDialogElement>()
    const pinned = ref(readPaths("files.pinned"))
    const recent = ref(readPaths("files.recent"))
    const children = ref(new Map<string, string[]>())
    const expanded = ref(new Set<string>())
    const failed = ref(new Set<string>())
    let generation = 0

    function save(key: string, paths: string[]) {
      try { localStorage.setItem(key, JSON.stringify(paths)) } catch { /* 隐私模式仅保留本次浏览记录 */ }
    }
    watch(() => props.directory, path => {
      if (!path || !user.isLogin || path === "/") return
      recent.value = [path, ...recent.value.filter(p => p !== path)].slice(0, 8)
      save("files.recent", recent.value)
    }, { immediate: true })

    async function expand(path: string) {
      if (expanded.value.has(path) && !failed.value.has(path)) {
        expanded.value.delete(path)
        return
      }
      expanded.value.add(path)
      if (children.value.has(path)) return
      failed.value.delete(path)
      const ticket = generation
      try {
        const result = await fsList(path, props.password || "", 1, 0)
        if (ticket !== generation) return
        if (result.code !== 200) failed.value.add(path)
        else children.value.set(path, (result.data.content ?? []).filter(o => o.is_dir).map(o => o.name))
      } catch {
        if (ticket === generation) failed.value.add(path)
      }
    }
    function show() {
      generation++
      children.value.clear()
      expanded.value.clear()
      failed.value.clear()
      dialog.value?.showModal()
      void expand("/")
    }
    function link(path: string, label = path) {
      return <button type="button" title={path} aria-current={path === props.directory ? "page" : undefined}
        onClick={() => { dialog.value?.close(); emit("navigate", path) }}>{label}</button>
    }
    function branch(path: string, label: string): ReturnType<typeof link> {
      const open = expanded.value.has(path)
      const names = children.value.get(path)
      return <li key={path}>
        <div>
          <button type="button" aria-expanded={open} aria-label={label} onClick={() => void expand(path)}>
            {failed.value.has(path) ? "↻" : open ? "−" : "+"}
          </button>
          {link(path, label)}
        </div>
        {open && (failed.value.has(path) ? <small>{t("home.nav.failed")}</small>
          : !names ? <small>{t("global.loading")}</small>
          : names.length ? <ul>{names.map(name => branch(pathJoin(path, name), name))}</ul>
          : <small>{t("ops.no_subfolder")}</small>)}
      </li>
    }
    return () => {
      const current = props.directory
      const fixed = current && pinned.value.includes(current)
      return <>
        <button type="button" class="ol-dir-trigger" aria-haspopup="dialog" onClick={show}>{t("home.nav.title")}</button>
        <dialog ref={dialog} class="ol-dir-drawer" aria-label={t("home.nav.title")}
          onClick={e => { if (e.clientX > (dialog.value?.getBoundingClientRect().right ?? Infinity)) dialog.value?.close() }}>
          <header><strong>{t("home.nav.title")}</strong>
            <button type="button" aria-label={t("global.close")} onClick={() => dialog.value?.close()}>×</button>
          </header>
          {user.isLogin && <>
            {current && <button type="button" onClick={() => {
              pinned.value = fixed ? pinned.value.filter(p => p !== current) : [current, ...pinned.value]
              save("files.pinned", pinned.value)
            }}>{t(fixed ? "home.nav.unpin" : "home.nav.pin")}</button>}
            {pinned.value.length > 0 && <section><strong>{t("home.nav.pinned")}</strong>
              {pinned.value.map(path => <div key={path}>{link(path)}
                <button type="button" aria-label={t("home.nav.remove") + " " + path} onClick={() => {
                  pinned.value = pinned.value.filter(p => p !== path)
                  save("files.pinned", pinned.value)
                }}>×</button></div>)}</section>}
            {recent.value.length > 0 && <section><strong>{t("home.nav.recent")}</strong>
              {recent.value.map(path => <div key={path}>{link(path)}</div>)}</section>}
          </>}
          <ul>{branch("/", t("media.tab_resources"))}</ul>
        </dialog>
      </>
    }
  },
})
