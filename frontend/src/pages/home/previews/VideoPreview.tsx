import { siblingSubtitle } from "~/utils/siblingSubtitle"
import { subtitleToVtt } from "~/utils/subtitles"
import type { PlayerSubtitleTrack } from "~/components/player/types"
import { localResume } from "~/utils/localResume"
import { getActivePinia } from "pinia"
import { useUserStore } from "~/stores/user"
import {
  computed,
  defineComponent,
  onUnmounted,
  ref,
  watch,
  type PropType,
} from "vue"
import { useRoute, useRouter } from "vue-router"
import { toast } from "~/ui"
import { pathDir, pathJoin } from "~/utils/path"
import { compareNatural } from "~/utils/list"
import { parseExternalPlayers } from "~/utils/externalPlayers"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import { getToken } from "~/api/client"
import { fsGet } from "~/api/fs"
import { mediaLocatePlayback, type MediaFile, type MediaPlaybackLocation } from "~/api/media"
import { rawLink } from "~/utils/link"
import MediaPlayer from "~/pages/media/MediaPlayer"
import { useMediaTracks } from "~/components/player/useMediaTracks"
import {
  resumeFromLocation,
  usePlaybackController,
} from "~/components/player/usePlaybackController"
import type { Obj } from "~/api/types"
import type { PreviewChildProps } from "./types"


/**
 * 播放列表切集的目标路径（一次性）。
 *
 * 切集时宿主保留目录列表，按文件路径重新挂载播放器，
 * 组件内的 ref 存不住「这一集是切过来的」—— 用模块级标记把起播意图带过这次重挂，
 * 新实例只在路径匹配时消费它（不匹配就丢弃，避免影响别的文件）。
 */
let pendingPlay: { path: string; theater: boolean } | null = null

/** 播放列表条目：优先用宿主注入的完整列表，退回后端 `related` 的序列信息。 */
interface PlaylistEntry {
  name: string
  size?: number
}

/** 资源库负责路径定位、签名与同目录导航，播放布局由 MediaPlayer 统一处理。 */
export default defineComponent({
  name: "VideoPreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    src: { type: String, required: true },
    path: { type: String, required: true },
    hostList: Boolean,
    siblings: { type: Array as PropType<Obj[]>, default: () => [] },
    directoryPassword: { type:String, default:"" },
    toolbarTarget: Object as PropType<HTMLElement>,
    rotateTarget: Object as PropType<HTMLElement>,
    playing: Boolean,
    playlist: { type: Array as PropType<Obj[]>, default: () => [] },
    playlistPlay: { type: Function as PropType<(index: number) => void>, default: undefined },
    manualStep: { type: Function as PropType<(direction: -1 | 1) => void>, default: undefined },
    /** 剧院模式由预览宿主持有。 */
    theater: { type: Boolean, default: false },
  },
  emits: {
    /** 请求切换剧院模式；真正的状态写回由宿主完成。 */
    theaterChange: (_open: boolean) => true,
  },
  setup(props, { emit }) {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()

    // 视频自动播放由设置项 video_autoplay 控制（默认关）。
    const autoplay = settings.getBool("video_autoplay")
    /**
     * 切集后的起播：与 video_autoplay 解耦 —— 自动下一个 / 上一集下一集 / 点播放列表
     * 都是用户在播放器里的延续操作，新一集落地就该接着播，而不是停在首帧等再点一次。
     */
    const requested = pendingPlay?.path === props.path ? pendingPlay : null
    pendingPlay = null
    const switchAutoplay = ref(Boolean(requested))
    const theater = ref(props.theater || Boolean(requested?.theater))
    watch(() => props.theater, open => theater.value = open)
    if (theater.value && !props.theater) emit("theaterChange", true)

    const external = computed(() => parseExternalPlayers(settings.get("media_external_players")))

    // ---- 统一播放控制器：定位媒体元数据 + 续播 / 进度 / 重试 ------------------
    /** 当前实际播放地址：重试时用 fs/get 重新签一次再更新它。 */
    const currentSrc = ref(props.src)
    /** 路径对应的媒体条目/文件元数据；未入库或不可见时为 null。 */
    const location = ref<MediaPlaybackLocation | null>(null)
    /** 起播位置（秒）：定位到带续播点的媒体文件后填入，由视频舞台消费一次。 */
    const startAt = ref(0)
    /** 舞台已上报的播放位置：定位迟到时据此决定是否还跳续播点。 */
    const observedSeconds = ref(0)
    const retrying = ref(false)
    let locateToken = 0
    let local: ReturnType<typeof localResume> | undefined
    let changed = false
    let last = 0
    let duration = 0
    const offer = ref(0)
    const restart = ref(0)
    function flush() {
      if (changed && !offer.value) local?.save(observedSeconds.value, duration)
    }
    window.addEventListener("pagehide", flush)

    const mediaItemId = computed(() => location.value?.item_id ?? 0)
    const { loadSubtitles, loadDanmaku, subtitleTracks, danmakuItems, clearTracks } =
      useMediaTracks(mediaItemId)
    const sidecars = ref<PlayerSubtitleTrack[]>([])
    watch([() => props.path, () => props.siblings, () => props.directoryPassword, location], async (_,__,cleanup) => {
      const controller = new AbortController()
      const urls:string[] = []
      sidecars.value = []
      cleanup(() => { controller.abort(); urls.forEach(url => URL.revokeObjectURL(url)) })
      if (location.value) return
      const path = props.path
      for (const sub of props.siblings.filter(s => !s.is_dir && s.size > 0 && s.size <= 2_000_000 &&
        siblingSubtitle(props.obj.name,s.name)).slice(0,12)) {
        if (controller.signal.aborted) return
        try {
          const target = pathJoin(pathDir(path),sub.name)
          const reply = await fsGet(target,props.directoryPassword,controller.signal)
          if (controller.signal.aborted || reply.code !== 200 || !reply.data) continue
          const url = new URL(rawLink(target,reply.data.raw_url,reply.data.sign),document.baseURI)
          if (url.origin !== window.location.origin) continue
          const raw = await fetch(url,{signal:controller.signal,redirect:"error"})
          if (!raw.ok) continue
          const text = subtitleToVtt(await raw.text(),sub.name.split(".").pop()!)
          if (controller.signal.aborted || !text || path !== props.path) continue
          const src = URL.createObjectURL(new Blob([text],{type:"text/vtt"}))
          urls.push(src)
          sidecars.value = [...sidecars.value,{src,label:sub.name,lang:"und"}]
        } catch { /* Optional sidecar */ }
      }
    },{immediate:true})
    const playback = usePlaybackController({ loggedIn: () => Boolean(getToken()) })

    /**
     * 按 VFS 路径定位媒体文件（元数据、续播点、字幕与弹幕）。
     *
     * 预览页只有路径；定位成功后才把 itemId/fileId 交给舞台（时间轴精灵图、转码探测、
     * 弹幕/书签持久化都依赖它们），并开启观看会话。定位失败/未入库时照常播放，只是不记进度。
     */
    async function loadLocation() {
      const path = props.path
      const token = ++locateToken
      const resp = await mediaLocatePlayback(path).catch(() => null)
      if (token !== locateToken || path !== props.path) return
      if (!resp) return
      const data = resp.code === 200 ? (resp.data ?? null) : null
      if (!data || !data.item_id || !data.file_id) {
        location.value = null
        if (resp.code === 200) {
          const name = getActivePinia() ? useUserStore().username : ""
          if (getToken() && !name) return
          local = localResume(getToken() ? "user:"+name : "guest",path,props.obj)
          if (!changed) offer.value = local.read()
        }
        return
      }
      location.value = data
      const file = { path } as MediaFile
      void loadSubtitles(file)
      void loadDanmaku(file)
      // 用户若已经先看了一段，别再把人拉回续播点；会话从当前位置起算。
      const watched = observedSeconds.value
      const resume = changed || watched > 5 ? 0 : resumeFromLocation(data, data.file_states)
      startAt.value = resume
      playback.start({
        itemId: data.item_id,
        fileId: data.file_id,
        startAt: changed || watched > 5 ? watched : resume,
        title: data.title,
        path,unitId:data.unit_id,unitRevision:data.unit_revision??0,
      })
    }

    // 宿主切集（path 变化）时组件可能复用：收尾上一集、清掉元数据与字幕，再定位新文件。
    watch(
      () => props.path,
      () => {
        locateToken++
        flush()
        local = undefined
        changed = retrying.value = false
        last = duration = offer.value = 0
        playback.finish()
        location.value = null
        startAt.value = 0
        observedSeconds.value = 0
        currentSrc.value = props.src
        clearTracks()
        void loadLocation()
      },
      { immediate: true },
    )

    // 同一文件换了签名地址（宿主重载等）：跟随更新播放源并清掉错误提示。
    watch(
      () => props.src,
      (src) => {
        currentSrc.value = src
      },
    )

    /** 播放器已发起重试，这里补签过期的地址。 */
    async function retryPlayback() {
      if (retrying.value) return
      const request = locateToken
      retrying.value = true
      try {
        const path = props.path
        const resp = await fsGet(path,props.directoryPassword)
        if (request !== locateToken || path !== props.path) return
        if (resp.code !== 200 || !resp.data) {
          toast.error(resp.message || t("media.play_failed"))
          return [401,403,404].includes(resp.code) ? false : undefined
        }
        const next = rawLink(props.path, resp.data.raw_url, resp.data.sign)
        // 舞台切源会从 0 开始读 startAt：把重试前看到的秒数交回去，别让「重试」变成「从头看」。
        if (observedSeconds.value > 5) startAt.value = observedSeconds.value
        currentSrc.value = next
        return true
      } catch {
        toast.error(t("media.play_failed"))
      } finally {
        if (request === locateToken) retrying.value = false
      }
    }

    /** 宿主提供同目录图片和视频，独立预览时按文件名排序。 */
    const playlist = computed<PlaylistEntry[]>(() => {
      const host = props.playlist
      if (host && host.length > 0) {
        return host.map((item) => ({ name: item.name, size: item.size }))
      }
      const related = props.obj.related ?? []
      return [...new Set([props.obj.name, ...related.map((item) => item.name)])]
        .sort(compareNatural)
        .map((name) => ({
          name,
          size:
            name === props.obj.name
              ? props.obj.size
              : related.find((item) => item.name === name)?.size,
        }))
    })

    const currentIndex = computed(() =>
      playlist.value.findIndex((item) => item.name === props.obj.name),
    )

    function playAt(index: number) {
      const item = playlist.value[index]
      if (!item) return
      const target = pathJoin(pathDir(props.path), item.name)
      switchAutoplay.value = true
      if (!props.hostList) pendingPlay = { path: target, theater: theater.value }
      // 宿主注入的列表由宿主完成导航（路径拼接 + 保持预览器）
      if (props.playlistPlay && props.playlist.length) {
        props.playlistPlay(index)
        return
      }
      void router.replace({
        path: route.path,
        query: { ...route.query, path: target, preview: "video" },
      })
    }

    function playPrev() {
      const total = playlist.value.length
      if (total <= 1 || currentIndex.value < 0) return
      playAt((currentIndex.value - 1 + total) % total)
    }

    function playNext() {
      const total = playlist.value.length
      if (total <= 1 || currentIndex.value < 0) return
      playAt((currentIndex.value + 1) % total)
    }

    function onLoaded(length: number) {
      duration = length
      playback.setDuration(length)
    }

    function onProgress(seconds: number, length: number) {
      observedSeconds.value = seconds
      if (length > 0) duration = length
      if (seconds > 5) changed = true
      if (!offer.value && Math.abs(seconds-last) >= 10) { last = seconds; flush() }
      playback.progress(seconds, length)
    }

    const episodes = computed(() => playlist.value.map(row => ({
      name: row.name, path: pathJoin(pathDir(props.path), row.name), size: row.size ?? 0,
    })))
    onUnmounted(() => { locateToken++; flush(); window.removeEventListener("pagehide", flush) })

    return () => (
      <div style="display:contents">
      {offer.value > 0 && <div style="position:absolute;z-index:100;top:15%;left:10%;background:#fff;color:#111;padding:10px">
        <button onClick={() => { startAt.value = offer.value; offer.value = 0 }}>继续播放 {Math.floor(offer.value/60)}:{String(Math.floor(offer.value%60)).padStart(2,"0")}</button>
        <button onClick={() => { local?.clear(); changed = true; observedSeconds.value = last = offer.value = 0; restart.value++ }}>从头播放</button>
      </div>}
      {location.value?.graph_libraries?.length ? <div data-graph-resource-libraries class="ol-media-facet-row" style="display:flex;flex-wrap:wrap;padding:6px 10px;gap:6px;">
        <span>{t("media.graph_library_scope")}</span>
        {location.value.graph_libraries.map(lib => <button key={lib.id} type="button" class="ol-media-chip-tag" onClick={()=>void router.push({name:"media-item",params:{id:location.value?.item_id},query:{library_id:lib.id,focus:location.value?.file_id}})}>{lib.name}</button>)}
      </div>:null}
      <MediaPlayer key={JSON.stringify([props.path, restart.value])}
        preview={true}
        toolbarTarget={props.toolbarTarget}
        rotateTarget={props.rotateTarget}
        theaterOpen={theater.value}
        onTheaterChange={open => { theater.value = open; emit("theaterChange", open) }}
        title={props.obj.name}
        src={currentSrc.value}
        autoplay={props.playing || autoplay || switchAutoplay.value}
        startAt={startAt.value}
        fileId={location.value?.file_id ?? 0}
        itemId={mediaItemId.value}
        filePath={props.path}
        externalPlayers={external.value}
        tracks={location.value ? subtitleTracks.value : sidecars.value}
        danmaku={danmakuItems.value}
        episodes={props.hostList ? [] : episodes.value}
        hasPrev={playlist.value.length > 1}
        hasNext={playlist.value.length > 1}
        nextLabel={playlist.value[(currentIndex.value + 1) % playlist.value.length]?.name}
        onEpisode={path => playAt(episodes.value.findIndex(row => row.path === path))}
        onPrev={() => props.manualStep ? props.manualStep(-1) : playPrev()}
        onNext={() => props.manualStep ? props.manualStep(1) : playNext()}
        onDuration={onLoaded}
        onProgress={onProgress}
        onPaused={s => { observedSeconds.value = s; if (!offer.value) flush(); playback.pause(s) }}
        onSeek={() => { changed = true; offer.value = 0; playback.seek() }}
        onCompleted={() => { local?.clear(); local = undefined; offer.value = 0; playback.complete() }}
        refreshSource={retryPlayback}
        onDanmakuSaved={() => { if (location.value) void loadDanmaku({ path: props.path } as MediaFile) }}
      /></div>
    )
  },
})
