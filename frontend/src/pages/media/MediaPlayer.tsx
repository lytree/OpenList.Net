import { http, getToken } from "~/api/client"
import { apiBase } from "~/api/config"
import { preferences } from "~/utils/playerStorage"
import { computed, defineComponent, onMounted, onUnmounted, ref, Teleport, watch, type PropType } from "vue"
import { UiButton, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon } from "~/ui"
import { Close, InfoFilled, Link, RefreshRight } from "~/ui/icons"
import TheaterIcon from "~/components/player/TheaterIcon"
import {
  buildExternalPlayerUrl,
  type ExternalPlayer,
} from "~/utils/externalPlayers"
import { locale, t } from "~/i18n"
import { stageLabels } from "~/components/player/skin"
import VideoJsStage from "~/components/player/VideoJsStage"
import type { DanmakuItem } from "~/components/player/danmaku/types"
import type { PlayerEpisode, PlayerSubtitleTrack } from "~/components/player/types"
import { formatDuration, humanSize } from "~/utils/format"
import { episodeGaps, episodeNumbers as numbers } from "~/utils/mediaCatalog"
import { failureMessageKey } from "~/components/player/playbackInfo"

/** 三个视频入口共用布局和手动切换，播放完成仅记录当前文件。 */
export type { PlayerSubtitleTrack }

export default defineComponent({
  name: "MediaPlayer",
  props: {
    preview: Boolean,
    // Attached-root catalog playback is site-local and source read-only.
    restrictedSource: Boolean,
    publishedSpriteAvailable: Boolean,
    protectedTransportAvailable: Boolean,
    protectedTranscodeAvailable: Boolean,
    protectedHlsAvailable: Boolean,
    refreshSource: Function as PropType<(seconds: number) => Promise<boolean | void>>,
    toolbarTarget: Object as PropType<HTMLElement>,
    rotateTarget: Object as PropType<HTMLElement>,
    theaterOpen: Boolean,
    src: { type: String, required: true },
    /** 起播位置（秒），来自条目的 `progress_seconds`。 */
    startAt: { type: Number, default: 0 },
    /**
     * 进播放器是否自动播放。
     * 用户手动打开或切集时由父组件传 `true`：本文件起播，不会自动切到下一文件。
     */
    autoplay: { type: Boolean, default: false },
    poster: { type: String, default: "" },
    title: { type: String, default: "" },
    /** 条目 id：用于取时间轴预览精灵图（0 = 不请求）。 */
    fileId: { type: Number, default: 0 },
    itemId: { type: Number, default: 0 },
    /** 设置项 `media_external_players` 解析后的外部播放器清单（空数组则不渲染入口）。 */
    externalPlayers: {
      type: Array as PropType<ExternalPlayer[]>,
      default: () => [],
    },
    /** 是否有「上一集 / 下一集」（同一条目的相邻文件，或同系列条目）。 */
    hasPrev: { type: Boolean, default: false },
    hasNext: { type: Boolean, default: false },
    /** 下一集的展示名（文件名 / 条目标题）；空则浮层只显示「下一集」。 */
    nextLabel: { type: String, default: "" },
    /** 字幕轨道（空数组则不渲染字幕选择器）。 */
    tracks: {
      type: Array as PropType<PlayerSubtitleTrack[]>,
      default: () => [],
    },
    /** 正在播的文件 VFS 路径：弹幕落盘按它取名，也用来高亮选集。 */
    filePath: { type: String, default: "" },
    /** 条目可用的弹幕（本地文件），由父组件解析后传入。 */
    danmaku: {
      type: Array as PropType<DanmakuItem[]>,
      default: () => [],
    },
    /** 独立沉浸路由：标题操作栏与宽屏一样浮在画面上，并沿用自动收起逻辑。 */
    immersive: { type: Boolean, default: false },
    /** 右侧选集列表（同一部作品的其它文件）；空数组则不显示侧栏。 */
    episodes: {
      type: Array as PropType<PlayerEpisode[]>,
      default: () => [],
    },
    queueItems: {
      type: Array as PropType<{ id: number; name: string; watched?: boolean }[]>,
      default: () => [],
    },
    /** 当前播放文件可切换的其它版本（多版本条目）；为空则不提供「换版本」入口。 */
    versions: {
      type: Array as PropType<{ id: number; label: string }[]>,
      default: () => [],
    },
  },
  emits: {
    theaterChange: (_open: boolean) => true,
    /**
     * 节流后的进度回调（父组件决定写回频率）。
     *
     * 第二个参数是片长：比例类度量（最远/离开位置）要拿它当分母，而
     * `files.duration_seconds` 是扫描期探测的，远程挂载常常探不出来 —— 播放器自己知道的是最准的。
     */
    progress: (_seconds: number, _duration: number) => true,
    /** 元数据加载完，片长已知。父组件据此尽早把片长交给会话跟踪器。 */
    duration: (_seconds: number) => true,
    /** 用户拖了一次进度条。父组件只计数，不单独发请求。 */
    seek: () => true,
    paused: (_seconds: number) => true,
    completed: () => true,
    /** 用户点了「下一集」浮层或控制条按钮（父组件决定跳文件还是跳条目）。 */
    next: () => true,
    /** 控制条里的上一集。 */
    prev: () => true,
    close: () => true,
    sourceError: () => true,
    /** 宽屏侧栏里点了某一集（参数是文件路径）。 */
    episode: (_path: string) => true,
    queueItem: (_id: number) => true,
    /** 弹幕已落盘：父组件据此重新读一遍本地弹幕。 */
    danmakuSaved: (_path: string) => true,
    /**
     * 用户点了「重试」：父组件可以借机重新解析一次播放地址（签名过期的情况），
     * 参数是重试时的位置与片长。
     */
    retry: (_seconds: number, _duration: number) => true,
    /** 播放失败时切换同一文件的其它版本。 */
    versionChange: (_fileId: number) => true,
  },
  setup(props, { emit }) {
    /**
     * 播放问题提示（可恢复的错误不替换播放器）。
     *
     * 旧实现一出错就把整个播放器区域换成一行文字 —— 用户等于被赶出播放器，
     * 想「再试一次」只能重新点一遍条目。现在播放器外壳一直都在：
     * 可恢复的问题（某档清晰度失败、分片暂时 5xx）只显示一条会自己消失的提示，
     * 彻底失败才给一条带「重试」的横幅。
     */
    const problem = ref<{
      text: string
      fatal: boolean
      code?: string
      /** 自动重试与降级都失败后仍可手动换用的备选方式。 */
      alternatives?: string[]
    } | null>(null)
    let problemTimer: ReturnType<typeof setTimeout> | null = null

    function showProblem(text: string, fatal: boolean, extra: { code?: string; alternatives?: string[] } = {}) {
      if (problemTimer) clearTimeout(problemTimer)
      problemTimer = null
      problem.value = { text, fatal, ...extra }
      if (fatal) return
      problemTimer = setTimeout(() => {
        problemTimer = null
        problem.value = null
      }, 5000)
    }

    function clearProblem() {
      if (problemTimer) clearTimeout(problemTimer)
      problemTimer = null
      problem.value = null
    }

    /** 递增即触发播放器内部重新加载（同一地址也能生效）。 */
    const reloadKey = ref(0)
    /** 转发给播放器的操作命令（换用备用方案等）；`seq` 递增触发。 */
    const command = ref<{ id: string; seq: number } | null>(null)
    let commandSeq = 0

    function runAlternative(id: string) {
      if (props.restrictedSource && id !== "original") return
      command.value = { id, seq: ++commandSeq }
      clearProblem()
    }

    function alternativeLabel(id: string): string {
      switch (id) {
        case "original":
          return t("media.playback_action_original")
        case "remux":
          return t("media.playback_action_remux")
        case "audio":
          return t("media.playback_action_audio")
        case "auto":
          return t("media.playback_action_hls")
        default:
          return id
      }
    }

    const refreshing = ref(false)
    async function retryPlayback() {
      if (refreshing.value) return
      refreshing.value = true
      try {
        const source = props.src
        if (props.refreshSource) {
          if (!await props.refreshSource(currentSeconds.value)) return
        } else emit("retry", currentSeconds.value, duration.value)
        clearProblem()
        if (source === props.src) reloadKey.value += 1
      } finally { refreshing.value = false }
    }

    const currentSeconds = ref(0)
    const duration = ref(0)
    /** 画面旋转角度（0/90/180/270），竖屏视频或摆正的拍摄素材用。 */
    const rotation = ref(0)

    function rotate() {
      rotation.value = (rotation.value + 90) % 360
    }

    // ---- 剧院模式 --------------------------------------------------------
    /**
     * 铺满视口、画面顶到可用高度（右侧不再有别的内容），退出用同一颗按钮或 Esc。
     * 与首页视频预览的剧院模式是同一套语义：不改页面路由，纯前端视图切换。
     */
    const theater = ref(props.theaterOpen)
    const webFullscreen = ref(false)
    const wideLabel = computed(() => {
      const labels = stageLabels(locale.value)
      return theater.value ? labels.exitTheater : labels.theater
    })
    watch(() => props.theaterOpen, open => theater.value = open)
    /** 只有一集时不渲染右侧空列表，把宽度还给画面。 */
    const hasQueue = computed(() => props.queueItems.length > 1)
    const showFiles = ref(false)
    const showingQueue = computed(() => hasQueue.value && !showFiles.value)
    const hasEpisodeList = computed(() => hasQueue.value || props.episodes.length > 1)
    const folded = ref(window.innerWidth <= 1100 || preferences.getItem("media.panel.folded") === "true")
    const panelToggle = ref<HTMLButtonElement>()
    const panelClose = ref<HTMLButtonElement>()
    function foldPanel(value: boolean) {
      folded.value = value
      if (window.innerWidth > 1100) preferences.setItem("media.panel.folded", String(value))
    }
    watch(folded, closed => {
      if (window.innerWidth > 1100) return
      const target = closed ? panelToggle.value : panelClose.value
      target?.focus({ preventScroll: true })
    }, { flush: "post" })
    const panelWidth = ref(Math.max(232, Math.min(380, Number(preferences.getItem("media.panel.width")) || 232)))
    const search = ref("")
    const reverse = ref(false)
    const season = ref("")
    const details = ref(false)
    const seasons = computed(() => showingQueue.value ? [] :
      [...new Set(props.episodes.map(e => numbers(e.name)?.season || "").filter(Boolean))].sort((a, b) => Number(a) - Number(b)))
    const gaps = computed(() => {
      if (seasons.value.length !== 1 && !season.value) return []
      return episodeGaps(props.episodes.map(e => e.name), season.value || seasons.value[0]!)
    })
    watch(() => props.itemId, () => {
      showFiles.value = false
      season.value = search.value = ""
    })
    watch(showingQueue, () => { season.value = search.value = "" })
    watch(() => props.episodes.length, count => { if (count < 2) showFiles.value = false })
    const rows = computed(() => showingQueue.value
      ? props.queueItems.map(item => ({
          key: item.id, name: item.name, watched: item.watched, active: item.id === props.itemId,
          position: 0, duration: 0, size: 0, select: () => emit("queueItem", item.id),
        }))
      : props.episodes.map(file => ({
          ...file, key: file.path, active: file.path === props.filePath, select: () => emit("episode", file.path),
        })))
    const visibleEpisodes = computed(() => {
      const list = rows.value.map((episode, index) => ({ episode, index }))
        .filter(({ episode }) => !season.value || numbers(episode.name)?.season === season.value)
        .filter(({ episode }) => episode.name.toLowerCase().includes(search.value.trim().toLowerCase()))
      return reverse.value ? list.reverse() : list
    })
    const finished = ref(false)
    function ended() {
      if (finished.value) return
      finished.value = true
      emit("completed")
    }
    watch([() => props.src, () => props.filePath], () => { finished.value = false })
    const episodeNumber = computed(() =>
      rows.value.findIndex(episode => episode.active) + 1,
    )
    const episodeList = ref<HTMLUListElement>()
    function revealEpisode() {
      const list = episodeList.value
      const current = list?.querySelector<HTMLElement>(".is-active")
      if (!list?.clientHeight || !current) return
      // 只滚动列表，避免手动切换时把详情页一起卷走。
      const offset = current.getBoundingClientRect().top - list.getBoundingClientRect().top
      if (offset < 0 || offset + current.offsetHeight > list.clientHeight) {
        list.scrollTop += offset - (list.clientHeight - current.offsetHeight) / 2
      }
    }
    watch([episodeNumber, reverse, season, search, showingQueue], revealEpisode, { flush: "post" })
    watch(episodeList, (list, _, onCleanup) => {
      if (!list || typeof ResizeObserver === "undefined") return
      const observer = new ResizeObserver(revealEpisode)
      observer.observe(list)
      onCleanup(() => observer.disconnect())
    }, { flush: "post" })

    function toggleTheater() {
      theater.value = !theater.value
    }

    watch(
      theater,
      (open) => {
        // 铺满视口后锁住页面滚动，否则滚轮会滚到被盖住的详情页
        document.body.classList.toggle("ol-theater-lock", open)
        if (open !== props.theaterOpen) emit("theaterChange", open)
        if (open) pokeBar()
      },
      { flush: "sync" },
    )

    function onKeydown(event: KeyboardEvent) {
      if (event.defaultPrevented || event.key !== "Escape" || document.fullscreenElement) return
      if (webFullscreen.value) {
        event.preventDefault()
        webFullscreen.value = false
        return
      }
      if (!theater.value) return
      event.preventDefault()
      theater.value = false
    }

    // ---- 片头标题卡 / 工具条收起 / 下一集浮层 --------------------------
    /** 片头标题卡：起播后显示 5 秒（CSS 动画负责淡出，计时到点卸载）。 */
    const showTitleCard = ref(false)
    let titleTimer: ReturnType<typeof setTimeout> | null = null

    function flashTitleCard() {
      if (titleTimer) clearTimeout(titleTimer)
      showTitleCard.value = true
      titleTimer = setTimeout(() => {
        titleTimer = null
        showTitleCard.value = false
      }, 5000)
    }

    /**
     * 顶部工具条 3 秒无操作自动收起（控制条由 Video.js 自己管理，不收）。
     * 收起只影响标题、外部播放器、旋转、关闭这一排；鼠标一动立刻回来。
     */
    const barVisible = ref(true)
    let barTimer: ReturnType<typeof setTimeout> | null = null

    function hideBarLater() {
      // 剧院模式里工具条是唯一的出口（关闭 / 退出剧院 / 旋转），不自动收起
      if (theater.value) return
      if (barTimer) clearTimeout(barTimer)
      barTimer = setTimeout(() => {
        barTimer = null
        barVisible.value = false
      }, 3000)
    }

    function pokeBar() {
      barVisible.value = true
      hideBarLater()
    }

    function leaveBar() {
      if (barTimer) clearTimeout(barTimer)
      barTimer = null
      barVisible.value = false
    }

    /** 结束前 10 秒的「下一集」浮层（还得真的有下一集可去）。 */
    const showNextOverlay = computed(
      () =>
        props.hasNext &&
        duration.value > 0 &&
        currentSeconds.value > 0 &&
        duration.value - currentSeconds.value <= 10,
    )

    function onLoaded(length: number) {
      duration.value = length
      emit("duration", length)
      // 元数据到位才算真正开播：片头标题卡从这一刻开始计时。
      if (!props.preview) flashTitleCard()
    }

    function onProgress(seconds: number, length: number) {
      currentSeconds.value = seconds
      if (length > 0) duration.value = length
      emit("progress", seconds, length)
    }

    /**
     * 交给本机播放器：`src` 可能是相对路径（`/p/...`），先补成绝对地址再套模板。
     * 自定义协议被浏览器拦截时 `window.open` 返回 null —— 这里不弹窗，保持静默失败，
     * 与首页外置预览的策略一致（无法可靠区分「没装」和「被拦」）。
     */
    const stageHost = ref<HTMLElement>()
    let requesting = false
    const isCapability = (value: unknown): value is string => typeof value === "string" && /^[a-f0-9]{64}$/.test(value)
    const protectedSession = computed(() =>
      props.restrictedSource && props.itemId > 0 && props.fileId > 0 &&
      !!getToken() && ["localhost", "127.0.0.1", "[::1]"].includes(location.hostname) &&
      apiBase === location.origin)
    // Only the small-source transport evidence authorizes direct/mpv actions.
    // Independent large-source HLS evidence can authorize compatibility alone.
    const protectedActions = computed(() => protectedSession.value && props.protectedTransportAvailable)
    const transcodeLoading = ref(false)
    const compatibilitySource = ref("")
    let compat: {token: string; actor: string} | null = null
    let compatTimer: ReturnType<typeof setTimeout> | null = null
    let compatEpoch = 0
    let compatAlive = true
    const canTranscode = computed(() => protectedSession.value && ((props.protectedTransportAvailable && props.protectedTranscodeAvailable) || props.protectedHlsAvailable))
    const preferHls = computed(() => !(props.protectedTransportAvailable && props.protectedTranscodeAvailable) && props.protectedHlsAvailable)
    const compatibilityLabel = computed(() => locale.value.startsWith("zh")
      ? (transcodeLoading.value ? "正在转码…" : compatibilitySource.value ? "返回原画" : preferHls.value ? "分片兼容转码" : "兼容转码")
      : (transcodeLoading.value ? "Transcoding…" : compatibilitySource.value ? "Return to original" : preferHls.value ? "Segmented compatibility" : "Compatibility transcode"))
    function releaseCompatibility() {
      ++compatEpoch
      compatibilitySource.value = ""
      if (compatTimer !== null) clearTimeout(compatTimer)
      compatTimer = null
      const old = compat
      compat = null
      if (old && getToken() === old.actor)
        void http.post("/media/playback/protected/revoke", {token: old.token})
    }
    function compatibilityFailed() {
      if (!compatibilitySource.value) return
      releaseCompatibility()
      showProblem(locale.value.startsWith("zh") ? "兼容转码不可用，已返回原画。" : "Compatibility playback is unavailable; returned to the original.", false)
    }
    async function toggleCompatibility() {
      if (compatibilitySource.value) { releaseCompatibility(); return }
      if (!canTranscode.value || transcodeLoading.value) return
      const {itemId,fileId,src} = props
      const actor = getToken()
      const epoch = ++compatEpoch
      const hls = preferHls.value
      const unchanged = () => compatAlive && epoch === compatEpoch && canTranscode.value &&
        props.itemId === itemId && props.fileId === fileId && props.src === src && getToken() === actor
      let grant = ""
      transcodeLoading.value = true
      try {
        const result = await http.post<{url:string;expiresAt:string}>(hls ? "/media/playback/protected/hls" : "/media/playback/protected/transcode",{itemId,fileId})
        const relative = result.data?.url ?? ""
        const match = (hls ? /^\/api\/media\/playback\/protected\/hls\/index\.m3u8\?grant=([a-f0-9]{64})$/ :
          /^\/api\/media\/playback\/protected\/transcode-stream\?grant=([a-f0-9]{64})$/).exec(relative)
        const expires = Date.parse(result.data?.expiresAt ?? "")
        if (match && isCapability(match[1])) grant = match[1]
        if (result.code !== 200 || !grant || !Number.isFinite(expires) || expires <= Date.now() || expires > Date.now()+5*60*1000)
          throw new Error("invalid transcode")
        if (!unchanged()) {
          if (getToken() === actor) void http.post("/media/playback/protected/revoke", {token: grant})
          return
        }
        compat = {token: grant, actor}
        compatibilitySource.value = relative
        compatTimer = setTimeout(() => compatibilityFailed(), Math.max(0, expires-Date.now()))
        clearProblem()
      } catch {
        if (grant && getToken() === actor) void http.post("/media/playback/protected/revoke", {token: grant})
        if (unchanged()) showProblem(locale.value.startsWith("zh") ? "无法生成受控兼容转码，保留原画。" : "Unable to generate compatibility playback; the original remains available.", false)
      } finally { transcodeLoading.value = false }
    }
    watch([() => props.src, () => props.filePath, () => props.itemId, () => props.fileId,
      () => props.restrictedSource, () => props.protectedTransportAvailable, () => props.protectedTranscodeAvailable, () => props.protectedHlsAvailable, getToken], releaseCompatibility, {flush:"sync"})

    async function requestProtected(kind: "direct" | "mpv") {
      if (!protectedActions.value || requesting) return
      const {itemId,fileId,src} = props
      const actor = getToken()
      const unchanged = () => !!stageHost.value && protectedActions.value &&
        props.itemId === itemId && props.fileId === fileId && props.src === src && getToken() === actor
      let grant = ""
      const revoke = async () => {
        if (grant && getToken() === actor) await http.post("/media/playback/protected/revoke", {token: grant})
      }
      const zh = locale.value.startsWith("zh")
      requesting = true
      try {
        if (kind === "mpv") {
          const result = await http.post<string>("/media/playback/protected/mpv/request", {itemId,fileId})
          if (result.code !== 200 || !isCapability(result.data)) throw new Error()
          grant = result.data
          if (!unchanged()) { await revoke(); return }
          stageHost.value?.querySelector("video")?.pause()
          const accepted = window.prompt(zh ? "请在 60 秒内将一次性授权码粘贴到同账号的 Windows 管理端 mpv 入口。" : "Paste this one-time code into the Windows console signed in as the same account within 60 seconds.", grant)
          if (accepted === null || !unchanged()) await revoke()
        } else {
          const result = await http.post<{url:string;expiresAt:string}>("/media/playback/protected/direct",{itemId,fileId})
          const relative = result.data?.url ?? ""
          const match = /^\/api\/media\/playback\/protected\/direct-stream\?grant=([a-f0-9]{64})$/.exec(relative)
          if (result.code !== 200 || !match || !isCapability(match[1]) ||
              !Number.isFinite(Date.parse(result.data!.expiresAt)) || Date.parse(result.data!.expiresAt) <= Date.now()) throw new Error()
          grant = match[1]
          if (!unchanged()) { await revoke(); return }
          const absolute = new URL(relative, location.origin).href
          const accepted = window.prompt(zh ? "仅本机有效，最长 5 分钟；此链接是临时访问凭据，请勿分享。" : "Local access only, at most 5 minutes. This URL is a temporary credential; do not share it.", absolute)
          if (accepted === null || !unchanged()) { await revoke(); return }
          // The prompt provides a copy fallback without exposing the ordinary login token.
          try { await navigator.clipboard?.writeText(absolute) } catch { /* The user can copy from the prompt. */ }
        }
      } catch {
        await revoke()
        if (unchanged()) window.alert(zh ? "无法获得此文件的受保护播放授权，请使用站内播放。" : "Unable to authorize this file; use in-page playback.")
      } finally { requesting = false }
    }
    async function managedMpv() {
      if (requesting) return
      if (!getToken() || !["localhost","127.0.0.1","[::1]"].includes(location.hostname)) {
        window.alert("请在 Windows 本机通过回环地址登录后使用 mpv。仍可网页播放。")
        return
      }
      const {itemId,fileId} = props
      requesting = true
      try {
        const result = await http.post<string>("/media/playback/mpv/request",{itemId,fileId})
        if (!stageHost.value || props.itemId !== itemId || props.fileId !== fileId) return
        if (result.code !== 200 || !result.data) throw new Error()
        stageHost.value.querySelector("video")?.pause()
        window.prompt("请在 60 秒内将一次性码粘贴到已登录的 Windows 桌面端设置页，点击 mpv。需已安装 mpv。取消后可继续网页播放。",result.data)
      } catch { window.alert("无法交接，请继续网页播放。") }
      finally { requesting = false }
    }

    function openExternal(playerId: string) {
      if (props.restrictedSource) {
        if (playerId === "@protected-direct") void requestProtected("direct")
        else if (playerId === "@protected-mpv") void requestProtected("mpv")
        return
      }
      if (playerId === "@managed-mpv") return void managedMpv()
      const player = props.externalPlayers.find((p) => p.id === playerId)
      if (!player) return
      const absolute = new URL(props.src, location.origin).toString()
      window.open(buildExternalPlayerUrl(player, absolute), "_blank", "noopener")
    }

    watch(
      [() => props.src, () => props.filePath],
      ([,path], [,old]) => {
        if (path && old === path) { clearProblem(); return }
        // 换源（切集）重置：新文件从 0 开始（续播位置由父组件传新的 startAt）
        clearProblem()
        currentSeconds.value = 0
        duration.value = 0
        // 换集时旋转回到正向；字幕轨道由父组件重新准备，Video.js 会重新挂上。
        rotation.value = 0
        // 换集：上一集的标题卡立刻撤掉（新的元数据到位后会再闪一次），工具条回到可见。
        if (titleTimer) {
          clearTimeout(titleTimer)
          titleTimer = null
        }
        showTitleCard.value = false
        pokeBar()
      },
    )

    onMounted(() => {
      if (theater.value) document.body.classList.add("ol-theater-lock")
      pokeBar()
      window.addEventListener("keydown", onKeydown)
    })

    onUnmounted(() => {
      compatAlive = false
      releaseCompatibility()
      window.removeEventListener("keydown", onKeydown)
      document.body.classList.remove("ol-theater-lock")
      if (titleTimer) clearTimeout(titleTimer)
      if (barTimer) clearTimeout(barTimer)
      if (problemTimer) clearTimeout(problemTimer)
      // 最后位置由 VideoJsStage 在 dispose 前上报，这里不再重复读 DOM。
    })

    return () => (
      <div
        class={[
          "ol-mediaplayer",
          props.preview && "is-file-preview",
          (theater.value || webFullscreen.value) && "is-theater",
          webFullscreen.value && "is-web-fullscreen",
          props.immersive && "is-immersive",
          !folded.value && hasEpisodeList.value && "has-episodes",
        ]}
        style={{ "--episode-width": panelWidth.value + "px" }}
        onMousemove={pokeBar}
        onTouchstart={pokeBar}
        onMouseleave={leaveBar}
      >
        <div class={["ol-mediaplayer-body", !folded.value && hasEpisodeList.value && "has-aside"]}>
          <div ref={stageHost} class="ol-mediaplayer-stage">
            <VideoJsStage
              src={props.src}
              restrictedSource={props.restrictedSource}
              compatibilitySource={compatibilitySource.value}
              onCompatibilityError={compatibilityFailed}
              publishedSpriteAvailable={props.publishedSpriteAvailable}
              refreshSource={props.refreshSource}
              startAt={props.startAt}
              autoplay={props.autoplay}
              poster={props.poster}
              itemId={props.itemId}
              fileId={props.fileId}
              filePath={props.filePath}
              rotation={rotation.value}
              tracks={props.tracks}
              danmaku={props.danmaku}
              theater={theater.value && !webFullscreen.value}
              webFullscreen={webFullscreen.value}
              onWebFullscreenChange={(open: boolean) => (webFullscreen.value = open)}
              shortcutsGlobal={props.preview}
              hasPrev={props.hasPrev}
              hasNext={props.hasNext}
              reloadKey={reloadKey.value}
              command={command.value}
              onTheaterChange={(open: boolean) => {
                webFullscreen.value = false
                theater.value = open
              }}
              onPrev={() => emit("prev")}
              onNext={() => emit("next")}
              onDanmakuSaved={(path: string) => emit("danmakuSaved", path)}
              onLoaded={onLoaded}
              onProgress={onProgress}
              onSeek={() => emit("seek")}
              onEnded={ended}
              onPaused={(seconds: number) => emit("paused", seconds)}
              onProgressResume={() => { finished.value = false }}
              onError={(code: string, alternatives?: string[]) => {
                if (props.restrictedSource) emit("sourceError")
                showProblem(t("media.play_failed_reason", { reason: t(failureMessageKey(code)) }), true, { code, alternatives: props.restrictedSource ? alternatives?.filter(id => id === "original") : alternatives })
              }}
              onQualityFallback={() => showProblem(t("media.quality_fallback"), false)}
            />
            {/* 片头 5 秒标题卡：覆盖在画面上方，CSS 动画自己淡出。 */}
            {showTitleCard.value ? (
              <div class="ol-mediaplayer-titlecard">
                <span class="ol-mediaplayer-titlecard-text">{props.title}</span>
              </div>
            ) : null}
            {/* 结束前 10 秒的「下一集」：点了立即切（不等播完）。 */}
            {showNextOverlay.value && !finished.value ? (
              <button type="button" class="ol-mediaplayer-next" onClick={() => emit("next")}>
                <span class="ol-mediaplayer-next-kicker">{t("media.next_episode")}</span>
                {props.nextLabel ? (
                  <span class="ol-mediaplayer-next-name">{props.nextLabel}</span>
                ) : null}
              </button>
            ) : null}
          </div>

          {/* B 站式选集侧栏：常驻右侧；窄屏由 CSS 折到播放器下方，剧院/沉浸模式固定满高。 */}
          {hasEpisodeList.value && !folded.value ? (
            <aside class="ol-player-episodes" aria-label={t("global.playlist")}
              onKeydown={event => {
                if (event.key !== "Escape" || window.innerWidth > 1100) return
                event.stopPropagation()
                event.preventDefault()
                foldPanel(true)
              }}>
              <div class="ol-player-episodes-head">
                {hasQueue.value && props.episodes.length > 1 ? (
                  <div class="ol-player-list-tabs">
                    <button type="button" aria-pressed={showingQueue.value} onClick={() => (showFiles.value = false)}>{t("global.playlist")}</button>
                    <button type="button" aria-pressed={!showingQueue.value} onClick={() => (showFiles.value = true)}>{t("media.files")}</button>
                  </div>
                ) : <span>{t("global.playlist")}</span>}
                <span class="ol-player-episodes-count">
                  {episodeNumber.value ? `${episodeNumber.value} / ` : ""}{rows.value.length}
                </span>
                <button ref={panelClose} type="button" class="ol-list-close" aria-label={t("global.close")} onClick={() => foldPanel(true)}><UiIcon><Close /></UiIcon></button>
              </div>
              <div class="ol-episode-tools">
                {seasons.value.length > 0 && <select aria-label={t("media.season_name")} value={season.value} onChange={e => season.value = (e.target as HTMLSelectElement).value}>
                  <option value="">{t("media.season_all")}</option>
                  {seasons.value.map(n => <option value={n}>{t("media.season_name")} {n}</option>)}
                </select>}
                {gaps.value.length > 0 && <small>{t("media.missing_episodes")} · {gaps.value.join(", ")}</small>}
                <input type="search" aria-label={t("media.search")} placeholder={t(showingQueue.value ? "media.search_placeholder" : "media.episode_search")} value={search.value}
                  onInput={e => (search.value = (e.target as HTMLInputElement).value)} />
                <button type="button" aria-label={t(reverse.value ? "media.sort_asc" : "media.sort_desc")}
                  onClick={() => (reverse.value = !reverse.value)}>{reverse.value ? "↓" : "↑"}</button>
                <input type="range" min="232" max="380" aria-label={t("media.panel_width")} value={panelWidth.value}
                  onInput={e => {
                    panelWidth.value = Number((e.target as HTMLInputElement).value)
                    preferences.setItem("media.panel.width", String(panelWidth.value))
                  }} />
              </div>
              <ul ref={episodeList} class="ol-player-episode-list">
                {!visibleEpisodes.value.length && <li class="ol-list-empty">{t("media.search_no_results", { q: search.value })}</li>}
                {visibleEpisodes.value.map(({ episode, index }) => (
                  <li key={episode.key}>
                    <button
                      type="button"
                      class={[
                        "ol-player-episode",
                        episode.active && "is-active",
                      ]
                        .filter(Boolean)
                        .join(" ")}
                      title={episode.name}
                      aria-current={episode.active ? "true" : undefined}
                      onClick={() => { if (window.innerWidth <= 1100) foldPanel(true); episode.select() }}
                    >
                      <span class="ol-player-episode-index">
                        {String(index + 1).padStart(2, "0")}
                      </span>
                      <span class="ol-player-episode-name">{episode.watched ? "✓ " : ""}{episode.name}</span>
                      {episode.duration || episode.size || episode.position ? (
                        <span class="ol-player-episode-duration">
                          {!episode.watched && episode.position ? formatDuration(episode.position, "") + (episode.duration ? " / " : "") : ""}
                          {episode.duration ? formatDuration(episode.duration, "") : !episode.position && episode.size ? humanSize(episode.size) : ""}
                        </span>
                      ) : null}
                    </button>
                  </li>
                ))}
              </ul>
            </aside>
          ) : null}
        </div>

        {/* 播放问题提示：可恢复的只提示几秒，彻底失败才给「重试」—— 播放器外壳始终保留。 */}
        {problem.value ? (
          <div class={["ol-mediaplayer-problem", problem.value.fatal && "is-fatal"]}>
            <span class="ol-mediaplayer-problem-text">{problem.value.text}</span>
            {problem.value.fatal ? (
              <div class="ol-mediaplayer-problem-actions">
                <UiButton size="small" disabled={refreshing.value} onClick={retryPlayback}>
                  {t("media.retry")}
                </UiButton>
                {(problem.value.alternatives ?? []).map((id) => (
                  <UiButton size="small" key={id} onClick={() => runAlternative(id)}>
                    {alternativeLabel(id)}
                  </UiButton>
                ))}
                {props.versions.length > 1 ? (
                  <select
                    class="ol-mediaplayer-problem-version"
                    aria-label={t("media.switch_version")}
                    value=""
                    onChange={(event: Event) => {
                      const value = Number((event.target as HTMLSelectElement).value)
                      if (value > 0) emit("versionChange", value)
                    }}
                  >
                    <option value="" disabled>{t("media.switch_version")}</option>
                    {props.versions.map((version) => (
                      <option key={version.id} value={version.id}>{version.label}</option>
                    ))}
                  </select>
                ) : null}
              </div>
            ) : null}
          </div>
        ) : null}

        {/* 普通模式：标题与播放操作位于画面下方；宽屏/沉浸模式由 CSS 浮在顶部。 */}
        <Teleport to={props.toolbarTarget ?? "body"} disabled={!props.toolbarTarget}>
          <div
            class={[
              props.toolbarTarget ? "ol-preview-video-actions" : "ol-mediaplayer-bar",
              !barVisible.value && !props.preview && (theater.value || props.immersive) && "is-hidden",
            ]}
          >
            {(!props.toolbarTarget || props.startAt > 5) && <div class="ol-mediaplayer-info">
              {!props.toolbarTarget && <span class="ol-mediaplayer-title" title={props.title}>{props.title}</span>}
              {props.startAt > 5 && <span class="ol-mediaplayer-resume">{t("media.resume_hint")} · {formatDuration(props.startAt)}</span>}
            </div>}
            <button type="button" class="ol-player-action ol-player-info-toggle" aria-pressed={details.value}
              title={t("media.file_panel")} aria-label={t("media.file_panel")} onClick={() => details.value = !details.value}><UiIcon><InfoFilled /></UiIcon></button>
            {details.value && <div class="ol-file-details">{props.filePath} · {formatDuration(duration.value, "")}</div>}
            {hasEpisodeList.value && <button ref={panelToggle} class="ol-player-action" type="button" aria-expanded={!folded.value}
              onClick={() => foldPanel(!folded.value)}>{t("global.playlist")}</button>}
            {canTranscode.value && <button type="button" class="ol-player-action ol-player-compatibility"
              aria-label={compatibilityLabel.value} title={compatibilityLabel.value}
              aria-pressed={!!compatibilitySource.value} aria-busy={transcodeLoading.value}
              disabled={transcodeLoading.value} onClick={() => void toggleCompatibility()}>
              {compatibilityLabel.value}
            </button>}
            {(protectedActions.value || (!props.restrictedSource && (props.externalPlayers.length > 0 || (props.fileId > 0 && props.itemId > 0)))) ? (
              <UiDropdown
                trigger="click"
                onCommand={(id: string) => openExternal(id)}
                v-slots={{
                  default: () => (
                    <UiButton size="small" text={true} class="ol-player-external" aria-label={t("media.external_player")}>
                      <UiIcon><Link /></UiIcon>
                      <span class="ol-player-external-label">{t("media.external_player")}</span>
                    </UiButton>
                  ),
                  dropdown: () => (
                    <UiDropdownMenu>
                      {protectedActions.value ? <>
                        <UiDropdownItem command="@protected-direct">{locale.value.startsWith("zh") ? "复制临时直链" : "Copy temporary URL"}</UiDropdownItem>
                        <UiDropdownItem command="@protected-mpv">{locale.value.startsWith("zh") ? "本机 mpv · 一次性授权" : "Local mpv · one-time authorization"}</UiDropdownItem>
                      </> : <>
                        {props.fileId > 0 && props.itemId > 0 && <UiDropdownItem command="@managed-mpv">本机 mpv · 可同步进度</UiDropdownItem>}
                        {props.externalPlayers.map((player) => (
                          <UiDropdownItem key={player.id} command={player.id}>
                            {player.name}
                          </UiDropdownItem>
                        ))}
                      </>}
                    </UiDropdownMenu>
                  ),
                }}
              />
            ) : null}
            <Teleport to={props.rotateTarget ?? "body"} disabled={!props.rotateTarget}>
            <span title={t("media.rotate")}>
              <UiButton size="small" text={!props.rotateTarget} aria-label={t("media.rotate")} onClick={rotate}>
                <UiIcon style={{ transform: `rotate(${rotation.value}deg)` }}>
                  <RefreshRight />
                </UiIcon>
              </UiButton>
            </span>
            </Teleport>
            <span class="ol-theater-toggle" title={wideLabel.value}>
              <UiButton
                size="small"
                text={true}
                type={theater.value ? "primary" : "default"}
                aria-label={wideLabel.value}
                onClick={toggleTheater}
              >
                <UiIcon>
                  <TheaterIcon />
                </UiIcon>
              </UiButton>
            </span>
            {!props.preview && <UiButton
              size="small"
              class="ol-mediaplayer-close"
              aria-label={t("media.stop")}
              onClick={() => emit("close")}
            >
              <UiIcon><Close /></UiIcon>
              <span class="ol-mediaplayer-close-label">{t("media.stop")}</span>
            </UiButton>}
          </div>
        </Teleport>
      </div>
    )
  },
})
