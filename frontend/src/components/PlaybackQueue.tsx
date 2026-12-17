import { defineComponent, onUnmounted, ref, watch } from "vue"
import { useRouter } from "vue-router"
import { mediaAddPlaylistItem, mediaCreatePlaylist, type MediaItem } from "~/api/media"
import { t } from "~/i18n"
import { toast, UiButton } from "~/ui"
import { useUserStore } from "~/stores/user"
import { moveInArray } from "~/utils/mediaCatalog"

type Entry = Pick<MediaItem, "id" | "title">
export const queue = ref<Entry[]>([])
export const repeatQueue = ref(false)
const showQueue = ref(false)
export const queueCurrent = ref(0)
export function clearQueue() {
  queue.value = []
  showQueue.value = false
  queueCurrent.value = 0
}

export function enqueue(item: Entry, next: boolean) {
  const list = queue.value.filter(x => x.id !== item.id)
  const at = next ? list.findIndex(x => x.id === queueCurrent.value) + 1 : list.length
  list.splice(at, 0, { id: item.id, title: item.title })
  queue.value = list
  showQueue.value = true
}

export default defineComponent({
  setup() {
    const router = useRouter()
    const user = useUserStore()
    const dialog = ref<HTMLDialogElement>()
    const name = ref("")
    const saving = ref(false)
    let dragged = -1
    watch(showQueue, open => open ? dialog.value?.showModal() : dialog.value?.close())
    function close() {
      showQueue.value = false
    }
    onUnmounted(close)
    function play(entry: Entry, mode: string) {
      close()
      queueCurrent.value = mode === "queue" ? entry.id : 0
      void router.push({ name: "media-item", params: { id: entry.id }, query: { start: mode } })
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
      return <>
        <UiButton text={true} size="small" aria-label={t("media.q_title")} onClick={() => showQueue.value = true}>
          <span class="olm-queue-label">{t("media.q_title")} · </span>
          <span class="olm-queue-icon" aria-hidden="true">☷</span>{queue.value.length}
        </UiButton>
        <dialog ref={dialog} class="ol-profile-editor" onClose={close}>
          <header><strong>{t("media.q_title")}</strong><UiButton onClick={close}>×</UiButton></header>
          {queue.value.map((entry, i) => <footer key={entry.id} draggable={true} onDragstart={() => dragged = i}
            onDragend={() => dragged = -1} onDragover={e => e.preventDefault()} onDrop={e => {
              e.preventDefault()
              if (dragged < 0) return
              queue.value = moveInArray(queue.value, dragged, i)
              dragged = -1
            }}>
            <button style={{ flex: 1, textAlign: "left" }} onClick={() => play(entry, "queue")}>{i + 1} · {entry.title}</button>
            <UiButton size="small" disabled={i === 0} aria-label={t("media.move_up") + " · " + entry.title}
              onClick={() => queue.value = moveInArray(queue.value, i, i - 1)}>↑</UiButton>
            <UiButton size="small" disabled={i === queue.value.length - 1} aria-label={t("media.move_down") + " · " + entry.title}
              onClick={() => queue.value = moveInArray(queue.value, i, i + 1)}>↓</UiButton>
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
