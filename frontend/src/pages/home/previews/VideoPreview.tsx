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
import VideoJsStage from "~/components/player/VideoJsStage"
import TheaterIcon from "~/components/player/TheaterIcon"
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
    const failed = ref(false)
    const listRef = ref<HTMLElement | null>(null)

    // 宿主切换播放列表条目时组件不重建（只有 path/src 变化），失败态要跟着新片源复位。
    watch(
      () => props.src,
      () => {
        failed.value = false
      },
    )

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

    function onEnded() {
      if (autoNext.value) playNext()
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
          {failed.value ? (
            <div class="ol-preview-empty">{t("home.preview.play_failed")}</div>
          ) : (
            <VideoJsStage
              src={props.src}
              autoplay={autoplay || switchAutoplay.value}
              filePath={props.path}
              theater={theaterOpen.value}
              shortcutsGlobal={true}
              hasPrev={playlist.value.length > 1}
              hasNext={playlist.value.length > 1}
              onPrev={playPrev}
              onNext={playNext}
              onTheaterChange={(open: boolean) => setTheater(open)}
              onEnded={onEnded}
              onError={() => (failed.value = true)}
            />
          )}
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
