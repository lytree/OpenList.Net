import { computed, defineComponent, ref, watch, type PropType } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiSwitch, UiTag } from "~/ui"
import { pathDir, pathJoin } from "~/utils/path"
import { humanSize } from "~/utils/format"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import VideoJsStage from "~/components/player/VideoJsStage"
import type { Obj } from "~/api/types"
import type { PreviewChildProps } from "./types"

const AUTO_NEXT_KEY = "preview_video_auto_next"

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
 * 画中画、倍速与字幕都交给它，这里只保留「同目录切集 / 自动连播」这一层。
 *
 * 播放列表：宿主会注入「同目录全部视频」，这是切上一集/下一集的主来源；
 * 后端 `related`（同目录同前缀兄弟）只在目录列表拿不到时兜底。
 */
export default defineComponent({
  name: "VideoPreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    src: { type: String, required: true },
    path: { type: String, required: true },
    playlist: { type: Array as PropType<Obj[]>, default: () => [] },
    playlistPlay: { type: Function as PropType<(index: number) => void>, default: undefined },
  },
  setup(props) {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()

    // 视频自动播放由设置项 video_autoplay 控制（默认关）。
    const autoplay = settings.getBool("video_autoplay")

    const autoNext = ref(localStorage.getItem(AUTO_NEXT_KEY) !== "false")
    const failed = ref(false)

    // 宿主切换播放列表条目时组件不重建（只有 path/src 变化），失败态要跟着新片源复位。
    watch(
      () => props.src,
      () => {
        failed.value = false
      },
    )

    /** 播放列表 = 宿主给的「同目录视频」，拿不到时退回后端 related，按名字排序保证顺序稳定。 */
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
      // 宿主注入的列表由宿主完成导航（路径拼接 + 保持预览器）
      if (props.playlistPlay) {
        props.playlistPlay(index)
        return
      }
      const target = pathJoin(pathDir(props.path), item.name)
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

    return () => (
      <div class="ol-video-preview">
        <div class="ol-media-stage">
          {failed.value ? (
            <div class="ol-preview-empty">{t("home.preview.play_failed")}</div>
          ) : (
            <VideoJsStage
              src={props.src}
              autoplay={autoplay}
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
            <UiButton size="small" disabled={playlist.value.length <= 1} onClick={playPrev}>
              {t("home.preview.prev")}
            </UiButton>
            <UiButton size="small" disabled={playlist.value.length <= 1} onClick={playNext}>
              {t("home.preview.next")}
            </UiButton>
          </div>
        </div>

        {playlist.value.length > 1 && (
          <div class="ol-playlist">
            {playlist.value.map((item, index) => (
              <UiTag
                key={item.name}
                size="small"
                class="ol-playlist-item"
                onClick={() => playAt(index)}
              >
                <span title={`${item.name} · ${humanSize(item.size ?? 0)}`}>{item.name}</span>
              </UiTag>
            ))}
          </div>
        )}
      </div>
    )
  },
})
