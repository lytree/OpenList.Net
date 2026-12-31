import { hasMediaArtwork } from "~/utils/mediaArtwork"
import MediaActions from "./MediaActions"
import { defineComponent, nextTick, onMounted, onUnmounted, ref, watch, type PropType } from "vue"
import { formatDuration } from "~/utils/format"
import { useRoute } from "vue-router"
import { Star, StarFilled, VideoCamera, VideoPlay } from "~/ui/icons"
import { UiCheckbox, UiEmpty, UiIcon, UiTag } from "~/ui"
import {
  MediaItemStatus,
  mediaImageLink,
  mediaItemStreamLink,
  mediaListItemFiles,
  type MediaItem,
  type UserMediaState,
} from "~/api/media"
import { t } from "~/i18n"

/**
 * 海报网格（媒体域内复用）。
 *
 * 从 `pages/media/index.tsx` 里抽出来的原因是 M4 第三片一次性多出四个需要
 * 「一屏海报」的页面（人物作品、片商作品、系列作品、播放列表详情）。
 * 复制四份海报卡片意味着四份「加载失败换占位块」的逻辑要同步维护。
 *
 * 与首页 `GridView` 的区别：那边是**文件**网格（图标 + 大小 + 时间 + 右键菜单），
 * 这边是**条目**网格（海报 + 评分 + 收藏 + 状态徽标），数据形状完全不同。
 */
export default defineComponent({
  name: "MediaGrid",
  props: {
    focusKey: String,
    items: { type: Array as PropType<MediaItem[]>, default: () => [] },
    hiddenFields: { type: Array as PropType<string[]>, default: () => [] },
    /** 已收藏的条目 id（父组件持有，切换后回传刷新）。 */
    favoriteIds: { type: Array as PropType<number[]>, default: () => [] },
    /**
     * 每条目的已看秒数（`UserMediaState.progress_seconds`）。
     * 只有「继续观看」这类上下文才有值；有值时卡片左下角显示「已看 N 分钟」。
     */
    durationSeconds: { type: Object as PropType<Record<number, number>>, default: () => ({}) },
    progressSeconds: {
      type: Object as PropType<Record<number, number>>,
      default: () => ({}),
    },
    emptyText: { type: String, default: "" },
    /** 是否显示右上角收藏星标（播放列表等场景可以关掉）。 */
    showFavorite: { type: Boolean, default: true },
    /**
     * 排版：`grid` 是自适应海报墙（媒体库/收藏/作品列表），
     * `strip` 是单行横滑条（媒体首页的「继续观看」）。
     * 卡片本身只有一份实现，只有容器与卡片宽度不同。
     */
    layout: { type: String as PropType<"grid" | "strip">, default: "grid" },
    /**
     * 卡片左上角的「移出清单」按钮文案。给 `null`（默认）就不渲染 ——
     * 只有「想看」这类**自己攒的清单**需要它：从清单里移除而不是打开条目。
     */
    removeLabel: { type: String, default: "" },
    /**
     * 选择模式（批量刮削）。
     * 打开后：整卡点击变成「勾选/取消」，海报左上角出现复选框，已选卡片描边高亮 ——
     * 这样在同一个网格里既能逛也能挑，不必再做一套「选择页」。
     */
    selectable: { type: Boolean, default: false },
    /** 已选条目 id（父级持有）。 */
    selectedIds: { type: Array as PropType<number[]>, default: () => [] },
  },
  emits: {
    open: (_item: MediaItem) => true,
    favorite: (_item: MediaItem) => true,
    changed: (_state: UserMediaState) => true,
    remove: (_item: MediaItem) => true,
    select: (_item: MediaItem) => true,
  },
  setup(props, { emit }) {
    const route = useRoute()
    let grid: HTMLElement | null = null
    const returnKey = () => "openlist.media.focus:" + (props.focusKey || route.fullPath)

    function openItem(item: MediaItem) {
      try { sessionStorage.setItem(returnKey(), String(item.id)) } catch { /* 存储不可用时继续导航 */ }
      emit("open", item)
    }

    async function restoreFocus() {
      await nextTick()
      let id: string | null = null
      try { id = sessionStorage.getItem(returnKey()) } catch { return }
      if (!id || !props.items.some(item => String(item.id) === id)) return
      const button = grid?.querySelector<HTMLElement>(`[data-media-title="${id}"]`)
      if (!button) return
      try { sessionStorage.removeItem(returnKey()) } catch { /* 忽略存储错误 */ }
      const strip = grid?.classList.contains("ol-media-strip") ? grid : null
      if (strip) {
        const bounds = button.getBoundingClientRect()
        const container = strip.getBoundingClientRect()
        if (bounds.left < container.left || bounds.right > container.right)
          strip.scrollLeft += bounds.left - container.left
      }
      button.focus({ preventScroll: true })
      if (props.focusKey) requestAnimationFrame(() => requestAnimationFrame(() => {
        if (document.activeElement === button) button.closest(".ol-media-card")?.scrollIntoView({ block: "center" })
      }))
    }
    onMounted(() => void restoreFocus())
    watch(() => props.items, () => void restoreFocus())
    const actions = ref<MediaItem>()
    /** 海报加载失败的条目：换成占位块而不是裂图（无 sidecar 的条目很常见）。 */
    const broken = ref<Set<number>>(new Set())

    const markBroken = (id: number) => {
      const next = new Set(broken.value)
      next.add(id)
      broken.value = next
    }

    // ---- 悬停静音预告（仅首页横滑条 `layout="strip"` 生效） --------------
    //
    // 3 秒是「看得出来想看」和「只是路过」的分界：短了会在扫视时到处起播，
    // 长了没人等得到。请求只在计时结束时才发（不是一 hover 就请求），移出即停。
    // 播放走媒体域自己的代理流端点 —— 游客没有签名直链，它支持 Range 也够用。
    const PREVIEW_DELAY_MS = 3000
    /** 浏览器 `<video>` 普遍能直接播的容器；mkv/avi 等交给详情页的外部播放器。 */
    const PREVIEW_VIDEO_EXT = /\.(mp4|m4v|webm|ogv|ogg|mov)$/i

    const preview = ref<{ id: number; src: string } | null>(null)
    let previewTimer: ReturnType<typeof setTimeout> | null = null
    /** 序号作废迟到的响应：移出/换卡后旧请求回来，不能把预告又贴上来。 */
    let previewToken = 0

    function stopPreview() {
      previewToken += 1
      if (previewTimer) {
        clearTimeout(previewTimer)
        previewTimer = null
      }
      preview.value = null
    }

    function startPreview(item: MediaItem) {
      if (props.layout !== "strip") return
      stopPreview()
      const token = previewToken
      previewTimer = setTimeout(async () => {
        previewTimer = null
        const resp = await mediaListItemFiles(item.id)
        if (token !== previewToken || resp.code !== 200) return
        const file = (resp.data ?? []).find((row) => PREVIEW_VIDEO_EXT.test(row.path))
        if (!file) return
        preview.value = { id: item.id, src: mediaItemStreamLink(item.id, file.path) }
      }, PREVIEW_DELAY_MS)
    }

    onUnmounted(stopPreview)

    const statusTag = (item: MediaItem) => {
      if (item.additional_read_only) return t("media.additional_source_readonly")
      if (item.status === MediaItemStatus.Pending) return t("media.status_pending")
      if (item.status === MediaItemStatus.Unmatched) return t("media.status_unmatched")
      return ""
    }

    return () => {
      if (props.items.length === 0) {
        return <UiEmpty description={props.emptyText || t("media.no_items")} />
      }
      const favoriteSet = new Set(props.favoriteIds)
      const selectedSet = new Set(props.selectedIds)
      const strip = props.layout === "strip"
      const show = (key: string) => !props.hiddenFields.includes(key)
      const current = actions.value
      return (
        <div ref={el => { grid = el as HTMLElement | null }} class={strip ? "ol-media-strip" : "ol-media-grid"}>
          {current && <MediaActions key={"actions-" + current.id} item={current}
            favorite={favoriteSet.has(current.id)} showFavorite={props.showFavorite}
            onFavorite={() => emit("favorite", current)} onChanged={state => emit("changed", state)}
            onClose={() => actions.value = undefined} />}
          {props.items.map((item) => {
            const fav = favoriteSet.has(item.id)
            const selected = selectedSet.has(item.id)
            const duration = props.durationSeconds[item.id] ?? 0
            const progress = show("progress") ? props.progressSeconds[item.id] ?? 0 : 0
            const year = show("year") && item.year
            const code = show("code") && item.code
            return (
              <div
                key={item.id}
                class={[
                  strip ? "ol-media-card is-strip" : "ol-media-card",
                  selected ? "is-selected" : "",
                ]
                  .filter(Boolean)
                  .join(" ")}
                onClick={() => (props.selectable ? emit("select", item) : openItem(item))}
                onContextmenu={(e: MouseEvent) => {
                  if (!props.selectable && !item.additional_read_only) { e.preventDefault(); stopPreview(); actions.value = item }
                }}
                onMouseenter={() => { if (!item.additional_read_only) startPreview(item) }}
                onMouseleave={stopPreview}
              >
                <div class="ol-media-poster">
                  {props.selectable ? (
                    // 选择模式下复选框只是视觉锚点：整卡点击已经负责勾选，
                    // 这里 stop 掉冒泡避免「点一次勾、再冒泡到卡片又取消」。
                    <span class="ol-media-select" onClick={(event: MouseEvent) => event.stopPropagation()}>
                      <UiCheckbox
                        size="small"
                        modelValue={selected}
                        aria-label={item.title}
                        onUpdate:modelValue={() => emit("select", item)}
                      />
                    </span>
                  ) : null}
                  {hasMediaArtwork(item) && !broken.value.has(item.id) ? (
                    <img
                      src={mediaImageLink(item.id)}
                      loading="lazy"
                      alt={item.title}
                      onError={() => markBroken(item.id)}
                    />
                  ) : (
                    <div class="ol-media-poster-fallback">
                      <UiIcon size={28}>
                        <VideoCamera />
                      </UiIcon>
                      <span>{t("media.no_poster")}</span>
                    </div>
                  )}
                  {/* 悬停 3 秒后的静音预告：盖在海报上，移出即卸载（同时停掉音频/网络）。 */}
                  {preview.value?.id === item.id ? (
                    <video
                      class="ol-media-preview"
                      src={preview.value.src}
                      muted={true}
                      autoplay={true}
                      loop={true}
                      playsinline={true}
                      onError={stopPreview}
                    />
                  ) : null}
                  {/* 悬停播放入口：整张海报都可点，这枚圆钮只是把「点了会播放」说清楚。
                      选择模式下它会让位给勾选，否则「点了会播放」与「点了会勾选」互相打架。 */}
                  {props.selectable ? null : (
                    <span class="ol-media-play" aria-hidden="true">
                      <span class="ol-media-play-icon">
                        <UiIcon size={20}>
                          <VideoPlay />
                        </UiIcon>
                      </span>
                    </span>
                  )}
                  {props.removeLabel ? (
                    <span
                      class="ol-media-remove"
                      title={props.removeLabel}
                      onClick={(event: MouseEvent) => {
                        event.stopPropagation()
                        emit("remove", item)
                      }}
                    >
                      {props.removeLabel}
                    </span>
                  ) : null}
                  {!props.selectable && !item.additional_read_only && <button type="button" class="ol-card-actions" aria-label={t("media.q_options")}
                    onClick={e => { e.stopPropagation(); stopPreview(); actions.value = item }}>•••</button>}
                  {show("rating") && item.rating && !props.removeLabel && !props.selectable ? <span class="ol-media-rating">★ {item.rating.toFixed(1)}</span> : null}
                  {duration > 0 && progress > 0 && <progress class="ol-watch-progress"
                    aria-label={t("media.state_progress")} max={duration} value={Math.min(duration, progress)} />}
                  {progress > 0 ? (
                    <span class="ol-media-progress">
                      {t("media.minutes_value", { minutes: Math.max(1, Math.round(progress / 60)) })}
                    </span>
                  ) : null}
                  {/* 选择模式下星标让位：同一张海报上「点星」与「点卡勾选」两种意图会互相误触。 */}
                  {props.showFavorite && !props.selectable ? (
                    <span
                      class={fav ? "ol-media-fav is-on" : "ol-media-fav"}
                      title={fav ? t("media.unfavorite") : t("media.favorite")}
                      onClick={(event: MouseEvent) => {
                        event.stopPropagation()
                        emit("favorite", item)
                      }}
                    >
                      <UiIcon size={13}>{fav ? <StarFilled /> : <Star />}</UiIcon>
                    </span>
                  ) : null}                </div>
                <button type="button" class="ol-media-card-title" title={item.title} data-media-title={item.id}
                  aria-label={item.title}
                  onClick={event => {
                    event.stopPropagation()
                    if (props.selectable) emit("select", item)
                    else openItem(item)
                  }}>
                  {item.card_title || item.title}
                </button>
                <div class="ol-media-card-sub">
                  <span class="ol-media-card-meta-line">
                    {year ? <span>{year}</span> : null}
                    {duration > 0 && <>
                      {year && <span class="ol-media-dot">·</span>}
                      <span>{formatDuration(duration)}</span>
                    </>}
                    {(year || duration > 0) && code ? <span class="ol-media-dot">·</span> : null}
                    {code ? <span class="ol-media-code">{code}</span> : null}
                  </span>
                  {(show("status") || item.additional_read_only) && statusTag(item) ? (
                    <UiTag size="sm" type="warning">
                      {statusTag(item)}
                    </UiTag>
                  ) : null}
                </div>
              </div>
            )
          })}
        </div>
      )
    }
  },
})
