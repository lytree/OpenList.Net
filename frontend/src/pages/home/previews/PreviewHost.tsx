import {
  computed,
  defineComponent,
  h,
  onErrorCaptured,
  onMounted,
  onUnmounted,
  ref,
  watch,
  type PropType,
} from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiAlert, UiButton, UiIcon, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { Download, FullScreen, Link, Refresh } from "~/ui/icons"
import TheaterIcon from "~/components/player/TheaterIcon"
import ThumbIcon from "~/components/ThumbIcon"
import FileName from "../FileName"
import { useSettingsStore } from "~/stores/settings"
import { humanSize, formatTime } from "~/utils/format"
import { downloadLink, rawLink } from "~/utils/link"
import { pathDir, pathJoin } from "~/utils/path"
import { fsList } from "~/api/fs"
import { type FsGetData, type Obj } from "~/api/types"
import { t } from "~/i18n"
import {
  buildMediaPlaylist,
  isMediaKind,
  parseExternalPreviews,
  parseExtList,
  parseIframePreviews,
  resolvePreviews,
  type MediaKind,
  type TypeExtMap,
} from "./registry"
import type { PreviewEntry, PreviewProps } from "./types"

/**
 * 预览器宿主。
 *
 * 职责只有四件：
 * 1. 按当前文件算出可用预览器（`registry.resolvePreviews`）；
 * 2. 选中项写进 URL `?preview=`，刷新/分享/前进后退都能回到同一个预览器；
 * 3. 渲染选中组件，并把子组件的渲染错误收敛成一条提示而不是白屏；
 * 4. 提供与预览器无关的通用动作（下载、新窗口打开、全屏）。
 *
 * 具体预览能力全部在各自组件里，宿主不认识任何文件类型。
 */
export default defineComponent({
  name: "PreviewHost",
  props: {
    obj: { type: Object as PropType<FsGetData>, required: true },
    /** 文件完整路径（`obj` 不含路径）。 */
    path: { type: String, required: true },
    password: { type: String, default: "" },
    provider: { type: String, default: "" },
  },
  setup(props) {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()

    /** 剧院模式：只对视频有意义，状态放在宿主 —— 右上角工具条与播放器工具条都要切换它。 */
    const theater = ref(false)

    /** 四类可配置扩展名（`audio_types` 等）：配了就整表替换内置表。 */
    const typeExts = computed<TypeExtMap>(() => ({
      audio: parseExtList(settings.get("audio_types")),
      video: parseExtList(settings.get("video_types")),
      image: parseExtList(settings.get("image_types")),
      text: parseExtList(settings.get("text_types")),
    }))

    const entries = computed<PreviewEntry[]>(() =>
      resolvePreviews(props.obj, {
        path: props.path,
        provider: props.provider,
        iframePreviews: parseIframePreviews(settings.get("iframe_previews")),
        externalPreviews: parseExternalPreviews(settings.get("external_previews")),
        typeExts: typeExts.value,
        downloadFirst: settings.getBool("preview_download_by_default"),
        archiveDefault: settings.getBool("preview_archives_by_default"),
      }),
    )

    const selectedKey = computed(() => String(route.query.preview ?? ""))
    /**
     * 当前条目：URL 指定的预览器不存在于本文件时（例如切换文件后沿用了
     * 上一个文件的 `?preview=`），退回列表第一项而不是报错。
     */
    const current = computed<PreviewEntry | undefined>(() => {
      const list = entries.value
      return list.find((entry) => entry.key === selectedKey.value) ?? list[0]
    })

    function select(key: string) {
      if (key === current.value?.key) return
      void router.replace({
        path: route.path,
        query: { ...route.query, preview: key },
      })
    }

    // ---- 同目录播放列表（图片 / 视频的「上一张 / 下一张」） ------------------
    const mediaKind = computed<MediaKind | null>(() => {
      const key = current.value?.key
      if (key === "image") return "image"
      if (key === "video") return "video"
      return null
    })

    /** 父目录条目：视频的 `related` 只覆盖同前缀兄弟，切集要的是整个目录。 */
    const siblingObjs = ref<Obj[]>([])
    let siblingSeq = 0

    const narrow = ref(window.innerWidth <= 1100)
    const foldKey = computed(() => narrow.value ? "files.panel.folded.mobile" : "media.panel.folded")
    const readFolded = () => (localStorage.getItem(foldKey.value) ?? String(narrow.value)) === "true"
    const folded = ref(readFolded())
    function updateLayout() {
      narrow.value = window.innerWidth <= 1100
    }
    onMounted(() => window.addEventListener("resize", updateLayout))
    onUnmounted(() => window.removeEventListener("resize", updateLayout))
    watch(narrow, () => { folded.value = readFolded() })
    function toggleList() {
      folded.value = !folded.value
      localStorage.setItem(foldKey.value, String(folded.value))
    }
    watch(
      [() => pathDir(props.path), () => props.password],
      async ([dir, password]) => {
        const seq = ++siblingSeq
        siblingObjs.value = []
        const resp = await fsList(dir, password, 1, 0)
        if (seq !== siblingSeq || resp.code !== 200) return
        siblingObjs.value = (resp.data.content ?? []).filter(item => !item.is_dir)
      },
      { immediate: true },
    )

    function openFile(item: Obj) {
      if (narrow.value && !folded.value) toggleList()
      if (item.name === props.obj.name) return
      const index = playlist.value.findIndex(row => row.name === item.name)
      if (mediaKind.value && index >= 0) return playlistPlay(index)
      void router.replace({
        path: route.path,
        query: { ...route.query, path: pathJoin(pathDir(props.path), item.name), preview: undefined },
      })
    }
    const tracks = computed(() => siblingObjs.value.filter(item => isMediaKind(item, "audio", typeExts.value)))
    /** 播放列表：同目录图片 + 视频混排（当前文件保证在内，列表没回来时也能切）。 */
    const playlist = computed<Obj[]>(() =>
      mediaKind.value
        ? buildMediaPlaylist(siblingObjs.value, props.obj, typeExts.value)
        : [],
    )

    /** 播放列表导航：改 URL 的 `path`，与视频播放器原来的切集方式一致。 */
    function playlistPlay(index: number) {
      const item = playlist.value[index]
      if (!item) return
      // 同类型沿用当前预览器（可能选过 360 / 外部播放器）；跨类型则切到对方的默认预览器
      const targetKind: MediaKind = isMediaKind(item, "image", typeExts.value) ? "image" : "video"
      const preview = targetKind === mediaKind.value ? (current.value?.key ?? targetKind) : targetKind
      void router.replace({
        path: route.path,
        query: {
          ...route.query,
          path: pathJoin(pathDir(props.path), item.name),
          preview,
        },
      })
    }

    /**
     * 换预览器（视频 → 图片 / 文本）时剧院模式必须复位：否则离开视频后整页仍被
     * 锁定滚动，而铺满视口的容器已经不存在。换集（只有 `path` 变化）不算，剧院保持不变。
     */
    watch(
      () => current.value?.key,
      () => (theater.value = false),
    )

    // ---- 子组件异常收敛 -------------------------------------------------
    const error = ref("")
    onErrorCaptured((err) => {
      error.value = String((err as Error)?.message ?? err)
      return false
    })
    watch(
      [() => current.value?.key, () => props.path],
      () => (error.value = ""),
    )

    // ---- 通用动作 -------------------------------------------------------
    const mediaUrl = computed(() => rawLink(props.path, props.obj.raw_url, props.obj.sign))
    const downloadUrl = computed(() => downloadLink(props.path, props.obj.sign))

    const directoryList = ref<HTMLElement>()
    const filter = ref("")
    const reverse = ref(false)
    const displayed = computed(() => {
      const keyword = filter.value.trim().toLowerCase()
      const rows = siblingObjs.value.map((item, index) => ({ item, index }))
        .filter(row => row.item.name.toLowerCase().includes(keyword))
      return reverse.value ? rows.reverse() : rows
    })
    watch([directoryList, () => props.obj.name, displayed], ([list], _, onCleanup) => {
      if (!list) return
      const center = () => {
        const row = list.querySelector<HTMLElement>('[aria-current="true"]')
        if (!row) return
        const bounds = list.getBoundingClientRect()
        const item = row.getBoundingClientRect()
        if (item.top < bounds.top) list.scrollTop += item.top - bounds.top
        else if (item.bottom > bounds.bottom) list.scrollTop += item.bottom - bounds.bottom
      }
      center()
      if (typeof ResizeObserver === "undefined") return
      const observer = new ResizeObserver(center)
      observer.observe(list)
      onCleanup(() => observer.disconnect())
    }, { flush: "post" })

    const stageRef = ref<HTMLElement | null>(null)
    const imageTools = ref<HTMLElement>()
    // 异步预览器挂载后再定位，避免目录加载和列表滚动反复抢走页面位置。
    watch([stageRef, mediaKind, () => props.path], ([stage, kind], _, onCleanup) => {
      if (!stage || !kind || typeof ResizeObserver === "undefined") return
      let frame = 0
      const locate = () => {
        const area = stage.querySelector<HTMLElement>(".ol-image-stage, .ol-mediaplayer-stage")
        if (!area) return
        mutations.disconnect()
        const resize = new ResizeObserver(() => {
          if (!area.clientHeight) return
          cancelAnimationFrame(frame)
          frame = requestAnimationFrame(() => {
            resize.disconnect()
            if (theater.value || document.fullscreenElement) return
            const header = document.querySelector(".ol-view-header")?.getBoundingClientRect()
            const top = Math.max(0, header?.bottom ?? 0)
            const card = stage.closest<HTMLElement>(".ui-card") ?? stage
            const rect = card.getBoundingClientRect()
            window.scrollBy({ top: rect.top - top - 12, behavior: "instant" })
          })
        })
        resize.observe(area)
        onCleanup(() => resize.disconnect())
      }
      const mutations = new MutationObserver(locate)
      mutations.observe(stage, { childList: true, subtree: true })
      locate()
      onCleanup(() => {
        mutations.disconnect()
        cancelAnimationFrame(frame)
      })
    }, { flush: "post" })
    const reloadTick = ref(0)

    /**
     * 全屏状态：按钮要跟着变 —— 全屏时换文案与强调色，否则同一颗按钮
     * 在两种状态下长得一模一样，看不出当前处于哪一档（退出全屏只能靠猜）。
     */
    const isFullscreen = ref(false)

    function syncFullscreen() {
      isFullscreen.value = Boolean(stageRef.value) && document.fullscreenElement === stageRef.value
    }

    onMounted(() => document.addEventListener("fullscreenchange", syncFullscreen))
    onUnmounted(() => document.removeEventListener("fullscreenchange", syncFullscreen))

    function toggleFullscreen() {
      const el = stageRef.value
      if (!el) return
      if (document.fullscreenElement) void document.exitFullscreen()
      else void el.requestFullscreen?.()
    }

    function reload() {
      // query 不变时路由不会重新导航，因此用自增 tick 强制重建预览组件
      reloadTick.value += 1
      error.value = ""
    }

    const childProps = computed<PreviewProps & Record<string, unknown>>(() => {
      const base = {
        ...(current.value?.props ?? {}),
        obj: props.obj,
        path: props.path,
        provider: props.provider,
        // 统一给子组件一个可靠的媒体源，避免每个组件各写一遍兜底逻辑
        src: mediaUrl.value,
        download_url: downloadUrl.value,
        // 归档预览据此判断条目类型，与主列表保持同一套可配置扩展名
        typeExts: typeExts.value,
      }
      if (current.value?.key === "audio") {
        return {
          ...base,
          trackIndex: tracks.value.findIndex(item => item.name === props.obj.name),
          trackCount: tracks.value.length,
          onTrackChange: (index: number) => {
            const track = tracks.value[index]
            if (track) openFile(track)
          },
        }
      }
      // 播放列表只注入给认这两个 prop 的图片/视频预览器，
      // 否则会作为普通 attrs 落到其它预览器根节点上
      if (!mediaKind.value) return base
      const media = { ...base, playlist: playlist.value, playlistPlay }
      // 剧院模式只有视频预览实现；图片预览没有这套排布，别把控制它的 prop 递过去
      if (mediaKind.value === "image") {
        const images = playlist.value.map((item, index) => ({ item, index }))
          .filter(({ item }) => item.name === props.obj.name || isMediaKind(item, "image", typeExts.value))
        return {
          ...media,
          toolbarTarget: isFullscreen.value ? undefined : imageTools.value,
          playlist: images.map(row => row.item),
          playlistPlay: (index: number) => {
            const row = images[index]
            if (row) playlistPlay(row.index)
          },
        }
      }
      // 视频连播跳过海报和截图，导航仍使用宿主混合列表的原始下标。
      const videos = playlist.value.map((item, index) => ({ item, index }))
        .filter(({ item }) => item.name === props.obj.name || isMediaKind(item, "video", typeExts.value))
      return {
        ...media,
        playlist: videos.map(row => row.item),
        playlistPlay: (index: number) => {
          const row = videos[index]
          if (row) playlistPlay(row.index)
        },
        hostList: true,
        theater: theater.value,
        onTheaterChange: (open: boolean) => (theater.value = open),
      }
    })

    return () => {
      const entry = current.value
      const count = playlist.value.length
      const index = playlist.value.findIndex(item => item.name === props.obj.name)
      const directoryToggle = siblingObjs.value.length > 1 && !theater.value && (
              <div class="ol-directory-tools">
                <button type="button" aria-expanded={!folded.value} onClick={toggleList}>
                  {t(folded.value ? "home.preview.show_files" : "home.preview.hide_files")} ({siblingObjs.value.length})
                </button>
              </div>
            )
      return (
        <div class="ol-preview">
          <div class="ol-preview-bar">
            <div class="ol-preview-meta">
              <span class="ol-preview-name" title={props.obj.name}><FileName obj={props.obj} /></span>
              <span class="ol-preview-sub">
                {humanSize(props.obj.size)} · {formatTime(props.obj.modified)}
              </span>
              {props.provider && (
                <UiTag size="small" type="info">
                  {props.provider}
                </UiTag>
              )}
            </div>

            {mediaKind.value === "image" && <div ref={imageTools} class="ol-image-tools" />}
            <div class="ol-preview-actions">
              {!isFullscreen.value && count > 1 && index >= 0 && <>
                <UiButton size="small" onClick={() => playlistPlay((index + count - 1) % count)}>{t("home.preview.prev")}</UiButton>
                <UiButton size="small" onClick={() => playlistPlay((index + 1) % count)}>{t("home.preview.next")}</UiButton>
                <span class="ol-preview-hint">{index + 1} / {count}</span>
              </>}
              {!isFullscreen.value && directoryToggle}
              {entries.value.length > 1 && (
                <UiSelect
                  modelValue={entry?.key ?? ""}
                  size="xs"
                  style={{ width: "clamp(112px, 10vw, 150px)" }}
                  onUpdate:modelValue={(value: string | number | boolean) => select(String(value))}
                >
                  {entries.value.map((item) => (
                    <UiSelectOption key={item.key} label={item.name} value={item.key} />
                  ))}
                </UiSelect>
              )}
              <div class="ol-preview-quick">
              <span title={t("global.refresh")}>
              <UiButton size="small" aria-label={t("global.refresh")} onClick={reload}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
              </UiButton>
              </span>
              <span title={t("home.preview.open_in_new_window")}>
              <UiButton size="small" aria-label={t("home.preview.open_in_new_window")} onClick={() => window.open(mediaUrl.value, "_blank", "noopener")}>
                <UiIcon>
                  <Link />
                </UiIcon>
              </UiButton>
              </span>
              <span title={t("home.toolbar.download")}>
              <UiButton
                aria-label={t("home.toolbar.download")}
                size="small"
                onClick={() => {
                  // 用隐藏链接触发浏览器原生下载，避免 window.open 被拦截
                  const a = document.createElement("a")
                  a.href = downloadUrl.value
                  a.download = props.obj.name
                  a.rel = "noopener"
                  document.body.appendChild(a)
                  a.click()
                  a.remove()
                }}
              >
                <UiIcon>
                  <Download />
                </UiIcon>
              </UiButton>
              </span>
              {/*
                视频才有剧院模式：右上角只放「切换视图」的开关，图标保持与播放器工具条一致。
                剧场态下这颗按钮会被铺满视口的播放器盖住，出口在播放器自己的标题行。
                原生 title 不能直接挂组件（TSX 类型拒绝），包一层 span 承载提示。
              */}
              {mediaKind.value === "video" ? (
                <span title={theater.value ? t("global.exit_theater") : t("global.theater")}>
                  <UiButton
                    size="small"
                    type={theater.value ? "primary" : "default"}
                    aria-label={theater.value ? t("global.exit_theater") : t("global.theater")}
                    onClick={() => (theater.value = !theater.value)}
                  >
                    <UiIcon>
                      <TheaterIcon />
                    </UiIcon>
                  </UiButton>
                </span>
              ) : null}
              <span
                title={isFullscreen.value ? t("home.preview.exit_fullscreen") : t("home.preview.fullscreen")}
              >
                <UiButton
                  size="small"
                  type={isFullscreen.value ? "primary" : "default"}
                  onClick={toggleFullscreen}
                  aria-label={isFullscreen.value ? t("home.preview.exit_fullscreen") : t("home.preview.fullscreen")}
                >
                  <UiIcon>
                    <FullScreen />
                  </UiIcon>
                </UiButton>
              </span>
              </div>
            </div>
          </div>

          <div class={["ol-preview-stage", mediaKind.value === "video" && "is-video"]} ref={stageRef}>
            {isFullscreen.value && directoryToggle}
            <div class={["ol-directory-body", !folded.value && !theater.value && siblingObjs.value.length > 1 && "is-open"]}>
            {error.value ? (
              <UiAlert
                type="error"
                showIcon={true}
                title={t("home.preview.failed_to_render", { message: error.value })}
                closable={false}
              />
            ) : entry ? (
              h(entry.component, { key: `${entry.key}:${reloadTick.value}:${entry.key === "image" ? "" : props.path}`, ...childProps.value })
            ) : null}
            {!folded.value && !theater.value && siblingObjs.value.length > 1 && (
              <aside class="ol-directory-panel" aria-label={t("home.preview.directory_files")}
                onKeydown={event => { if (event.key === "Escape") toggleList() }}>
                <div class="ol-directory-head">
                  <strong>{t("home.preview.directory_files")} ({siblingObjs.value.length})</strong>
                  <button type="button" aria-label={t("home.preview.hide_files")} onClick={toggleList}>×</button>
                </div>
                <div class="ol-directory-filter">
                  <input type="search" placeholder={t("home.nav.search")} aria-label={t("home.nav.search")}
                    value={filter.value} onInput={e => { filter.value = (e.target as HTMLInputElement).value }} />
                  <button type="button" aria-label={t(reverse.value ? "media.sort_asc" : "media.sort_desc")}
                    onClick={() => { reverse.value = !reverse.value }}>{reverse.value ? "↑" : "↓"}</button>
                </div>
                <div ref={directoryList} class="ol-directory-list">
                {!displayed.value.length && <small>{t("media.filter_results_count", { count: 0 })}</small>}
                {displayed.value.map(({item, index}) => (
                  <button key={item.name} type="button" title={item.name}
                    aria-current={item.name === props.obj.name ? "true" : undefined}
                    onClick={() => openFile(item)}>
                    <span>{item.thumb ? <ThumbIcon obj={item} size={32} /> : String(index + 1).padStart(2, "0")}</span>
                    <FileName obj={item} />
                    <small>{humanSize(item.size)}</small>
                  </button>
                ))}
                </div>
              </aside>
            )}
            </div>
          </div>
        </div>
      )
    }
  },
})
