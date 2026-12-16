import { computed, defineComponent, onMounted, onUnmounted, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogClose, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiEmpty, UiIcon, UiInput, UiSelect, UiSelectOption, UiTag, toast } from "~/ui"
import {
  ArrowLeft,
  FolderOpened,
  Plus,
  Select,
  Star,
  StarFilled,
  VideoCamera,
  View,
} from "~/ui/icons"
import {
  MediaItemStatus,
  mediaAddToPlaylist,
  mediaApplySubtitle,
  mediaGetItem,
  mediaGetItemTags,
  mediaGetState,
  mediaImageLink,
  mediaItemStreamLink,
  mediaListItemFiles,
  mediaListItemFileStates,
  mediaListItemSubtitles,
  mediaListPlaylists,
  mediaListTaxonomyItems,
  mediaReportWatch,
  mediaSearchSubtitles,
  mediaSetItemTags,
  mediaDanmakuRawUrl,
  mediaListItemDanmaku,
  mediaSubtitleRawUrl,
  mediaUpdateState,
  type MediaFile,
  type MediaItem,
  type MediaPlaylistSummary,
  type MediaTag,
  type SubtitleCandidate,
  type UserMediaState,
  type UserMediaFileState,
} from "~/api/media"
import { fsGet } from "~/api/fs"
import { rawLink, thumbLink } from "~/utils/link"
import { formatDuration, formatTime, humanSize } from "~/utils/format"
import { sourceDirectoryLocation } from "~/utils/mediaLinks"
import { createWatchTracker } from "~/utils/watchSession"
import { parseExternalPlayers } from "~/utils/externalPlayers"
import { subtitleToVtt } from "~/utils/subtitles"
import { useUserStore } from "~/stores/user"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import MediaPlayer, { type PlayerSubtitleTrack } from "./MediaPlayer"
import { parseDanmaku } from "~/components/player/danmaku/parse"
import type { DanmakuItem } from "~/components/player/danmaku/types"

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
    /**
     * 文件级观看状态（按文件 id 索引）。只包含「播过」的文件 ——
     * 多集条目靠它记住每一集看到哪，而不是所有集共用一个条目进度。
     */
    const fileStates = ref<Record<number, UserMediaFileState>>({})
    const loading = ref(true)
    /** 同系列的其它条目（「下一集」浮层用；单品 / 无系列时为空）。 */
    const seriesItems = ref<MediaItem[]>([])

    /** 条目自定义标签（后端允许游客读，写要登录）。 */
    const itemTags = ref<MediaTag[]>([])
    const newTag = ref("")
    const tagSaving = ref(false)

    /** 沉浸路由 `/media/play/:id`：加载完成后自动起播第一个文件，只渲染播放器。 */
    const immersive = computed(() => route.meta.immersive === true)

    /** 正在播放的文件；null 表示播放器关着。 */
    const playing = ref<MediaFile | null>(null)
    const playerSrc = ref("")
    /** 播放文件在 `play()` 里现签的签名（拼缩略图占位图复用，不额外发 fs/get）。 */
    const playingSign = ref("")
    /** 续播位置（条目级进度，不区分文件 —— 见遗留说明）。 */
    const startAt = ref(0)
    /** 当前文件可用的字幕轨道（VTT Blob URL；换文件时整体重建）。 */
    const subtitleTracks = ref<PlayerSubtitleTrack[]>([])
    /** 已创建的 Blob URL：换文件/离开页面时必须逐个回收，否则一直占着内存。 */
    let subtitleBlobUrls: string[] = []
    /** 字幕加载令牌：快速切集时丢弃过期的结果。 */
    let subtitleToken = 0
    /** 当前文件的本地弹幕（目录里的 `.danmaku.xml`）；没找到就是空数组。 */
    const danmakuItems = ref<DanmakuItem[]>([])
    let danmakuToken = 0
    let lastSavedSeconds = 0
    let lastSavedAt = 0

    /** 宽屏侧栏的选集列表：条目下的全部文件。 */
    const episodes = computed(() =>
      files.value.map((file) => ({
        path: file.path,
        name: file.path.split("/").pop() ?? file.path,
        size: file.size,
        duration: file.duration_seconds ?? 0,
      })),
    )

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
        const [itemResp, filesResp, stateResp, tagsResp, fileStatesResp] = await Promise.all([
          mediaGetItem(itemId.value),
          mediaListItemFiles(itemId.value),
          user.isLogin ? mediaGetState(itemId.value) : Promise.resolve(null),
          mediaGetItemTags(itemId.value),
          user.isLogin ? mediaListItemFileStates(itemId.value) : Promise.resolve(null),
        ])
        item.value = itemResp.code === 200 ? itemResp.data : null
        files.value = filesResp.code === 200 ? (filesResp.data ?? []) : []
        state.value = stateResp && stateResp.code === 200 ? stateResp.data : null
        itemTags.value = tagsResp.code === 200 ? (tagsResp.data ?? []) : []
        const byFile: Record<number, UserMediaFileState> = {}
        for (const entry of fileStatesResp?.code === 200 ? (fileStatesResp.data ?? []) : []) {
          byFile[entry.file_id] = entry
        }
        fileStates.value = byFile
        lastSavedSeconds = state.value?.progress_seconds ?? 0

        // 「下一集」需要知道同系列还有哪些条目：只在有条目且挂了系列时多问一次。
        seriesItems.value = []
        if (item.value?.series_id) {
          const siblings = await mediaListTaxonomyItems("series", item.value.series_id, 1, 200)
          if (siblings.code === 200) seriesItems.value = siblings.data?.content ?? []
        }
      } finally {
        loading.value = false
      }
    }

    onMounted(async () => {
      await load()
      if (immersive.value && files.value[0]) await play(resumeTarget())
    })
    watch(itemId, async () => {
      await load()
      if (immersive.value && files.value[0]) await play(resumeTarget())
    })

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

    /** 外部播放器清单：设置项为空时用内置预设（按当前平台过滤）。 */
    const externalPlayers = computed(() =>
      parseExternalPlayers(settings.get("media_external_players")),
    )

    /**
     * 某个文件的续播位置（秒）。
     *
     * 三条规则，对应方案 §3.4 的「按文件续播」：
     * 1. 有文件级进度就用它 —— 这是多集条目唯一的正确来源；
     * 2. 一条文件级进度都没有时，把条目级进度给**第一个文件**（存量数据的进度只属于条目，
     *    不知道落在哪一集，抄给所有文件会让每集都从同一秒起播）；
     * 3. 其余情况从 0 开始（新的一集就该从片头看）。
     */
    function resumeAtFor(file: MediaFile): number {
      const own = fileStates.value[file.id]
      if (own && own.position_seconds > 0) return own.position_seconds
      const hasFileLevel = Object.keys(fileStates.value).length > 0
      if (!hasFileLevel && file.id === files.value[0]?.id) return state.value?.progress_seconds ?? 0
      return 0
    }

    /**
     * 「继续观看」要打开哪个文件：优先最近播放且**这一集没看完**的那一集，否则第一个。
     *
     * 为什么不是「最近播放的任意文件」：刚看完一集的人应该接下一集，
     * 而不是被送回上一集的片尾。
     */
    function resumeTarget(): MediaFile {
      const lastPlayed = (file: MediaFile) => {
        const stamp = fileStates.value[file.id]?.last_played_at
        return stamp ? Date.parse(stamp) : 0
      }
      const unfinished = files.value
        .filter((file) => {
          const own = fileStates.value[file.id]
          return own && !own.watched && own.position_seconds > 0
        })
        .sort((a, b) => lastPlayed(b) - lastPlayed(a))
      return unfinished[0] ?? files.value[0]!
    }

    /**
     * 起播某个文件。
     *
     * `resumeAt` 是「重试」时带上来的位置：点重试意味着地址可能要重新签一次，
     * 但它不该把用户送回片头，所以位置显式覆盖续播位置。
     */
    async function play(file: MediaFile, resumeAt?: number) {
      // 游客没有登录态，`fs/get` 会 401；改走媒体域自己的代理端点（公开库才可见）。
      if (!user.isLogin) {
        playing.value = file
        playerSrc.value = mediaItemStreamLink(itemId.value, file.path)
        playingSign.value = ""
        startAt.value = resumeAt ?? 0
        void loadSubtitles(file)
        void loadDanmaku(file)
        return
      }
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
      // 续播位置按文件取：多集条目每一集各记各的，单文件条目退回条目级进度；
      // 重试由调用方显式给位置。
      startAt.value = resumeAt ?? resumeAtFor(file)
      // 换文件就是新的一段会话：tracker 内部会先把上一段收尾。
      // 观看会话要登录（写库 + 计时长），游客纯看不记。
      if (user.isLogin) watchSession.start(itemId.value, file.id, startAt.value)
      void loadSubtitles(file)
      void loadDanmaku(file)
    }

    /** 回收字幕 Blob URL（换文件 / 关播放器 / 离开页面都要做）。 */
    function resetSubtitles() {
      subtitleToken++
      for (const url of subtitleBlobUrls) URL.revokeObjectURL(url)
      subtitleBlobUrls = []
      subtitleTracks.value = []
    }

    /**
     * 准备当前文件的字幕轨道。
     *
     * 服务端只给出条目目录里的字幕文件清单，文本由本组件按需取回并转成 VTT ——
     * `<track>` 只认 VTT，而媒体目录里多半是 SRT / ASS。转换失败或格式不支持的字幕直接跳过。
     */
    async function loadSubtitles(file: MediaFile) {
      resetSubtitles()
      const token = subtitleToken
      const resp = await mediaListItemSubtitles(itemId.value)
      if (token !== subtitleToken) return
      if (resp.code !== 200) return
      const related = (resp.data ?? []).filter(
        (sub) => !sub.video_path || sub.video_path === file.path,
      )

      const tracks: PlayerSubtitleTrack[] = []
      for (const sub of related) {
        if (token !== subtitleToken) break
        try {
          const raw = await fetch(mediaSubtitleRawUrl(itemId.value, sub.path))
          if (!raw.ok) continue
          const vtt = subtitleToVtt(await raw.text(), sub.format)
          if (!vtt) continue
          const url = URL.createObjectURL(new Blob([vtt], { type: "text/vtt" }))
          subtitleBlobUrls.push(url)
          tracks.push({ src: url, label: sub.name, lang: guessSubtitleLang(sub.name) })
        } catch {
          // 单个字幕读失败不影响其它轨道
        }
      }
      if (token !== subtitleToken) return
      subtitleTracks.value = tracks
    }

    /**
     * 准备当前文件的弹幕。
     *
     * 与字幕不同，弹幕不是 `<track>` 而是引擎自己的数据：服务端只给出目录里的候选
     * 文件（同名优先），文本读回来由前端解析，XML / JSON 都行。没有弹幕文件就让数组
     * 保持空 —— 播放器那边不渲染画布，用户仍可手动在线拉取。
     */
    async function loadDanmaku(file: MediaFile) {
      const token = ++danmakuToken
      danmakuItems.value = []
      const resp = await mediaListItemDanmaku(itemId.value)
      if (token !== danmakuToken || resp.code !== 200) return
      const related = (resp.data ?? []).filter(
        (item) => !item.video_path || item.video_path === file.path,
      )
      const first = related[0]
      if (!first) return
      try {
        const raw = await fetch(mediaDanmakuRawUrl(itemId.value, first.path))
        if (!raw.ok) return
        const items = parseDanmaku(await raw.text())
        if (token === danmakuToken) danmakuItems.value = items
      } catch {
        // 弹幕读失败不影响播放
      }
    }

    /** 从文件名猜语言标签（`movie.zh-CN.srt` → `zh-CN`）；猜不到给 `und`。 */
    function guessSubtitleLang(name: string): string {
      const lower = name.toLowerCase()
      if (/\.(zh|chs|chi|sc)([.\-]|$)/.test(lower)) return "zh"
      if (/\.(cht|tc)([.\-]|$)/.test(lower)) return "zh-Hant"
      if (/\.(en|eng)([.\-]|$)/.test(lower)) return "en"
      if (/\.(ja|jp|jpn)([.\-]|$)/.test(lower)) return "ja"
      if (/\.(ko|kor)([.\-]|$)/.test(lower)) return "ko"
      return "und"
    }

    function closePlayer() {
      watchSession.end(lastSavedSeconds)
      resetSubtitles()
      danmakuToken++
      danmakuItems.value = []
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
      // 字幕 Blob URL 与页面同寿命：离开时必须回收（游客也要做，不能跟着下面的登录判断提前返回）。
      resetSubtitles()
      danmakuToken++
      // 离开页面兜底：播放器组件自己的 onUnmounted 也会 emit，双保险但不重复写
      if (!user.isLogin) return
      watchSession.end(lastSavedSeconds)
      if (playing.value && lastSavedSeconds > 0) {
        void mediaUpdateState(itemId.value, { progress_seconds: Math.floor(lastSavedSeconds) })
      }
    })

    // ---- 「下一集」 ---------------------------------------------------------

    /**
     * 宽屏侧栏里点了某一集：按路径找回文件对象再起播。
     * 点当前这一集不做任何事 —— 重新起播会把进度清零，属于误操作。
     */
    function onEpisode(path: string) {
      const file = files.value.find((item) => item.path === path)
      if (!file || file.id === playing.value?.id) return
      void play(file)
    }

    /** 弹幕落盘后重读本地清单，否则要等下次打开这一集才看得到。 */
    function onDanmakuSaved() {
      if (playing.value) void loadDanmaku(playing.value)
    }

    /**
     * 播放器里的「重试」：重新签一次地址再从同一位置起播。
     *
     * 地址过期是最常见的不可恢复错误，而播放器自己无法重新签名 ——
     * 这里把位置带上重新走一遍 `play()`，签名与源地址都换成新的。
     */
    function onRetry(seconds: number) {
      if (!playing.value) return
      void play(playing.value, Math.max(0, Math.floor(seconds)))
    }

    /** 当前文件在同一清单里的相邻集（多文件条目 = 多集）。 */
    const currentFileIndex = computed(() =>
      files.value.findIndex((file) => file.id === playing.value?.id),
    )
    const nextFile = computed<MediaFile | null>(() => {
      const index = currentFileIndex.value
      return index >= 0 ? (files.value[index + 1] ?? null) : null
    })
    const prevFile = computed<MediaFile | null>(() => {
      const index = currentFileIndex.value
      return index > 0 ? (files.value[index - 1] ?? null) : null
    })

    /**
     * 同系列的下一条目：按「年份升序 → 标题升序」排，取当前条目的后一条。
     * 单文件条目没有「下一个文件」时，才用它接「下一集」（番号系列的主线场景）。
     */
    const nextSeriesItem = computed<MediaItem | null>(() => {
      const current = item.value
      if (!current?.series_id || seriesItems.value.length < 2) return null
      const ordered = [...seriesItems.value].sort(
        (a, b) => (a.year ?? 0) - (b.year ?? 0) || a.title.localeCompare(b.title),
      )
      const index = ordered.findIndex((row) => row.id === current.id)
      return index >= 0 ? (ordered[index + 1] ?? null) : null
    })

    const hasNext = computed(() => Boolean(nextFile.value || nextSeriesItem.value))
    const hasPrev = computed(() => Boolean(prevFile.value))
    const nextLabel = computed(() => {
      if (nextFile.value) return nextFile.value.path.split("/").pop() ?? ""
      return nextSeriesItem.value?.title ?? ""
    })

    /** 「下一集」浮层/按钮：能切文件就切文件，否则整页跳到系列里的下一条目。 */
    function onNext() {
      if (nextFile.value) {
        void play(nextFile.value)
        return
      }
      if (nextSeriesItem.value) {
        void router.push({ name: "media-play", params: { id: nextSeriesItem.value.id } })
      }
    }

    function onPrev() {
      if (prevFile.value) void play(prevFile.value)
    }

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
    const toggleFlagged = () => void patchState({ flagged: !state.value?.flagged })

    /** 整体替换条目标签（后端按名称归一、缺失自动创建）。 */
    async function saveTags(names: string[]): Promise<boolean> {
      tagSaving.value = true
      try {
        const resp = await mediaSetItemTags(itemId.value, names)
        if (resp.code !== 200) {
          toast.error(resp.message || t("global.failed"))
          return false
        }
        itemTags.value = resp.data ?? []
        return true
      } finally {
        tagSaving.value = false
      }
    }

    async function addTag() {
      const name = newTag.value.trim()
      if (!name) return
      if (await saveTags([...itemTags.value.map((tag) => tag.name), name])) newTag.value = ""
    }

    function removeTag(tag: MediaTag) {
      void saveTags(itemTags.value.filter((row) => row.id !== tag.id).map((row) => row.name))
    }

    // 刮削已收口到管理台（`/@manage/media-items`）：客户访问界面只负责看和播，
    // 元数据维护是管理动作。需要恢复时把这块 state / 函数与下面对应按钮一并加回，
    // `ScrapeDialog` 与 `/media/items/{id}/scrape` 接口都还在。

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

    /**
     * 沉浸播放的出口：优先返回上一页（从详情页点「全屏播放」进来的自然路径），
     * 直接打开 `/media/play/:id` 时退回条目详情，避免退出后落在空白页。
     */
    function exitImmersive() {
      if (window.history.length > 1) router.back()
      else void router.push({ name: "media-item", params: { id: itemId.value } })
    }

    function renderImmersive() {
      if (!playing.value || !playerSrc.value) {
        return (
          <div class="ol-media-immersive">
            <div class="ol-media-immersive-empty">
              {loading.value ? t("global.loading") : t("media.no_files")}
            </div>
          </div>
        )
      }
      const current = item.value
      return (
        <div class="ol-media-immersive">
          <MediaPlayer
            src={playerSrc.value}
            itemId={itemId.value}
            startAt={startAt.value}
            autoplay={true}
            poster={playerPoster.value}
            title={
              current
                ? `${current.title} · ${playing.value.path.split("/").pop()}`
                : playing.value.path
            }
            externalPlayers={externalPlayers.value}
            hasPrev={hasPrev.value}
            hasNext={hasNext.value}
            nextLabel={nextLabel.value}
            tracks={subtitleTracks.value}
            filePath={playing.value.path}
            danmaku={danmakuItems.value}
            episodes={episodes.value}
            onEpisode={onEpisode}
            onDanmakuSaved={onDanmakuSaved}
            onRetry={onRetry}
            onProgress={onProgress}
            onDuration={onDuration}
            onSeek={onSeek}
            onEnded={onEnded}
            onPrev={onPrev}
            onNext={onNext}
            immersive={true}
            onClose={exitImmersive}
          />
        </div>
      )
    }

    return () => {
      if (immersive.value) return renderImmersive()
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
                {/* 标签：所有人可读，登录后可增删（后端整体替换，缺失按名创建） */}
                <div class="ol-media-detail-tagbar">
                  <span class="ol-media-detail-taglabel">{t("media.tags")}:</span>
                  {itemTags.value.map((tag) =>
                    user.isLogin ? (
                      <UiTag
                        key={tag.id}
                        size="small"
                        closable={true}
                        onClose={() => removeTag(tag)}
                      >
                        {tag.name}
                      </UiTag>
                    ) : (
                      <UiTag key={tag.id} size="small" type="info">
                        {tag.name}
                      </UiTag>
                    ),
                  )}
                  {itemTags.value.length === 0 ? (
                    <span class="ol-dialog-hint">{t("media.no_tags")}</span>
                  ) : null}
                  {user.isLogin ? (
                    <span
                      class="ol-media-detail-tagadd"
                      onKeydown={(event: KeyboardEvent) => {
                        if (event.key === "Enter" && !event.isComposing) void addTag()
                      }}
                    >
                      <UiInput
                        modelValue={newTag.value}
                        size="sm"
                        placeholder={t("media.add_tag_placeholder")}
                        onUpdate:modelValue={(value: string) => (newTag.value = value)}
                      />
                      <UiButton size="small" loading={tagSaving.value} onClick={addTag}>
                        {t("media.add_tag")}
                      </UiButton>
                    </span>
                  ) : null}
                </div>
                {/* 游客既不能收藏、记进度，也不能触发刮削 —— 整条动作区只对登录用户显示 */}
                {user.isLogin && (
                  <div class="ol-media-detail-action-groups">
                    <div class="ol-media-detail-actions is-primary-actions">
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
                    </div>
                    <div class="ol-media-detail-actions is-secondary-actions">
                      <UiButton size="small" text={true} type={state.value?.flagged ? "warning" : "default"} onClick={toggleFlagged}>
                        <UiIcon style={{ marginRight: "4px" }}><Select /></UiIcon>
                        {state.value?.flagged ? t("media.unflag") : t("media.flag")}
                      </UiButton>
                      <UiButton size="small" text={true} onClick={openPlaylistDialog}>
                        <UiIcon style={{ marginRight: "4px" }}><Plus /></UiIcon>
                        {t("media.add_to_playlist")}
                      </UiButton>
                      {/* 字幕搜索要登录（会写回媒体目录） */}
                      <UiButton size="small" text={true} onClick={openSubtitleDialog}>
                        {t("media.subtitles")}
                      </UiButton>
                    </div>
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
              autoplay={true}
              itemId={itemId.value}
              startAt={startAt.value}
              poster={playerPoster.value}
              title={`${current.title} · ${playing.value.path.split("/").pop()}`}
              externalPlayers={externalPlayers.value}
              hasPrev={hasPrev.value}
              hasNext={hasNext.value}
              nextLabel={nextLabel.value}
              tracks={subtitleTracks.value}
              filePath={playing.value.path}
              danmaku={danmakuItems.value}
              episodes={episodes.value}
              onEpisode={onEpisode}
              onDanmakuSaved={onDanmakuSaved}
              onRetry={onRetry}
              onProgress={onProgress}
              onDuration={onDuration}
              onSeek={onSeek}
              onEnded={onEnded}
              onPrev={onPrev}
              onNext={onNext}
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
                  <UiButton
                    size="small"
                    onClick={() => void router.push({ name: "media-play", params: { id: itemId.value } })}
                  >
                    {t("media.immersive_play")}
                  </UiButton>
                </div>
              ))
            )}
          </div>

          <div class="ol-media-detail-foot">
            <span>{t("media.last_scan")}: {formatTime(current.updatedAt)}</span>
            <span class="ol-media-source-path" title={current.directory_path}>
              {current.directory_path}
            </span>
            {user.isLogin && current.directory_path ? (
              <UiButton
                size="small"
                text={true}
                onClick={() => void router.push(sourceDirectoryLocation(current.directory_path))}
              >
                <UiIcon style={{ marginRight: "4px" }}><FolderOpened /></UiIcon>
                {t("media.show_in_files")}
              </UiButton>
            ) : null}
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
