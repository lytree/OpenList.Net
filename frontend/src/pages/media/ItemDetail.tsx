import { computed, defineComponent, onMounted, onUnmounted, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogClose, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiEmpty, UiIcon, UiInput, UiSelect, UiSelectOption, UiTag, toast } from "~/ui"
import {
  ArrowLeft,
  Plus,
  Refresh,
  Star,
  StarFilled,
  VideoCamera,
  View,
} from "@element-plus/icons-vue"
import {
  MediaItemStatus,
  mediaAddToPlaylist,
  mediaApplySubtitle,
  mediaGetItem,
  mediaGetState,
  mediaImageLink,
  mediaListItemFiles,
  mediaListPlaylists,
  mediaReportWatch,
  mediaScrapeItem,
  mediaSearchSubtitles,
  mediaUpdateState,
  type MediaFile,
  type MediaItem,
  type MediaPlaylistSummary,
  type SubtitleCandidate,
  type UserMediaState,
} from "~/api/media"
import { fsGet } from "~/api/fs"
import { rawLink, thumbLink } from "~/utils/link"
import { formatTime, humanSize } from "~/utils/format"
import { createWatchTracker } from "~/utils/watchSession"
import { useUserStore } from "~/stores/user"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import MediaPlayer from "./MediaPlayer"

/**
 * 条目详情页（/media/item/:id）。
 *
 * 三块信息各自独立取数，互不阻塞：
 * - 条目元数据（`/media/items/{id}`）；
 * - 文件清单（`/media/items/{id}/files`）—— 播放入口；
 * - 个人状态（`/media/items/{id}/state`）—— 收藏/看过/续播位置。
 *
 * 播放进度的**节流写回**在这里做（播放器只报「现在第几秒」）：
 * 10 秒一次 + 关播放器/离开页面时兜底一次。看完标记交给 ended 事件。
 */

/** 进度写回间隔（秒）。太密会把 /media/items/{id}/state 打成心跳接口。 */
const SAVE_INTERVAL_SECONDS = 10

/** 秒 → h:mm:ss（文件时长显示用）。 */
function formatDuration(seconds?: number | null): string {
  if (!seconds || seconds <= 0) return "-"
  const h = Math.floor(seconds / 3600)
  const m = Math.floor((seconds % 3600) / 60)
  const s = Math.floor(seconds % 60)
  const mm = String(m).padStart(2, "0")
  const ss = String(s).padStart(2, "0")
  return h > 0 ? `${h}:${mm}:${ss}` : `${m}:${ss}`
}

export default defineComponent({
  name: "MediaItemDetail",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()
    const settings = useSettingsStore()

    const item = ref<MediaItem | null>(null)
    const files = ref<MediaFile[]>([])
    const state = ref<UserMediaState | null>(null)
    const loading = ref(true)
    const scraping = ref(false)

    /** 正在播放的文件；null 表示播放器关着。 */
    const playing = ref<MediaFile | null>(null)
    const playerSrc = ref("")
    /** 播放文件在 `play()` 里现签的签名（拼缩略图占位图复用，不额外发 fs/get）。 */
    const playingSign = ref("")
    /** 续播位置（条目级进度，不区分文件 —— 见遗留说明）。 */
    const startAt = ref(0)
    let lastSavedSeconds = 0
    let lastSavedAt = 0

    /** 观看会话：起播/换文件各开一段，播完或关播放器收尾（口径见 utils/watchSession）。 */
    const watchSession = createWatchTracker(mediaReportWatch)

    const itemId = computed(() => Number(route.params.id))
    const genres = computed<string[]>(() => {
      try {
        const raw = item.value?.genres
        return raw ? (JSON.parse(raw) as string[]) : []
      } catch {
        return []
      }
    })

    async function load() {
      loading.value = true
      try {
        // 游客没有个人状态：`/media/items/{id}/state` 需要登录，跟着发只会拿到 401、
        // 被全局 401 处理踢回登录页 —— 所以游客只取公开的两份数据。
        const [itemResp, filesResp, stateResp] = await Promise.all([
          mediaGetItem(itemId.value),
          mediaListItemFiles(itemId.value),
          user.isLogin ? mediaGetState(itemId.value) : Promise.resolve(null),
        ])
        item.value = itemResp.code === 200 ? itemResp.data : null
        files.value = filesResp.code === 200 ? (filesResp.data ?? []) : []
        state.value = stateResp && stateResp.code === 200 ? stateResp.data : null
        lastSavedSeconds = state.value?.progress_seconds ?? 0
      } finally {
        loading.value = false
      }
    }

    onMounted(() => void load())
    watch(itemId, () => void load())

    // ---- 播放 -------------------------------------------------------------

    /**
     * 播放器占位图。
     *
     * 有海报就原样用海报（不覆盖）；没有海报时回退到文件缩略图 —— 视频取首帧、
     * PDF 取首页，否则进播放器先是一块黑屏。
     *
     * 退化条件：条目还没加载出来、`thumb_enable` 关闭、或播放器还没打开时返回空串。
     * `MediaPlayer` 把空串渲染成 `poster={undefined}`，所以既不会发请求，也不会有破图。
     */
    const playerPoster = computed(() => {
      const current = item.value
      if (!current) return ""
      if (current.poster_path) return mediaImageLink(current.id)
      if (!playing.value || !settings.getBool("thumb_enable")) return ""
      const edge = settings.getNumber("thumb_max_size", 320)
      return thumbLink(playing.value.path, playingSign.value, edge)
    })

    async function play(file: MediaFile) {
      // 直链要靠 fs/get 拿 raw_url（签名代理 /p/...）；没有 raw_url 就退回 /d。
      const resp = await fsGet(file.path)
      if (resp.code !== 200 || !resp.data) {
        toast.error(resp.message || t("media.play_failed"))
        return
      }
      playing.value = file
      playerSrc.value = rawLink(file.path, resp.data.raw_url, resp.data.sign)
      // 缩略图占位图复用同一份签名（签名与路径绑定，无需再打一次 fs/get）
      playingSign.value = resp.data.sign ?? ""
      // 条目级进度：只在播第一个文件时续播，切集从 0 开始（否则每集都从头几秒看起）
      startAt.value = playing.value.id === files.value[0]?.id ? (state.value?.progress_seconds ?? 0) : 0
      // 换文件就是新的一段会话：tracker 内部会先把上一段收尾。
      // 观看会话要登录（写库 + 计时长），游客纯看不记。
      if (user.isLogin) watchSession.start(itemId.value, file.id, startAt.value)
    }

    function closePlayer() {
      watchSession.end(lastSavedSeconds)
      playing.value = null
      playerSrc.value = ""
      playingSign.value = ""
    }

    function onProgress(seconds: number, duration = 0) {
      if (!playing.value) return
      // 游客没有进度可写（也没有个人状态可读），连节流判断都省了
      if (!user.isLogin) return
      const now = Date.now()
      const moved = Math.abs(seconds - lastSavedSeconds) >= SAVE_INTERVAL_SECONDS
      if (!moved || now - lastSavedAt < SAVE_INTERVAL_SECONDS * 1000) return
      void saveProgress(seconds, duration)
    }

    async function saveProgress(seconds: number, duration = 0) {
      lastSavedSeconds = seconds
      lastSavedAt = Date.now()
      // 会话心跳与进度写回同频：一个记"看到哪"，一个记"看了多久"。
      // 片长搭这趟车送出去——比例类度量（最远/离开位置）要靠它当分母。
      watchSession.beat(seconds, duration)
      const resp = await mediaUpdateState(itemId.value, {
        progress_seconds: Math.floor(seconds),
      })
      if (resp.code === 200 && resp.data) state.value = resp.data
    }

    /**
     * 片长一到手就交给会话跟踪器，不等下一个心跳。
     *
     * 续播位置大于 0 时，起播那一发上报发生在元数据加载**之前**，服务端那时还没有分母，
     * 这一段的最远比例只能是 0；补这一发才能让"看到百分之多少"从第一秒就准。
     */
    function onDuration(duration: number) {
      if (!user.isLogin) return
      watchSession.setDuration(duration)
    }

    /** 用户拖进度条：只计数，搭下一次心跳的车送出去。 */
    function onSeek() {
      if (!user.isLogin) return
      watchSession.seek()
    }

    function onEnded() {
      // 看完：标记 watched；进度清零，避免「看完了还从 47 分钟续播」
      const endedAt = lastSavedSeconds
      lastSavedSeconds = 0
      if (user.isLogin) {
        watchSession.end(endedAt, true)
        void mediaUpdateState(itemId.value, { watched: true, progress_seconds: 0 }).then((resp) => {
          if (resp.code === 200 && resp.data) state.value = resp.data
        })
      }
      // 自动连播下一集（按后端返回的文件顺序）
      const index = files.value.findIndex((file) => file.id === playing.value?.id)
      const next = files.value[index + 1]
      if (next) void play(next)
      else closePlayer()
    }

    onUnmounted(() => {
      // 离开页面兜底：播放器组件自己的 onUnmounted 也会 emit，双保险但不重复写
      if (!user.isLogin) return
      watchSession.end(lastSavedSeconds)
      if (playing.value && lastSavedSeconds > 0) {
        void mediaUpdateState(itemId.value, { progress_seconds: Math.floor(lastSavedSeconds) })
      }
    })

    // ---- 状态开关 ----------------------------------------------------------

    async function patchState(patch: Parameters<typeof mediaUpdateState>[1]) {
      const resp = await mediaUpdateState(itemId.value, patch)
      if (resp.code === 200 && resp.data) state.value = resp.data
      else toast.error(resp.message || "failed")
    }

    const toggleFavorite = () => void patchState({ favorite: !state.value?.favorite })
    const toggleWatched = () =>
      void patchState({
        watched: !state.value?.watched,
        // 手动标看过时把进度清掉，别再来续播提示
        progress_seconds: state.value?.watched ? (state.value?.progress_seconds ?? 0) : 0,
      })
    const toggleLater = () => void patchState({ watch_later: !state.value?.watch_later })

    async function scrape() {
      scraping.value = true
      try {
        const resp = await mediaScrapeItem(itemId.value)
        if (resp.code !== 200) toast.error(resp.message || "failed")
        else toast.success(t("media.scrape_queued"))
        await load()
      } finally {
        scraping.value = false
      }
    }

    // ---- 加入播放列表 ------------------------------------------------------

    const playlistDialog = ref(false)
    const playlists = ref<MediaPlaylistSummary[]>([])
    /** 选中的已有列表 id；0 表示「新建一个」。 */
    const pickedPlaylistId = ref(0)
    const newPlaylistName = ref("")
    const addingToPlaylist = ref(false)

    async function openPlaylistDialog() {
      pickedPlaylistId.value = 0
      newPlaylistName.value = ""
      playlistDialog.value = true
      const resp = await mediaListPlaylists()
      playlists.value = resp.code === 200 ? (resp.data ?? []) : []
    }

    /**
     * 提交「加入播放列表」。
     *
     * 走 `/media/playlists/add` 而不是「先建列表再追加」：后端在这个端点里
     * 一次完成「没有目标列表就新建」，前端少一次往返，也少一个「建好了但没加进去」的中间态。
     */
    async function confirmAddToPlaylist() {
      const current = item.value
      if (!current) return
      const name = newPlaylistName.value.trim()
      if (pickedPlaylistId.value === 0 && !name) {
        toast.warning(t("media.playlist_name_required"))
        return
      }
      addingToPlaylist.value = true
      try {
        const resp = await mediaAddToPlaylist({
          item_id: current.id,
          playlist_id: pickedPlaylistId.value || undefined,
          name: pickedPlaylistId.value ? undefined : name,
        })
        if (resp.code !== 200) {
          toast.error(resp.message || t("global.failed"))
          return
        }
        toast.success(
          t("media.added_to_playlist_named", { name: resp.data?.name ?? name }),
        )
        playlistDialog.value = false
      } finally {
        addingToPlaylist.value = false
      }
    }

    // ---- 字幕 --------------------------------------------------------------

    const SUBTITLE_LANGS = [
      { value: "zh-cn", label: "简体中文" },
      { value: "zh-tw", label: "繁體中文" },
      { value: "en", label: "English" },
      { value: "ja", label: "日本語" },
    ]

    const subtitleDialog = ref(false)
    const subtitleLang = ref("zh-cn")
    const subtitleLoading = ref(false)
    const subtitleCandidates = ref<SubtitleCandidate[]>([])
    /** 是否已搜过：区分「还没搜」与「搜了但没结果」两种空态。 */
    const subtitleSearched = ref(false)
    const applyingSubtitleId = ref("")

    async function searchSubtitles() {
      const current = item.value
      if (!current) return
      subtitleLoading.value = true
      try {
        const resp = await mediaSearchSubtitles(current.title, current.year, subtitleLang.value)
        if (resp.code === 200) {
          subtitleCandidates.value = resp.data ?? []
        } else {
          subtitleCandidates.value = []
          // 未配置 provider 时后端返回非 200，这里如实提示，不要伪装成「没有字幕」
          toast.error(resp.message || t("media.subtitle_not_configured"))
        }
        subtitleSearched.value = true
      } finally {
        subtitleLoading.value = false
      }
    }

    function openSubtitleDialog() {
      subtitleDialog.value = true
      subtitleCandidates.value = []
      subtitleSearched.value = false
      void searchSubtitles()
    }

    async function applySubtitle(candidate: SubtitleCandidate) {
      applyingSubtitleId.value = candidate.id
      try {
        const resp = await mediaApplySubtitle(itemId.value, candidate)
        if (resp.code !== 200) {
          toast.error(resp.message || t("global.failed"))
          return
        }
        toast.success(t("media.subtitle_applied", { path: resp.data ?? "" }))
        subtitleDialog.value = false
      } finally {
        applyingSubtitleId.value = ""
      }
    }

    const statusText = () => {
      switch (item.value?.status) {
        case MediaItemStatus.Pending:
          return t("media.status_pending")
        case MediaItemStatus.Unmatched:
          return t("media.status_unmatched")
        case MediaItemStatus.Ignored:
          return t("media.status_ignored")
        default:
          return ""
      }
    }

    return () => {
      if (loading.value) return <div class="ol-media-detail">{t("global.loading")}</div>
      const current = item.value
      if (!current) {
        return (
          <div class="ol-media-detail">
            <UiButton size="small" onClick={() => router.back()}>
              <UiIcon style={{ marginRight: "4px" }}><ArrowLeft /></UiIcon>
              {t("media.back_to_library")}
            </UiButton>
            <UiTag type="danger">{t("media.no_items")}</UiTag>
          </div>
        )
      }

      return (
        <div class="ol-media-detail">
          <div class="ol-media-detail-head">
            {current.backdrop_path || current.poster_path ? (
              <img
                class="ol-media-backdrop"
                src={mediaImageLink(current.id, current.backdrop_path ? "backdrop" : "poster")}
                alt=""
              />
            ) : null}
            <div class="ol-media-detail-top">
              <UiButton size="small" onClick={() => router.back()}>
                <UiIcon style={{ marginRight: "4px" }}><ArrowLeft /></UiIcon>
                {t("media.back_to_library")}
              </UiButton>
            </div>
            <div class="ol-media-detail-info">
              {current.poster_path ? (
                <img class="ol-media-detail-poster" src={mediaImageLink(current.id)} alt={current.title} />
              ) : null}
              <div class="ol-media-detail-meta">
                <h2 class="ol-media-detail-title">
                  {current.title}
                  {current.year ? <span class="ol-media-detail-year"> ({current.year})</span> : null}
                </h2>
                <div class="ol-media-detail-tags">
                  {current.rating ? <UiTag size="small" type="warning">★ {current.rating.toFixed(1)}</UiTag> : null}
                  {current.original_title ? <UiTag size="small" type="info">{current.original_title}</UiTag> : null}
                  {current.code ? <UiTag size="small">{current.code}</UiTag> : null}
                  {statusText() ? <UiTag size="small" type="danger">{statusText()}</UiTag> : null}
                  {genres.value.map((genre) => (
                    <UiTag key={genre} size="small" type="info">
                      {genre}
                    </UiTag>
                  ))}
                </div>
                <p class="ol-media-detail-overview">
                  {current.overview || t("media.no_overview")}
                </p>
                {/* 游客既不能收藏、记进度，也不能触发刮削 —— 整条动作区只对登录用户显示 */}
                {user.isLogin && (
                  <div class="ol-media-detail-actions">
                    <UiButton size="small" type={state.value?.favorite ? "warning" : "default"} onClick={toggleFavorite}>
                      <UiIcon style={{ marginRight: "4px" }}>
                        {state.value?.favorite ? <StarFilled /> : <Star />}
                      </UiIcon>
                      {state.value?.favorite ? t("media.unfavorite") : t("media.favorite")}
                    </UiButton>
                    <UiButton size="small" type={state.value?.watched ? "success" : "default"} onClick={toggleWatched}>
                      <UiIcon style={{ marginRight: "4px" }}><View /></UiIcon>
                      {state.value?.watched ? t("media.mark_unwatched") : t("media.mark_watched")}
                    </UiButton>
                    <UiButton size="small" type={state.value?.watch_later ? "primary" : "default"} onClick={toggleLater}>
                      {t("media.watch_later")}
                    </UiButton>
                    <UiButton size="small" onClick={openPlaylistDialog}>
                      <UiIcon style={{ marginRight: "4px" }}><Plus /></UiIcon>
                      {t("media.add_to_playlist")}
                    </UiButton>
                    {/* 字幕搜索要登录（会写回媒体目录） */}
                    <UiButton size="small" onClick={openSubtitleDialog}>
                      {t("media.subtitles")}
                    </UiButton>
                    <UiButton size="small" loading={scraping.value} onClick={scrape}>
                      <UiIcon style={{ marginRight: "4px" }}><Refresh /></UiIcon>
                      {t("media.scrape")}
                    </UiButton>
                  </div>
                )}
                {state.value && state.value.progress_seconds > 0 && (
                  <div class="ol-media-detail-progress">
                    {t("media.state_progress")}: {formatDuration(state.value.progress_seconds)}
                  </div>
                )}
              </div>
            </div>
          </div>

          {playing.value && playerSrc.value && (
            <MediaPlayer
              key={playing.value.id}
              src={playerSrc.value}
              startAt={startAt.value}
              poster={playerPoster.value}
              title={`${current.title} · ${playing.value.path.split("/").pop()}`}
              onProgress={onProgress}
              onDuration={onDuration}
              onSeek={onSeek}
              onEnded={onEnded}
              onClose={closePlayer}
            />
          )}

          <div class="ol-media-detail-files">
            <div class="ol-media-section-title">{t("media.files")}</div>
            {files.value.length === 0 ? (
              <div class="ol-dialog-hint">{t("media.no_files")}</div>
            ) : (
              files.value.map((file) => (
                <div
                  key={file.id}
                  class={
                    playing.value?.id === file.id
                      ? "ol-media-file is-active"
                      : "ol-media-file"
                  }
                >
                  <UiIcon class="ol-media-file-icon"><VideoCamera /></UiIcon>
                  <span class="ol-media-file-name" title={file.path}>
                    {file.path.split("/").pop()}
                  </span>
                  <span class="ol-media-file-meta">
                    {file.resolution || "-"} · {formatDuration(file.duration_seconds)} ·{" "}
                    {humanSize(file.size)}
                  </span>
                  <UiButton size="small" type="primary" plain={true} onClick={() => void play(file)}>
                    {t("media.play")}
                  </UiButton>
                </div>
              ))
            )}
          </div>

          <div class="ol-media-detail-foot">
            {t("media.last_scan")}: {formatTime(current.updatedAt)} ·{" "}
            {current.directory_path}
          </div>

          {/* 加入播放列表：选已有列表，或直接填名字让后端新建 */}
          <UiDialog
            open={playlistDialog.value}
            onOpenChange={(open: boolean) => (playlistDialog.value = open)}
          >
            <UiDialogPortal>
              <UiDialogBackdrop />
              <UiDialogPopup
                style={{ "--ui-dialog-width": "420px" }}
                onKeydown={(event: KeyboardEvent) => {
                  if (event.key === "Enter" && !event.isComposing) void confirmAddToPlaylist()
                }}
              >
                <UiDialogHeader>
                  <UiDialogTitle>{t("media.add_to_playlist")}</UiDialogTitle>
                </UiDialogHeader>
                <UiDialogBody>
                  <div class="ol-dialog-stack">
                    <UiSelect
                      modelValue={pickedPlaylistId.value}
                      style={{ width: "100%" }}
                      onUpdate:modelValue={(value: number) => (pickedPlaylistId.value = Number(value))}
                    >
                      <UiSelectOption label={t("media.new_playlist")} value={0} />
                      {playlists.value.map((playlist) => (
                        <UiSelectOption
                          key={playlist.id}
                          label={`${playlist.name} (${playlist.item_count})`}
                          value={playlist.id}
                        />
                      ))}
                    </UiSelect>
                    {pickedPlaylistId.value === 0 ? (
                      <UiInput
                        modelValue={newPlaylistName.value}
                        placeholder={t("media.playlist_name_placeholder")}
                        onUpdate:modelValue={(value: string) => (newPlaylistName.value = value)}
                      />
                    ) : (
                      <div class="ol-dialog-hint">{t("media.pick_playlist_hint")}</div>
                    )}
                  </div>
                </UiDialogBody>
                <UiDialogFooter>
                  <UiDialogClose asChild>
                    <UiButton>{t("media.cancel")}</UiButton>
                  </UiDialogClose>
                  <UiButton
                    variant="default"
                    loading={addingToPlaylist.value}
                    onClick={confirmAddToPlaylist}
                  >
                    {pickedPlaylistId.value === 0 ? t("media.create_and_add") : t("media.add_to_playlist")}
                  </UiButton>
                </UiDialogFooter>
              </UiDialogPopup>
            </UiDialogPortal>
          </UiDialog>

          {/* 字幕：按标题 + 年份搜，选中即写回媒体文件同目录 */}
          <UiDialog
            open={subtitleDialog.value}
            onOpenChange={(open: boolean) => (subtitleDialog.value = open)}
          >
            <UiDialogPortal>
              <UiDialogBackdrop />
              <UiDialogPopup style={{ "--ui-dialog-width": "620px" }}>
                <UiDialogHeader>
                  <UiDialogTitle>{t("media.subtitle_search")}</UiDialogTitle>
                </UiDialogHeader>
                <UiDialogBody>
                  <div class="ol-dialog-stack">
                    <div class="ol-dialog-hint">{t("media.subtitle_search_hint")}</div>
                    <div class="ol-media-tools">
                      <UiSelect
                        modelValue={subtitleLang.value}
                        size="xs"
                        style={{ width: "140px" }}
                        onUpdate:modelValue={(value: string) => {
                          subtitleLang.value = value
                          void searchSubtitles()
                        }}
                      >
                        {SUBTITLE_LANGS.map((lang) => (
                          <UiSelectOption key={lang.value} label={lang.label} value={lang.value} />
                        ))}
                      </UiSelect>
                      <UiButton size="sm" variant="outline" loading={subtitleLoading.value} onClick={() => void searchSubtitles()}>
                        {t("media.search")}
                      </UiButton>
                    </div>
                    {subtitleCandidates.value.length === 0 ? (
                      subtitleSearched.value && !subtitleLoading.value ? (
                        <UiEmpty description={t("media.subtitle_empty")} />
                      ) : null
                    ) : (
                      <div class="ol-subtitle-list">
                        {subtitleCandidates.value.map((candidate) => (
                          <div key={candidate.id} class="ol-subtitle-row">
                            <div class="ol-subtitle-name" title={candidate.name}>
                              {candidate.name}
                            </div>
                            <UiTag size="small" type="info">{candidate.format.toUpperCase()}</UiTag>
                            <UiTag size="small">{candidate.language}</UiTag>
                            <span class="ol-media-file-meta">
                              {t("media.subtitle_downloads", { count: candidate.downloads })}
                            </span>
                            <UiButton
                              size="sm"
                              variant="outline"
                              loading={applyingSubtitleId.value === candidate.id}
                              onClick={() => void applySubtitle(candidate)}
                            >
                              {t("media.subtitle_apply")}
                            </UiButton>
                          </div>
                        ))}
                      </div>
                    )}
                  </div>
                </UiDialogBody>
                <UiDialogFooter>
                  <UiDialogClose asChild>
                    <UiButton>{t("media.close")}</UiButton>
                  </UiDialogClose>
                </UiDialogFooter>
              </UiDialogPopup>
            </UiDialogPortal>
          </UiDialog>
        </div>
      )
    }
  },
})
