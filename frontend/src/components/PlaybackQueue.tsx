import { defineComponent, ref } from "vue"
import { useRouter } from "vue-router"
import { mediaAddPlaylistItem, mediaCreatePlaylist, mediaUpdateState, type MediaItem } from "~/api/media"
import { t } from "~/i18n"
import { toast, UiButton } from "~/ui"
import { useUserStore } from "~/stores/user"

type Entry = Pick<MediaItem, "id" | "title">
export const queue = ref<Entry[]>([])
export const repeatQueue = ref(false)
export const actions = ref<MediaItem>()
export const queueCurrent = ref(0)
export function clearQueue() {
  queue.value = []
  actions.value = undefined
  queueCurrent.value = 0
}

export default defineComponent({
  setup() {
    const router = useRouter()
    const user = useUserStore()
    const dialog = ref<HTMLDialogElement>()
    const name = ref("")
    const saving = ref(false)
    let dragged = -1
    function close() {
      actions.value = undefined
      dialog.value?.close()
    }
    function play(entry: Entry, mode: string) {
      close()
      queueCurrent.value = mode === "queue" ? entry.id : 0
      void router.push({ name: "media-item", params: { id: entry.id }, query: { start: mode } })
    }
    function add(item: Entry, next: boolean) {
      const list = queue.value.filter(x => x.id !== item.id)
      const at = next ? list.findIndex(x => x.id === queueCurrent.value) + 1 : list.length
      list.splice(at, 0, { id: item.id, title: item.title })
      queue.value = list
      actions.value = undefined
      dialog.value?.showModal()
    }
    async function save() {
      if (!name.value.trim() || saving.value || !queue.value.length) return
      saving.value = true
      try {
        const entries = queue.value.slice()
        const created = await mediaCreatePlaylist(name.value.trim())
        if (created.code !== 200) return toast.error(created.message)
        for (const entry of entries) {
          const res = await mediaAddPlaylistItem(created.data.id, entry.id)
          if (res.code !== 200) return toast.error(entry.title + " · " + res.message)
        }
        name.value = ""
        close()
        void router.push({ name: "media-playlist", params: { id: created.data.id } })
      } finally { saving.value = false }
    }
    return () => {
      const item = actions.value
      return <>
        <UiButton text={true} size="small" aria-label={t("media.q_title")} onClick={() => dialog.value?.showModal()}>
          <span class="olm-queue-label">{t("media.q_title")} · </span>
          <span class="olm-queue-icon" aria-hidden="true">☷</span>{queue.value.length}
        </UiButton>
        {item && <dialog class="ol-profile-editor ol-action-list" ref={el => {
          if (el instanceof HTMLDialogElement && !el.open) queueMicrotask(() => { if (el.isConnected && !el.open) el.showModal() })
        }} onClose={() => actions.value = undefined}>
          <strong>{item.title}</strong>
          <UiButton onClick={() => play(item, "resume")}>{t("media.play")}</UiButton>
          <UiButton onClick={() => play(item, "begin")}>{t("media.q_first")}</UiButton>
          <UiButton onClick={() => add(item, true)}>{t("media.q_next")}</UiButton>
          <UiButton onClick={() => add(item, false)}>{t("media.q_append")}</UiButton>
          {user.isLogin && <UiButton onClick={async () => {
            const r = await mediaUpdateState(item.id, { watch_later: true })
            if (r.code === 200) close()
            else toast.error(r.message)
          }}>{t("media.q_later")}</UiButton>}
          {user.isLogin && <UiButton onClick={async () => {
            try { await navigator.clipboard.writeText(item.directory_path); close() }
            catch { toast.error(t("media.q_copy")) }
          }}>{t("media.q_copy")}</UiButton>}
          <UiButton onClick={close}>{t("media.settings_close")}</UiButton>
        </dialog>}
        <dialog ref={dialog} class="ol-profile-editor">
          <header><strong>{t("media.q_title")}</strong><UiButton onClick={close}>×</UiButton></header>
          {queue.value.map((entry, i) => <footer key={entry.id} draggable={true} onDragstart={() => dragged = i}
            onDragend={() => dragged = -1} onDragover={e => e.preventDefault()} onDrop={e => {
              e.preventDefault()
              if (dragged < 0) return
              const moved = queue.value.splice(dragged, 1)[0]
              if (moved) queue.value.splice(i, 0, moved)
              dragged = -1
            }}>
            <button style={{ flex: 1, textAlign: "left" }} onClick={() => play(entry, "queue")}>{i + 1} · {entry.title}</button>
            <UiButton size="small" onClick={() => queue.value.splice(i, 1)}>{t("media.q_remove")}</UiButton>
          </footer>)}
          <label><input type="checkbox" checked={repeatQueue.value} onChange={() => repeatQueue.value = !repeatQueue.value} /> {t("media.q_repeat")}</label>
          <footer>
            <UiButton onClick={clearQueue}>{t("media.q_clear")}</UiButton>
            {user.isLogin && <>
              <input placeholder={t("media.q_name")} value={name.value} onInput={e => name.value = (e.target as HTMLInputElement).value} />
              <UiButton disabled={saving.value || !queue.value.length || !name.value.trim()} onClick={() => void save()}>{t("media.q_save")}</UiButton>
            </>}
          </footer>
        </dialog>
      </>
    }
  },
})
