import { computed, defineComponent, onMounted, onUnmounted, ref, type PropType } from "vue"
import { useRouter } from "vue-router"
import { fsGet, resolveVideo, type VideoQualitiesData } from "~/api/fs"
import {
  mediaClearProgress, mediaGetState, mediaListItemFiles, mediaUpdateState,
  type MediaFile, type MediaItem, type MediaStatePatch, type UserMediaState,
} from "~/api/media"
import { t } from "~/i18n"
import { useUserStore } from "~/stores/user"
import { UiButton, toast } from "~/ui"
import { formatDuration, humanSize } from "~/utils/format"
import { downloadLink } from "~/utils/link"
import { episodeGaps, episodeNumbers } from "~/utils/mediaCatalog"
import { sourceDirectoryLocation } from "~/utils/mediaLinks"
import { enqueue, queueCurrent } from "./PlaybackQueue"

export default defineComponent({
  name: "MediaActions",
  props: {
    item: { type: Object as PropType<MediaItem>, required: true },
    favorite: Boolean,
    showFavorite: Boolean,
  },
  emits: {
    close: () => true,
    favorite: () => true,
    changed: (_state: UserMediaState) => true,
  },
  setup(props, { emit }) {
    const user = useUserStore()
    const router = useRouter()
    const dialog = ref<HTMLDialogElement>()
    const state = ref<UserMediaState | null>()
    const files = ref<MediaFile[]>([])
    const fileId = ref(0)
    const file = computed(() => files.value.find(row => row.id === fileId.value))
    const season = computed(() => episodeNumbers(file.value?.path.split("/").pop() ?? "")?.season)
    const gaps = computed(() => season.value
      ? episodeGaps(files.value.map(row => row.path.split("/").pop() ?? ""), season.value) : [])
    const probe = ref<VideoQualitiesData["probe"]>()
    const busy = ref(false)
    const feedback = ref("")
    let disposed = false
    onUnmounted(() => { disposed = true })
    onMounted(async () => {
      dialog.value?.showModal()
      if (!user.isLogin) return
      const result = await mediaGetState(props.item.id)
      if (disposed) return
      if (result.code === 200) state.value = result.data ?? null
      else feedback.value = result.message || t("global.failed")
    })

    function play(start: "resume" | "begin", selected?: MediaFile) {
      queueCurrent.value = 0
      emit("close")
      void router.push({ name: "media-item", params: { id: props.item.id }, query: { start, file: selected?.id } })
    }

    async function update(patch?: MediaStatePatch) {
      if (busy.value || !user.isLogin) return
      busy.value = true
      try {
        const result = patch ? await mediaUpdateState(props.item.id, patch) : await mediaClearProgress(props.item.id)
        if (result.code !== 200) {
          feedback.value = result.message || t("global.failed")
          return
        }
        emit("changed", result.data)
        if (!patch) toast.success(t("media.progress_cleared"))
        emit("close")
      } finally { busy.value = false }
    }

    async function chooseFile() {
      if (busy.value) return
      busy.value = true
      try {
        const result = await mediaListItemFiles(props.item.id)
        if (disposed) return
        if (result.code !== 200 || !result.data?.length) {
          feedback.value = result.code === 200 ? t("media.no_files") : result.message || t("global.failed")
          return
        }
        feedback.value = ""
        files.value = result.data
        fileId.value = result.data[0]!.id
      } finally { busy.value = false }
    }

    async function inspect(selected: MediaFile) {
      busy.value = true
      try {
        const result = await resolveVideo(selected.path, props.item.id, selected.id)
        if (disposed || fileId.value !== selected.id) return
        if (result.code !== 200 || !result.data?.probe) {
          feedback.value = result.code === 200 ? t("media.q_no_probe") : result.message || t("global.failed")
          return
        }
        feedback.value = ""
        probe.value = result.data.probe
      } finally { busy.value = false }
    }

    async function download(selected: MediaFile) {
      busy.value = true
      try {
        const result = await fsGet(selected.path)
        if (disposed) return
        if (result.code !== 200 || !result.data) {
          feedback.value = result.message || t("global.failed")
          return
        }
        feedback.value = ""
        window.location.assign(downloadLink(selected.path, result.data.sign))
      } finally { busy.value = false }
    }

    async function copy(path: string) {
      try {
        await navigator.clipboard.writeText(path)
        feedback.value = t("global.copied")
      } catch { feedback.value = t("global.failed") }
    }

    return () => {
      const item = props.item
      const selected = file.value
      const info = probe.value
      const personal = state.value
      return <dialog ref={dialog} class="ol-profile-editor ol-action-list" aria-label={item.title}
        onClose={() => emit("close")}>
        <header><strong>{item.title}</strong>
          <UiButton size="small" aria-label={t("global.close")} onClick={() => emit("close")}>×</UiButton>
        </header>
        {(busy.value || feedback.value) && <small role="status">{busy.value ? t("global.loading") : feedback.value}</small>}
        {selected ? <>
          <select aria-label={t("media.files")} value={selected.id} disabled={busy.value}
            onChange={e => { fileId.value = Number((e.target as HTMLSelectElement).value); probe.value = undefined; feedback.value = "" }}>
            {files.value.map(row => <option key={row.id} value={row.id}>{row.path.split("/").pop()}</option>)}
          </select>
          <small>{[selected.resolution, formatDuration(selected.duration_seconds), humanSize(selected.size)].filter(Boolean).join(" · ")}</small>
          {gaps.value.length > 0 && <small>{t("media.missing_episodes")} · S{season.value} · {gaps.value.join(", ")}</small>}
          <UiButton type="primary" onClick={() => play("resume", selected)}>{t("media.play")}</UiButton>
          <UiButton onClick={() => play("begin", selected)}>{t("media.q_first")}</UiButton>
          {user.isLogin && <>
            <small>{selected.path}</small>
            <UiButton disabled={busy.value} onClick={() => void download(selected)}>{t("media.file_download")}</UiButton>
            <UiButton onClick={() => void copy(selected.path)}>{t("media.q_copy")}</UiButton>
            <UiButton disabled={busy.value} onClick={() => void inspect(selected)}>{t("media.q_technical")}</UiButton>
            {info && <small>{[info.codec, info.width && info.height ? info.width + "×" + info.height : "",
              info.fps ? info.fps.toFixed(2) + " fps" : "", info.bitrate ? Math.round(info.bitrate / 1000) + " kbps" : "",
              ...info.audio.map(a => [a.codec, a.language].filter(Boolean).join(" "))].filter(Boolean).join(" · ")}</small>}
          </>}
          <UiButton disabled={busy.value} onClick={() => { fileId.value = 0; probe.value = undefined; feedback.value = "" }}>{t("global.back")}</UiButton>
        </> : <>
          <UiButton type="primary" onClick={() => play("resume")}>{t(personal?.progress_seconds ? "media.continue_watching" : "media.play")}</UiButton>
          <UiButton onClick={() => play("begin")}>{t("media.q_first")}</UiButton>
          <UiButton disabled={busy.value} onClick={() => void chooseFile()}>{t("media.q_choose_file")}</UiButton>
          <UiButton onClick={() => { emit("close"); enqueue(item, true) }}>{t("media.q_next")}</UiButton>
          <UiButton onClick={() => { emit("close"); enqueue(item, false) }}>{t("media.q_append")}</UiButton>
          {user.isLogin && <>
            {props.showFavorite && <UiButton onClick={() => { emit("favorite"); emit("close") }}>
              {t(props.favorite ? "media.unfavorite" : "media.favorite")}
            </UiButton>}
            <UiButton disabled={busy.value || personal === undefined} onClick={() => void update({ watch_later: !personal?.watch_later })}>
              {t(personal?.watch_later ? "media.unwatch_later" : "media.q_later")}
            </UiButton>
            <UiButton disabled={busy.value || personal === undefined} onClick={() => void update({ watched: !personal?.watched, progress_seconds: 0 })}>
              {t(personal?.watched ? "media.mark_unwatched" : "media.mark_watched")}
            </UiButton>
            <UiButton disabled={busy.value} onClick={() => void update()}>{t("media.clear_progress")}</UiButton>
            <UiButton disabled={busy.value || personal === undefined} onClick={() => void update({ flagged: !personal?.flagged })}>
              {t(personal?.flagged ? "media.unflag" : "media.flag")}
            </UiButton>
            {item.directory_path && <>
              <UiButton onClick={() => { emit("close"); void router.push(sourceDirectoryLocation(item.directory_path)) }}>{t("media.show_in_files")}</UiButton>
              <UiButton onClick={() => void copy(item.directory_path)}>{t("media.q_copy")}</UiButton>
            </>}
          </>}
        </>}
      </dialog>
    }
  },
})
