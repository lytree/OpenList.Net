import {
  computed,
  defineComponent,
  nextTick,
  onMounted,
  onUnmounted,
  ref,
  watch,
  type PropType,
} from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiIcon, UiSwitch } from "~/ui"
import { Close, VideoPlay } from "~/ui/icons"
import { pathDir, pathJoin } from "~/utils/path"
import { humanSize } from "~/utils/format"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import { getToken } from "~/api/client"
import { fsGet } from "~/api/fs"
import { mediaLocatePlayback, type MediaFile, type MediaPlaybackLocation } from "~/api/media"
import { rawLink } from "~/utils/link"
import VideoJsStage from "~/components/player/VideoJsStage"
import TheaterIcon from "~/components/player/TheaterIcon"
import { useMediaTracks } from "~/components/player/useMediaTracks"
import {
  resumeFromLocation,
  usePlaybackController,
} from "~/components/player/usePlaybackController"
import type { Obj } from "~/api/types"
import type { PreviewChildProps } from "./types"

const AUTO_NEXT_KEY = "preview_video_auto_next"

/**
 * 播放列表切集的目标路径（一次性）。
 *
 * 切集时文件列表会先进入 loading，`PreviewHost` 连同本组件一起卸载重建，
 * 组件内的 ref 存不住「这一集是切过来的」—— 用模块级标记把起播意图带过这次重挂，
 * 新实例只在路径匹配时消费它（不匹配就丢弃，避免影响别的文件）。
 */
let pendingPlayPath: string | null = null

/** 播放列表条目：优先用宿主注入的完整列表，退回后端 `related` 的序列信息。 */
interface PlaylistEntry {
  name: string
  size?: number
}

/**
 * 视频预览。
 *
 * 媒体源直接用 `/p/{path}`（后端签名代理，支持 Range，拖动进度条不会整份重下）。
 * 播放内核与媒体详情页共用 `VideoJsStage`（本地打包的 Video.js）：控制条、全屏、
 * 画中画、倍速与字幕都交给它，这里只保留「同目录切集 / 自动连播 / 视图模式」这一层。
 *
 * 播放列表：宿主会注入「同目录图片 + 视频」的混合队列，这是切上一集/下一集的主来源；
 * 队列里的下一项若是一张图片，连播会自然接到图片预览器（反向亦然）。
 * 后端 `related`（同目录同前缀兄弟）只在目录列表拿不到时兜底。
 *
 * **剧院模式**：状态由宿主（`PreviewHost`）持有 —— 右上角工具条与播放器下方工具条
 * 都要能切换它，两处共用同一份状态才不会打架。这里只负责「处于剧院模式时的排布」
 * 与退出动作（Esc / 关闭按钮）。
 *
 * **键盘**：播放控制（空格 / ←→ 快进退 / ↑↓ 音量 / M / F / D / [ ]）由
 * `VideoJsStage` 接管，预览页里播放器独占主内容区，因此整页生效；
 * `Shift+←` / `Shift+→` 切上一集 / 下一集。
 */
export default defineComponent({
  name: "VideoPreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    src: { type: String, required: true },
    path: { type: String, required: true },
    playlist: { type: Array as PropType<Obj[]>, default: () => [] },
    playlistPlay: { type: Function as PropType<(index: number) => void>, default: undefined },
    /** 是否处于剧院模式（宿主持有，见文件头注释）。 */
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
    const playRequested = pendingPlayPath === props.path
    pendingPlayPath = null
    const switchAutoplay = ref(playRequested)

    const autoNext = ref(localStorage.getItem(AUTO_NEXT_KEY) !== "false")
    const listRef = ref<HTMLElement | null>(null)

    // ---- 统一播放控制器：定位媒体元数据 + 续播 / 进度 / 重试 ------------------
    /** 当前实际播放地址：重试时用 fs/get 重新签一次再更新它。 */
    const currentSrc = ref(props.src)
    /** 路径对应的媒体条目/文件元数据；未入库或不可见时为 null。 */
    const location = ref<MediaPlaybackLocation | null>(null)
    /** 起播位置（秒）：定位到带续播点的媒体文件后填入，由视频舞台消费一次。 */
    const startAt = ref(0)
    /** 舞台已上报的播放位置：定位迟到时据此决定是否还跳续播点。 */
    const observedSeconds = ref(0)
    const problem = ref("")
    const retrying = ref(false)
    let locateToken = 0

    const mediaItemId = computed(() => location.value?.item_id ?? 0)
    const { loadSubtitles, loadDanmaku, subtitleTracks, danmakuItems, clearTracks } =
      useMediaTracks(mediaItemId)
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
      const resp = await mediaLocatePlayback(path)
      if (token !== locateToken || path !== props.path) return
      const data = resp.code === 200 ? (resp.data ?? null) : null
      if (!data || !data.item_id || !data.file_id) {
        location.value = null
        return
      }
      location.value = data
      const file = { path } as MediaFile
      void loadSubtitles(file)
      void loadDanmaku(file)
      // 用户若已经先看了一段，别再把人拉回续播点；会话从当前位置起算。
      const watched = observedSeconds.value
      const resume = watched > 5 ? 0 : resumeFromLocation(data, data.file_states)
      startAt.value = resume
      playback.start({
        itemId: data.item_id,
        fileId: data.file_id,
        startAt: watched > 5 ? watched : resume,
        title: data.title,
        path,
      })
    }

    // 宿主切集（path 变化）时组件可能复用：收尾上一集、清掉元数据与字幕，再定位新文件。
    watch(
      () => props.path,
      () => {
        locateToken++
        playback.finish()
        location.value = null
        startAt.value = 0
        observedSeconds.value = 0
        problem.value = ""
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
        problem.value = ""
      },
    )

    /** 播放失败后的重试：重新签一次地址；签名没变时靠 reloadKey 让舞台原位重载。 */
    async function retryPlayback() {
      if (retrying.value) return
      retrying.value = true
      try {
        const resp = await fsGet(props.path)
        if (resp.code !== 200 || !resp.data) {
          problem.value = resp.message || t("media.play_failed")
          return
        }
        problem.value = ""
        const next = rawLink(props.path, resp.data.raw_url, resp.data.sign)
        // 舞台切源会从 0 开始读 startAt：把重试前看到的秒数交回去，别让「重试」变成「从头看」。
        if (observedSeconds.value > 5) startAt.value = observedSeconds.value
        if (next === currentSrc.value) playback.retry()
        else currentSrc.value = next
      } finally {
        retrying.value = false
      }
    }

    /** 播放列表 = 宿主给的「同目录图片 + 视频」混合队列，拿不到时退回后端 related，按名字排序保证顺序稳定。 */
    const playlist = computed<PlaylistEntry[]>(() => {
      const host = props.playlist
      if (host && host.length > 0) {
        return host.map((item) => ({ name: item.name, size: item.size }))
      }
      const related = props.obj.related ?? []
      return [...new Set([props.obj.name, ...related.map((item) => item.name)])]
        .sort((a, b) => a.localeCompare(b, "zh-CN", { numeric: true }))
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
      pendingPlayPath = target
      // 宿主注入的列表由宿主完成导航（路径拼接 + 保持预览器）
      if (props.playlistPlay) {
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
      playback.setDuration(length)
    }

    function onProgress(seconds: number, length: number) {
      observedSeconds.value = seconds
      playback.progress(seconds, length)
    }

    function onEnded() {
      playback.complete()
      if (autoNext.value) playNext()
    }

    /** 弹幕在线拉取并落盘后，按同一读取路径重新加载本地弹幕。 */
    function onDanmakuSaved() {
      if (location.value) void loadDanmaku({ path: props.path } as MediaFile)
    }

    function onToggleAutoNext(value: string | number | boolean) {
      autoNext.value = Boolean(value)
      localStorage.setItem(AUTO_NEXT_KEY, String(autoNext.value))
    }

    // ---- 剧院模式 --------------------------------------------------------
    /**
     * 剧院模式开关的「本地位」：宿主会给 `theater` 并接 `theaterChange`，
     * 但组件也想在没接监听时自洽（否则点按钮毫无反应）。两边同步见下面的 watch。
     */
    const theaterOpen = ref(props.theater)
    watch(
      () => props.theater,
      (open) => {
        theaterOpen.value = open
      },
    )

    /** 当前集滚进可视区：剧院模式下列表是独立滚动容器，切集后不跟过去就找不到。 */
    function revealActive() {
      void nextTick(() => {
        const row = listRef.value?.querySelector(".ol-playlist-row.is-active") as HTMLElement | null
        row?.scrollIntoView?.({ block: "nearest" })
      })
    }

    function setTheater(open: boolean) {
      if (theaterOpen.value === open) return
      theaterOpen.value = open
      emit("theaterChange", open)
    }

    function closeTheater() {
      setTheater(false)
    }

    // 剧院模式铺满视口：锁住页面滚动，否则滚轮会滚到被盖住的背景内容。
    watch(
      theaterOpen,
      (open) => {
        document.body.classList.toggle("ol-theater-lock", open)
        if (open) revealActive()
      },
      { immediate: true },
    )

    // 切集（列表换行）后也把当前集带到视野里。
    watch(currentIndex, () => {
      if (theaterOpen.value) revealActive()
    })

    function onKeydown(event: KeyboardEvent) {
      if (event.key !== "Escape" || !theaterOpen.value) return
      event.preventDefault()
      closeTheater()
    }

    onMounted(() => window.addEventListener("keydown", onKeydown))

    onUnmounted(() => {
      window.removeEventListener("keydown", onKeydown)
      document.body.classList.remove("ol-theater-lock")
    })

    return () => (
      <div
        class={[
          "ol-video-preview",
          theaterOpen.value && "is-theater",
          playlist.value.length > 1 && "has-playlist",
        ]}
      >
        {/* 剧院模式的标题行：铺满视口后需要知道「现在在放什么」，以及一个明确的出口。 */}
        {theaterOpen.value ? (
          <div class="ol-theater-head">
            <span class="ol-theater-title" title={props.obj.name}>
              {props.obj.name}
            </span>
            <button type="button" class="ol-theater-exit" onClick={closeTheater}>
              <UiIcon>
                <Close />
              </UiIcon>
              {t("global.exit_theater")}
            </button>
          </div>
        ) : null}

        <div class="ol-media-stage">
          <VideoJsStage
            src={currentSrc.value}
            autoplay={autoplay || switchAutoplay.value}
            startAt={startAt.value}
            fileId={location.value?.file_id ?? 0}
            itemId={mediaItemId.value}
            filePath={props.path}
            tracks={subtitleTracks.value}
            danmaku={danmakuItems.value}
            reloadKey={playback.reloadKey.value}
            theater={theaterOpen.value}
            shortcutsGlobal={true}
            hasPrev={playlist.value.length > 1}
            hasNext={playlist.value.length > 1}
            onPrev={playPrev}
            onNext={playNext}
            onTheaterChange={(open: boolean) => setTheater(open)}
            onLoaded={onLoaded}
            onProgress={onProgress}
            onPaused={(seconds: number) => playback.pause(seconds)}
            onSeek={() => playback.seek()}
            onDanmakuSaved={onDanmakuSaved}
            onEnded={onEnded}
            onError={(reason: string) => (problem.value = reason || t("media.play_failed"))}
          />
          {/* 播放问题横幅：外壳与播放器都保留，重试会重新签地址并原位重载。 */}
          {problem.value ? (
            <div class="ol-mediaplayer-problem is-fatal ol-preview-problem">
              <span class="ol-mediaplayer-problem-text">{problem.value}</span>
              <UiButton size="small" loading={retrying.value} onClick={() => void retryPlayback()}>
                {t("media.retry")}
              </UiButton>
            </div>
          ) : null}
        </div>

        <div class="ol-preview-toolbar ol-preview-toolbar-wrap">
          <span class="ol-preview-hint">
            {currentIndex.value + 1} / {playlist.value.length}
          </span>
          <div class="ol-preview-toolbar-right">
            <span class="ol-preview-hint">{t("home.preview.auto_next")}</span>
            <UiSwitch
              modelValue={autoNext.value}
              size="small"
              onUpdate:modelValue={onToggleAutoNext}
            />
            <span title={`${t("home.preview.prev")} (Shift+←)`}>
              <UiButton size="small" disabled={playlist.value.length <= 1} onClick={playPrev}>
                {t("home.preview.prev")}
              </UiButton>
            </span>
            <span title={`${t("home.preview.next")} (Shift+→)`}>
              <UiButton size="small" disabled={playlist.value.length <= 1} onClick={playNext}>
                {t("home.preview.next")}
              </UiButton>
            </span>
            <span
              class="ol-theater-toggle"
              title={theaterOpen.value ? t("global.exit_theater") : t("global.theater")}
            >
              <UiButton
                size="small"
                type={theaterOpen.value ? "primary" : "default"}
                onClick={() => setTheater(!theaterOpen.value)}
              >
                <UiIcon>
                  <TheaterIcon />
                </UiIcon>
              </UiButton>
            </span>
          </div>
        </div>

        {/* 播放列表：竖向列表（每行序号 + 文件名 + 大小），剧院模式下列表移到右侧栏。 */}
        {playlist.value.length > 1 && (
          <div class="ol-playlist-panel">
            <div class="ol-playlist-head">
              <UiIcon>
                <VideoPlay />
              </UiIcon>
              <span>{t("global.playlist")}</span>
              <span class="ol-playlist-count">{playlist.value.length}</span>
            </div>
            <ul class="ol-playlist" ref={listRef}>
              {playlist.value.map((item, index) => (
                <li key={item.name}>
                  <button
                    type="button"
                    class={["ol-playlist-row", index === currentIndex.value && "is-active"]}
                    aria-current={index === currentIndex.value ? "true" : undefined}
                    onClick={() => playAt(index)}
                  >
                    <span class="ol-playlist-index">{String(index + 1).padStart(2, "0")}</span>
                    <span class="ol-playlist-name" title={item.name}>
                      {item.name}
                    </span>
                    {(item.size ?? 0) > 0 ? (
                      <span class="ol-playlist-size">{humanSize(item.size ?? 0)}</span>
                    ) : null}
                  </button>
                </li>
              ))}
            </ul>
          </div>
        )}
      </div>
    )
  },
})
