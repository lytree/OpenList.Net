import { hasMediaArtwork } from "~/utils/mediaArtwork"
import { queue, queueCurrent } from "~/components/PlaybackQueue"
import ItemFields from "./ItemFields"
import PluginSubtitlePanel from "./PluginSubtitlePanel"
import { computed, defineComponent, onMounted, onUnmounted, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogClose, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiEmpty, UiIcon, UiInput, UiSelect, UiSelectOption, UiTag, toast } from "~/ui"
import {
  ArrowLeft,
  FolderOpened,
  Download,
  FullScreen,
  Plus,
  Select,
  Star,
  StarFilled,
  VideoCamera,
  VideoPlay,
  View,
} from "~/ui/icons"
import {
  MediaItemStatus,
  MediaLibraryType,
  mediaAddToPlaylist,
  mediaApplySubtitle,
  mediaGetItem,
  mediaGetItemTags,
  mediaGetState,
  mediaImageLink,
  mediaItemStreamLink,
  mediaListItemFiles,
  mediaMissingFiles,
  type MissingMediaFile,
  mediaListItemFileStates,
  mediaListPlaylists,
  mediaListTaxonomyItems,
  mediaSearchSubtitles,
  mediaSetItemTags,
  mediaUpdateState,
  mediaClearProgress,
  type MediaFile,
  type MediaItem,
  type MediaPlaylistSummary,
  type MediaTag,
  type SubtitleCandidate,
  type UserMediaState,
  type UserMediaFileState,
} from "~/api/media"
import { fsGet } from "~/api/fs"
import { adjacent, resolvePlayback } from "~/utils/mediaPlayback"
import { downloadLink, thumbLink } from "~/utils/link"
import { formatDuration, formatTime, humanSize } from "~/utils/format"
import { stageMediaManagement, clearMediaManagement } from "~/composables/mediaManagementIntent"
import { fetchOfflineDownloadTools } from "~/api/fs"
import { readMedia, writeMedia, requestKey } from "~/api/media/workflow"
import { mediaListGaps, mediaListEpisodeJobs, mediaFindEpisodeResources, mediaSubmitEpisodeJob, mediaRetryEpisodeJob, mediaFillGap, type Gap, type EpisodeJob as Job, type EpisodeResource as Resource } from "~/api/media/episode"
import { mediaApplySuggestedTag } from "~/api/media/governance"
import { pathDir } from "~/utils/path"
import { sourceDirectoryLocation } from "~/utils/mediaLinks"
import { resumeIndex, resumeSeconds } from "~/utils/mediaResume"
import { episodeGroups, episodeLabel, episodeNumbers } from "~/utils/mediaCatalog"
import { parseExternalPlayers } from "~/utils/externalPlayers"
import { useUserStore } from "~/stores/user"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import { mediaTrackPolicy, useMediaTracks } from "~/components/player/useMediaTracks"
import { usePlaybackController } from "~/components/player/usePlaybackController"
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

export default defineComponent({
  name: "MediaItemDetail",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()
    const settings = useSettingsStore()

    const item = ref<MediaItem | null>(null)
    const failedArtwork = ref<Set<string>>(new Set())
    const artworkKey = (current: MediaItem, kind: "poster" | "backdrop") => current.id + ":" + kind
    const showArtwork = (current: MediaItem, kind: "poster" | "backdrop" = "poster") =>
      hasMediaArtwork(current, kind) && !failedArtwork.value.has(artworkKey(current, kind))
    const artworkFailed = (current: MediaItem, kind: "poster" | "backdrop") => {
      failedArtwork.value = new Set([...failedArtwork.value, artworkKey(current, kind)])
    }
    watch(item, () => { failedArtwork.value = new Set() })
    const missingFiles = ref<MissingMediaFile[]>([])
    const files = ref<MediaFile[]>([])
    const overviewExpanded = ref(false)
    const detailOverview = ref<HTMLElement>()
    const detailFiles = ref<HTMLElement>()
    const detailMeta = ref<HTMLElement>()
    const detailSection = ref<"overview" | "files" | "metadata">("overview")
    watch(() => route.params.id, () => { detailSection.value = "overview" })
    function jumpDetail(target?: HTMLElement) { target?.scrollIntoView({ block: "start", behavior: "instant" }); target?.focus({ preventScroll: true }) }
    const overview = ref<HTMLElement>()
    const overviewClipped = ref(false)
    watch(overview, (element, _, onCleanup) => {
      overviewClipped.value = false
      if (!element) return
      const observer = new ResizeObserver(() => {
        if (!overviewExpanded.value) overviewClipped.value = element.scrollHeight > element.clientHeight
      })
      observer.observe(element)
      onCleanup(() => observer.disconnect())
    }, { flush: "post" })
    const season = ref("")
    // 未配置剧集目录时仅用文件名兜底，避免把普通目录名当成集号。
    const fileSeasons = computed(() => files.value.map(file => ({
      file, season: file.season?.toString() ?? episodeNumbers(file.path.split("/").pop() ?? "")?.season,
    })))
    const seasons = computed(() => [...new Set(fileSeasons.value.flatMap(row => row.season ? [row.season] : []))]
      .sort((a, b) => Number(a) - Number(b)))
    const seasonFiles = computed(() => season.value
      ? fileSeasons.value.filter(row => row.season === season.value).map(row => row.file)
      : files.value)
    const resolution = ref("")
    const resolutions = computed(() => [...new Set(seasonFiles.value.flatMap(file =>
      file.resolution?.trim() ? [file.resolution.trim()] : [],
    ))])
    const visibleFiles = computed(() => resolution.value
      ? seasonFiles.value.filter(file => file.resolution?.trim() === resolution.value)
      : seasonFiles.value)
    const state = ref<UserMediaState | null>(null)
    const versions = ref<Record<string, number>>({})
    const groups = computed(() => episodeGroups(visibleFiles.value))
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
    const layout = ref(localStorage.getItem("media.layout") || "player")
    const theaterOpen = ref(false)
    watch(layout, value => localStorage.setItem("media.layout", value))
    const immersive = computed(() => route.meta.immersive === true)

    /** 正在播放的文件；null 表示播放器关着。 */
    const playing = ref<MediaFile | null>(null)
    const playerSrc = ref("")
    /** 播放文件在 `play()` 里现签的签名（拼缩略图占位图复用，不额外发 fs/get）。 */
    const playingSign = ref("")
    /** 续播位置（条目级进度，不区分文件 —— 见遗留说明）。 */
    const startAt = ref(0)

    /** 宽屏侧栏的选集列表：条目下的全部文件。 */
    const episodes = computed(() =>
      files.value.map((file) => ({
        watched: fileStates.value[file.id]?.watched,
        position: fileStates.value[file.id]?.position_seconds,
        path: file.path,
        name: episodeLabel(file),
        size: file.size,
        duration: file.duration_seconds ?? 0,
      })),
    )

    const itemId = computed(() => Number(route.params.id))
    const libraryScope = computed(() => Number(route.query.library_id) > 0 ? Number(route.query.library_id) : undefined)
    function selectLibrary(value: string) { closePlayer(true); void router.replace({query:{...route.query,library_id:value || undefined,focus:undefined}}) }
    const { loadTracks, loadDanmaku, subtitleTracks, danmakuItems, clearTracks } = useMediaTracks(itemId)
    let generation = 0
    const completed = new Set<number>()

    /**
     * 统一播放控制器（与资源库视频预览共用）：观看会话、节流进度写回与片长/拖动计数。
     * 详情页只保留「哪个文件在播、手动切到哪一集」的业务编排和本地状态的乐观更新。
     */
    const playback = usePlaybackController({
      loggedIn: () => user.isLogin,
      onUnitState: next=>{
        if(next.item_id!==itemId.value)return
        for(const file of files.value.filter(f=>f.unit_id===next.unit_id)){
          const prior=fileStates.value[file.id]
          fileStates.value[file.id]={...next,file_id:file.id,audio_track:file.id===next.file_id?next.audio_track:prior?.audio_track,subtitle_track:file.id===next.file_id?next.subtitle_track:prior?.subtitle_track}
        }
      },
      onUnitConflict: ()=>toast.error(t("media.graph_progress_conflict")),
      onState: (id, next) => {
        if (id === itemId.value && next) state.value = next
      },
      onFinished: ({ meta, completed: done, position }) => {
        if (done) completed.add(meta.fileId)
        const now = new Date().toISOString()
        fileStates.value[meta.fileId] = {
          ...(fileStates.value[meta.fileId] ?? {
            id: 0,
            user_id: 0,
            item_id: meta.itemId,
            file_id: meta.fileId,
          }),
          watched: completed.has(meta.fileId),
          position_seconds: done ? 0 : position,
          last_played_at: now,
          updated_at: now,
        }
      },
    })
    const genres = computed<string[]>(() => {
      try {
        const raw = item.value?.genres
        return raw ? (JSON.parse(raw) as string[]) : []
      } catch {
        return []
      }
    })

    const online = ref(false)
    const onlineTags = ref<string[]>([])
    onMounted(() => {
      if (user.isLogin) void readMedia<boolean>("ai/status").then(r => online.value = r.data === true)
    })
    async function proposeTags() {
      const id = itemId.value
      if (!window.confirm("只向在线服务发送当前标题和题材以生成建议，继续吗？")) return
      const r = await writeMedia<{tags:string[]}>("ai/suggest",{itemId:id})
      if (id !== itemId.value) return
      if (r.code !== 200 || !r.data) return toast.error("建议不可用，可继续手工编辑")
      onlineTags.value = r.data.tags.filter(name => !itemTags.value.some(t => t.name.toLowerCase() === name.toLowerCase()))
    }
    const suggestions = ref<string[]>([])
    const applied = ref<{ name:string; evidenceId:number } | null>(null)
    async function applySuggestion(name:string, undoEvidenceId?:number, confirmedLabel = false) {
      const id = itemId.value
      tagSaving.value = true
      try {
        const resp = await mediaApplySuggestedTag(id, {name, undoEvidenceId, confirmedLabel})
        if (itemId.value !== id) return
        if (resp.code !== 200 || !resp.data) return toast.error(resp.message)
        itemTags.value = resp.data.tags
        applied.value = undoEvidenceId ? null : {name, evidenceId:resp.data.evidenceId}
        onlineTags.value = onlineTags.value.filter(x => x !== name)
        suggestions.value = suggestions.value.filter(x => x !== name)
      } finally { tagSaving.value = false }
    }
    const gaps = ref<Gap[]>([])
    const jobs = ref<Job[]>([])
    const resources = ref<Resource[]>([])
    const tools = ref<string[]>([])
    const tool = ref("")
    const searching = ref(false)
    async function searchEpisode(g: Gap) {
      const id = itemId.value
      const query = window.prompt(t("media.flow.search_episode"), item.value?.title + " S" + String(g.season).padStart(2,"0") + "E" + String(g.episode).padStart(2,"0"))
      if (!query?.trim() || searching.value) return
      searching.value = true
      resources.value = []
      try {
        const [res, available] = await Promise.all([
          mediaFindEpisodeResources(id, g.season, g.episode, query.trim()),
          fetchOfflineDownloadTools(),
        ])
        if (itemId.value !== id) return
        if (res.code !== 200 || available.code !== 200) return toast.error(res.code !== 200 ? res.message : available.message)
        resources.value = res.data ?? []
        tools.value = available.data ?? []
        tool.value = tools.value[0] ?? ""
        if (!resources.value.length || !tool.value) toast.info(t("media.flow.no_source"))
      } finally { searching.value = false }
    }
    async function submitJob(entry: Resource | Job) {
      const id = itemId.value
      const retry = "stage" in entry
      const details = retry ? "S" + entry.season + "E" + entry.episode + " · " + t("media.flow." + entry.stage) + " · " + entry.targetPath
        : [entry.source, entry.title, entry.version, tool.value, entry.target].join(" · ")
      if (!window.confirm(t(retry ? "media.flow.retry" : "media.flow.download") + "\n" + details)) return
      const result = retry ? await mediaRetryEpisodeJob(entry.id, { stage: entry.stage, requestId: requestKey() })
        : await mediaSubmitEpisodeJob(id, { resourceRef: entry.resourceRef, tool: tool.value, requestId: requestKey() })
      if (itemId.value !== id) return
      if (result.code !== 200) toast.error(result.message)
      await checkGaps()
    }
    function suggest() {
      const existing = new Set(itemTags.value.map(tag => tag.name.toLowerCase()))
      suggestions.value = [...new Set(genres.value.filter(name => typeof name === "string" && !existing.has(name.toLowerCase())))]
      if (!suggestions.value.length) toast.info(t("media.flow.no_suggestions"))
    }
    const gapPage = ref(1), gapSeason = ref(""), hasNextGap = ref(false)
    let gapGeneration = 0
    async function checkGaps(page = 1) {
      const generation = ++gapGeneration
      const id = itemId.value
      resources.value = []
      const [resp, status] = await Promise.all([mediaListGaps(id, page, gapSeason.value ? Number(gapSeason.value) : undefined), mediaListEpisodeJobs(id)])
      if (generation !== gapGeneration) return
      if (itemId.value === id) {
        if (status.code === 200) jobs.value = status.data ?? []
        else toast.error(status.message)
      }
      if (itemId.value !== id) return
      if (resp.code !== 200) return toast.error(resp.message)
      gapPage.value = page
      hasNextGap.value = resp.data?.length === 25
      gaps.value = resp.data ?? []
      if (!gaps.value.length) toast.info(t("media.flow.no_gaps"))
    }
    async function fill(gap: Gap) {
      const id = gap.candidateId
      if (!id || !window.confirm(t("media.flow." + gap.state) + " · S" + gap.season + "E" + gap.episode + "\n" + gap.title)) return
      const resp = await mediaFillGap(itemId.value, gap)
      if (resp.code !== 200) toast.error(resp.message)
      await checkGaps()
    }
    async function load() {
      onlineTags.value = []
      suggestions.value = []
      applied.value = null
      gapGeneration++
      gapPage.value = 1
      hasNextGap.value = false
      gapSeason.value = ""
      gaps.value = []
      jobs.value = []
      resources.value = []
      const ticket = ++generation
      loading.value = true
      try {
        // 游客没有个人状态：`/media/items/{id}/state` 需要登录，跟着发只会拿到 401、
        // 被全局 401 处理踢回登录页 —— 所以游客只取公开的两份数据。
        const [itemResp, filesResp] = await Promise.all([mediaGetItem(itemId.value, libraryScope.value), mediaListItemFiles(itemId.value, libraryScope.value)])
        if (ticket !== generation) return
        item.value = itemResp.code === 200 ? itemResp.data : null
        files.value = filesResp.code === 200 ? (filesResp.data ?? []) : []
        const restricted = mediaTrackPolicy(item.value).restricted
        const [stateResp, tagsResp, fileStatesResp, missingResp] = await Promise.all([
          user.isLogin ? mediaGetState(itemId.value, libraryScope.value) : Promise.resolve(null),
          restricted ? Promise.resolve(null) : mediaGetItemTags(itemId.value),
          user.isLogin ? mediaListItemFileStates(itemId.value, libraryScope.value) : Promise.resolve(null),
          restricted ? Promise.resolve(null) : mediaMissingFiles(itemId.value),
        ])
        if (ticket !== generation) return
        item.value = itemResp.code === 200 ? itemResp.data : null
        missingFiles.value = missingResp?.code === 200 ? missingResp.data ?? [] : []
        files.value = filesResp.code === 200 ? (filesResp.data ?? []) : []
        const focus = Number(route.query.focus)
        for (const [key, entries] of episodeGroups(files.value))
          if (entries.some(f => f.id === focus)) versions.value[key] = focus
        state.value = stateResp && stateResp.code === 200 ? stateResp.data : null
        itemTags.value = tagsResp?.code === 200 ? (tagsResp.data ?? []) : []
        const byFile: Record<number, UserMediaFileState> = {}
        for (const entry of fileStatesResp?.code === 200 ? (fileStatesResp.data ?? []) : []) {
          byFile[entry.file_id] = entry
        }
        fileStates.value = byFile
        completed.clear()
        for (const entry of Object.values(byFile)) if (entry.watched) completed.add(entry.file_id)

        // 「下一集」需要知道同系列还有哪些条目：只在有条目且挂了系列时多问一次。
        seriesItems.value = []
        if (item.value?.series_id) {
          const siblings = await mediaListTaxonomyItems("series", item.value.series_id, 1, 200)
          if (ticket !== generation) return
          if (siblings.code === 200) seriesItems.value = siblings.data?.content ?? []
        }
      } finally {
        if (ticket === generation) loading.value = false
      }
      if ((immersive.value || route.query.start) && files.value[0]) {
        const selected = files.value.find(f => f.id === Number(route.query.file))
        if (selected) await play(selected, route.query.start === "begin" ? 0 : undefined)
        else if (route.query.start === "begin") await play(files.value[0], 0)
        else await play(resumeTarget())
      }
    }

    onMounted(load)
    watch(() => user.token, () => { if (mediaTrackPolicy(item.value).restricted) closePlayer(true) })
    watch([itemId, libraryScope], () => {
      overviewExpanded.value = false
      versions.value = {}
      season.value = ""
      resolution.value = ""
      closePlayer(true)
      void load()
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
      if (!current || current.additional_read_only && current.poster_available !== true) return ""
      if (showArtwork(current)) return mediaImageLink(current.id, "poster", libraryScope.value)
      // A protected availability flag is authoritative; do not fall back to a raw file thumbnail.
      if (mediaTrackPolicy(current).restricted || current.poster_available !== undefined) return ""
      if (!playing.value || !settings.getBool("thumb_enable")) return ""
      const edge = settings.getNumber("thumb_max_size", 320)
      return thumbLink(playing.value.path, playingSign.value, edge)
    })

    /** 外部播放器清单：设置项为空时用内置预设（按当前平台过滤）。 */
    const externalPlayers = computed(() =>
      mediaTrackPolicy(item.value).restricted ? [] : parseExternalPlayers(settings.get("media_external_players")),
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
      return resumeSeconds(file.id, file.id === files.value[0]?.id, fileStates.value, state.value?.progress_seconds ?? 0)
    }

    function resumeTarget(): MediaFile {
      return files.value[resumeIndex(files.value, fileStates.value)]!
    }

    /**
     * 起播某个文件。
     *
     * `resumeAt` 是「重试」时带上来的位置：点重试意味着地址可能要重新签一次，
     * 但它不该把用户送回片头，所以位置显式覆盖续播位置。
     */
    async function freshPlayable(file: MediaFile, ticket: number): Promise<MediaItem | null> {
      const previous = item.value
      const id = itemId.value
      const [meta, current] = await Promise.all([mediaGetItem(id, libraryScope.value), mediaListItemFiles(id, libraryScope.value)]).catch(() => [null, null] as const)
      if (ticket !== generation || id !== itemId.value) return null
      const latest = meta?.code === 200 ? meta.data : null
      if (!latest || latest.id !== id || current?.code !== 200 ||
          !current.data?.some(row => row.id === file.id && row.path === file.path) ||
          previous?.content_protected && !latest.content_protected ||
          previous?.additional_read_only && !latest.additional_read_only ||
          latest.additional_read_only && !user.isLogin) {
        closePlayer(true)
        toast.error(t("media.play_failed"))
        return null
      }
      item.value = latest
      files.value = current.data ?? []
      return latest
    }

    async function play(file: MediaFile, resumeAt?: number) {
      const ticket = ++generation
      clearTracks()
      const latest = await freshPlayable(file, ticket)
      if (!latest || ticket !== generation) return
      const policy = mediaTrackPolicy(latest)
      if (policy.restricted) {
        playing.value = file
        playerSrc.value = mediaItemStreamLink(itemId.value, file.path, user.isLogin, libraryScope.value)
        playingSign.value = ""
        startAt.value = resumeAt ?? resumeAtFor(file)
        playback.start({ itemId: itemId.value, fileId: file.id, startAt: startAt.value,
          title: latest.title, path: file.path, libraryId: libraryScope.value, unitId: file.unit_id, unitRevision: fileStates.value[file.id]?.unit_revision ?? 0 })
        loadTracks(file, policy)
        return
      }
      // 游客没有登录态，`fs/get` 会 401；改走媒体域自己的代理端点（公开库才可见）。
      if (!user.isLogin) {
        playing.value = file
        playerSrc.value = mediaItemStreamLink(itemId.value, file.path, false, libraryScope.value)
        playingSign.value = ""
        startAt.value = resumeAt ?? 0
        playback.start({
          itemId: itemId.value,
          fileId: file.id,
          startAt: startAt.value,
          title: item.value?.title,
          path: file.path,
        })
        loadTracks(file, policy)
        return
      }
      // 直链要靠 fs/get 拿 raw_url（签名代理 /p/...）；没有 raw_url 就退回 /d。
      const resp = await resolvePlayback(file.path).catch(() => null)
      if (ticket !== generation) return
      if (!resp || resp.code !== 200 || !resp.data) {
        toast.error(resp?.message || t("media.play_failed"))
        return
      }
      playing.value = file
      playerSrc.value = resp.data.url
      // 缩略图占位图复用同一份签名（签名与路径绑定，无需再打一次 fs/get）
      playingSign.value = resp.data.sign ?? ""
      // 续播位置按文件取：多集条目每一集各记各的，单文件条目退回条目级进度；
      // 重试由调用方显式给位置。换文件就是新的一段会话，控制器内部会先把上一段收尾。
      startAt.value = resumeAt ?? resumeAtFor(file)
      playback.start({
        itemId: itemId.value,
        fileId: file.id,
        startAt: startAt.value,
        title: item.value?.title,
        path: file.path,
      })
      loadTracks(file, policy)
    }

    function closePlayer(keepTheater = false) {
      if (!keepTheater) theaterOpen.value = false
      generation++
      playback.finish()
      clearTracks()
      playing.value = null
      playerSrc.value = ""
      playingSign.value = ""
    }

    function onProgress(seconds: number, duration = 0) {
      if (!playing.value) return
      playback.progress(seconds, duration)
    }

    function onPaused(seconds: number) {
      playback.pause(seconds)
    }

    /** 片长一到手就交给会话跟踪器，不等下一个心跳（比例类度量的分母）。 */
    function onDuration(duration: number) {
      playback.setDuration(duration)
    }

    /** 用户拖进度条：只计数，搭下一次心跳的车送出去。 */
    function onSeek() {
      playback.seek()
    }

    function onCompleted() {
      playback.complete()
      if (user.isLogin && !item.value?.graph_managed && files.value.every(file => completed.has(file.id))) {
        const id = itemId.value
        void mediaUpdateState(id, { watched: true, progress_seconds: 0 }).then(resp => {
          if (id === itemId.value && resp.code === 200 && resp.data) state.value = resp.data
        })
      }
    }

    onUnmounted(() => {
      generation++
      playback.finish()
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
      if (playing.value && !mediaTrackPolicy(item.value).restricted) void loadDanmaku(playing.value)
    }

    /**
     * 播放器里的「重试」：重新签一次地址再从同一位置起播。
     *
     * 地址过期是最常见的不可恢复错误，而播放器自己无法重新签名 ——
     * 这里把位置带上重新走一遍 `play()`，签名与源地址都换成新的。
     */
    async function onRetry(seconds: number) {
      if (!playing.value) return
      const file = playing.value
      const ticket = ++generation
      clearTracks()
      const latest = await freshPlayable(file, ticket)
      if (!latest || ticket !== generation || playing.value?.id !== file.id) return false
      const policy = mediaTrackPolicy(latest)
      if (policy.restricted) {
        startAt.value = Math.max(0, Math.floor(seconds))
        playerSrc.value = mediaItemStreamLink(itemId.value, file.path, user.isLogin, libraryScope.value)
        playingSign.value = ""
        loadTracks(file, policy)
        return true
      }
      if (!user.isLogin) {
        startAt.value = Math.max(0, Math.floor(seconds))
        loadTracks(file, policy)
        return true
      }
      return resolvePlayback(file.path).then(resp => {
        if (ticket !== generation || playing.value?.id !== file.id) return
        if (!resp.data) { toast.error(t("media.play_failed")); return false }
        startAt.value = Math.max(0, Math.floor(seconds))
        playerSrc.value = resp.data.url
        playingSign.value = resp.data.sign ?? ""
        loadTracks(file, policy)
        return true
      }).catch(() => { if (ticket === generation) toast.error(t("media.play_failed")) })
    }

    /** 当前文件在同一清单里的相邻集（多文件条目 = 多集）。 */
    const currentFileIndex = computed(() =>
      files.value.findIndex((file) => file.id === playing.value?.id),
    )

    /** 正在播放文件所在分组的其它版本：播放失败时可从提示条直接换一个版本重试。 */
    const playingVersions = computed(() => {
      const file = playing.value
      if (!file) return []
      const options = episodeGroups(files.value).find(([, entries]) => entries.some((entry) => entry.id === file.id))?.[1]
      if (!options || options.length < 2) return []
      return options.map((option) => ({
        id: option.id,
        label: `${option.path.split("/").pop() ?? option.path}${option.resolution ? ` · ${option.resolution}` : ""}`,
      }))
    })

    function onVersionChange(fileId: number) {
      const file = files.value.find((entry) => entry.id === fileId)
      if (!file || file.id === playing.value?.id) return
      void play(file)
    }
    const nextFile = computed<MediaFile | null>(() => {
      const index = currentFileIndex.value
      return index >= 0 ? (files.value[adjacent(files.value, index, 1)] ?? null) : null
    })
    const prevFile = computed<MediaFile | null>(() => {
      const index = currentFileIndex.value
      return index > 0 ? (files.value[adjacent(files.value, index, -1)] ?? null) : null
    })

    /**
     * 同系列的下一条目：按「年份升序 → 标题升序」排，取当前条目的后一条。
     * 单文件条目没有「下一个文件」时，才用它接「下一集」（番号系列的主线场景）。
     */
    function seriesNeighbor(delta: number): MediaItem | null {
      const current = item.value
      if (!current?.series_id || seriesItems.value.length < 2) return null
      const ordered = [...seriesItems.value].sort(
        (a, b) => (a.year ?? 0) - (b.year ?? 0) || a.title.localeCompare(b.title),
      )
      const index = ordered.findIndex((row) => row.id === current.id)
      return index >= 0 ? (ordered[index + delta] ?? null) : null
    }
    const nextSeriesItem = computed(() => seriesNeighbor(1))
    const previousItem = computed(() => {
      if (route.query.start !== "queue") return seriesNeighbor(-1)
      const i = queue.value.findIndex(row => row.id === itemId.value)
      return i < 0 ? null : queue.value[i - 1] ?? null
    })

    const queued = computed(() => {
      if (route.query.start !== "queue") return null
      const i = queue.value.findIndex(x => x.id === itemId.value)
      return i < 0 ? null : queue.value[i + 1] ?? null
    })
    const hasNext = computed(() => Boolean(nextFile.value || queued.value || (route.query.start !== "queue" && nextSeriesItem.value)))
    const hasPrev = computed(() => Boolean(prevFile.value || previousItem.value))
    const nextLabel = computed(() => {
      if (nextFile.value) return nextFile.value.path.split("/").pop() ?? ""
      if (queued.value) return queued.value.title
      return route.query.start === "queue" ? "" : nextSeriesItem.value?.title ?? ""
    })

    /** 「下一集」浮层/按钮：能切文件就切文件，否则整页跳到系列里的下一条目。 */
    function switchItem(id: number) {
      const start = route.query.start === "queue" ? "queue" : "resume"
      if (start === "queue") queueCurrent.value = id
      if (id === itemId.value && files.value[0]) {
        void play(files.value[0], 0)
        return
      }
      void router.push({ name: immersive.value ? "media-play" : "media-item", params: { id }, query: { start } })
    }

    function onNext() {
      if (nextFile.value) {
        void play(nextFile.value)
        return
      }
      const target = route.query.start === "queue" ? queued.value : nextSeriesItem.value
      if (target) switchItem(target.id)
    }

    function onPrev() {
      if (prevFile.value) void play(prevFile.value)
      else if (previousItem.value) switchItem(previousItem.value.id)
    }

    // ---- 状态开关 ----------------------------------------------------------

    async function patchState(patch: Parameters<typeof mediaUpdateState>[1]) {
      const resp = await mediaUpdateState(itemId.value, patch, libraryScope.value)
      if (resp.code === 200 && patch.watched !== undefined) {
        completed.clear()
        if (patch.watched) for (const f of files.value) completed.add(f.id)
        const result = await mediaListItemFileStates(itemId.value, libraryScope.value)
        if (result.code === 200) fileStates.value = Object.fromEntries(result.data.map(f => [f.file_id, f]))
      }
      if (resp.code === 200 && resp.data) state.value = resp.data
      else toast.error(resp.message || "failed")
    }

    const clearBusy = ref(false)
    /** 清除观看进度：条目进度与所有文件的续播点、已看一并复位（收藏等标记保留）。 */
    async function clearProgress() {
      if (!user.isLogin || clearBusy.value) return
      clearBusy.value = true
      try {
        const resp = await mediaClearProgress(itemId.value)
        if (resp.code !== 200) return toast.error(resp.message || t("global.failed"))
        if (resp.data) state.value = resp.data
        completed.clear()
        fileStates.value = {}
        toast.success(t("media.progress_cleared"))
      } finally {
        clearBusy.value = false
      }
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
    // `ScrapeDialog` 与 `/media/manage/scrape/items/{id}/run` 接口都还在。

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
      if (!current || mediaTrackPolicy(current).restricted) return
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
      if (mediaTrackPolicy(item.value).restricted) return
      subtitleDialog.value = true
      subtitleCandidates.value = []
      subtitleSearched.value = false
      void searchSubtitles()
    }

    async function applySubtitle(candidate: SubtitleCandidate) {
      if (mediaTrackPolicy(item.value).restricted) return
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
            theaterOpen={theaterOpen.value}
            onTheaterChange={open => theaterOpen.value = open}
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
            restrictedSource={mediaTrackPolicy(current).restricted}
            publishedSpriteAvailable={current?.content_protected === true && playing.value.published_sprite_available === true}
            protectedTransportAvailable={current?.content_protected === true && playing.value.published_transport_available === true}
            protectedTranscodeAvailable={current?.content_protected === true && playing.value.published_transcode_available === true}
            protectedHlsAvailable={current?.content_protected === true && playing.value.published_hls_available === true}
            onSourceError={clearTracks}
            hasPrev={hasPrev.value}
            hasNext={hasNext.value}
            nextLabel={nextLabel.value}
            tracks={subtitleTracks.value}
            fileId={playing.value.id} filePath={playing.value.path}
            danmaku={danmakuItems.value}
            episodes={episodes.value}
            onEpisode={onEpisode}
            onDanmakuSaved={onDanmakuSaved}
            refreshSource={onRetry}
            onProgress={onProgress}
            onPaused={onPaused}
            onDuration={onDuration}
            onSeek={onSeek}
            onCompleted={onCompleted}
            onPrev={onPrev}
            onNext={onNext}
            versions={playingVersions.value}
            onVersionChange={onVersionChange}
            immersive={true}
            onClose={exitImmersive}
          />
        </div>
      )
    }

    return () => {
      if (loading.value) return <div class="ol-media-detail">{t("global.loading")}</div>
      const current = item.value
      if (immersive.value) return renderImmersive()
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
        <div class={["ol-media-detail", playing.value && layout.value === "cinema" && "ol-media-immersive", playing.value && "is-playing", "layout-" + layout.value]}>
            <div class="ol-media-detail-top">
              <UiButton size="small" onClick={() => router.back()}>
                <UiIcon style={{ marginRight: "4px" }}><ArrowLeft /></UiIcon>
                {t("media.back_to_library")}
              </UiButton>
              <div class="ol-play-layout">
                <select aria-label={t("media.layout")} value={layout.value}
                  onChange={e => (layout.value = (e.target as HTMLSelectElement).value)}>
                  <option value="player">{t("media.layout_player")}</option>
                  <option value="detail">{t("media.layout_detail")}</option>
                  <option value="cinema">{t("media.immersive_play")}</option>
                </select>
              </div>
            </div>
          <div class="ol-media-detail-head" ref={detailOverview} tabindex={-1}>
            {showArtwork(current, "backdrop") || showArtwork(current) ? (
              <img
                class="ol-media-backdrop"
                src={mediaImageLink(current.id, showArtwork(current, "backdrop") ? "backdrop" : "poster", libraryScope.value)}
                onError={e => {
                  const failedKind = new URL((e.currentTarget as HTMLImageElement).src, location.origin).searchParams.get("kind")
                  artworkFailed(current, failedKind === "backdrop" ? "backdrop" : "poster")
                }}
                alt=""
              />
            ) : null}
            <div class="ol-media-detail-info">
              {showArtwork(current) ? (
                <img class="ol-media-detail-poster" src={mediaImageLink(current.id, "poster", libraryScope.value)} alt={current.title}
                  onError={() => artworkFailed(current, "poster")} />
              ) : <div class="ol-media-detail-poster ol-mist-poster-fallback"><UiIcon><VideoCamera /></UiIcon></div>}
              <div class="ol-media-detail-meta">
                <div class="ol-mist-detail-breadcrumb">{t("media.tab_libraries")} › {current.title}</div>
                <h2 class="ol-media-detail-title">
                  {current.title}
                  {current.year ? <span class="ol-media-detail-year"> ({current.year})</span> : null}
                </h2>
                <div class="ol-mist-detail-facts">{[files.value[0]?.duration_seconds ? formatDuration(files.value[0].duration_seconds) : "", files.value[0]?.resolution].filter(Boolean).join(" · ")}</div>
                {current.additional_read_only && <p class="ol-field-help">{t("media.canonical_readonly_hint")}</p>}
                <div class="ol-media-detail-tags">
                  {current.rating ? <UiTag size="small" type="warning">★ {current.rating.toFixed(1)}</UiTag> : null}
                  {current.original_title ? <UiTag size="small" type="info">{current.original_title}</UiTag> : null}
                  {current.code ? <UiTag size="small">{current.code}</UiTag> : null}
                  {current.additional_read_only ? <UiTag size="small">{t("media.additional_source_readonly")}</UiTag> : statusText() ? <UiTag size="small" type="danger">{statusText()}</UiTag> : null}
                  {genres.value.map((genre) => (
                    <UiTag key={genre} size="small" type="info">
                      {genre}
                    </UiTag>
                  ))}
                </div>
                <p ref={overview} class={["ol-media-detail-overview", !overviewExpanded.value && "is-clamped"]}>
                  {current.overview || t("media.no_overview")}
                </p>
                {(overviewClipped.value || overviewExpanded.value) && (
                  <button type="button" class="ol-overview-toggle" aria-expanded={overviewExpanded.value}
                    onClick={() => (overviewExpanded.value = !overviewExpanded.value)}>
                    {t(overviewExpanded.value ? "media.overview_collapse" : "media.overview_expand")}
                  </button>
                )}

                {/* 标签：所有人可读，登录后可增删（后端整体替换，缺失按名创建） */}
                {!mediaTrackPolicy(current).restricted && <div class="ol-media-detail-tagbar">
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
                    <details class="ol-tag-editor" key={current.id}>
                      <summary>{t("media.add_tag")}</summary>
                      <span class="ol-media-detail-tagadd">
                        <UiInput
                          aria-label={t("media.add_tag")}
                          onKeydown={(event: KeyboardEvent) => {
                            if (event.key === "Enter" && !event.isComposing) void addTag()
                          }}
                          modelValue={newTag.value}
                          size="sm"
                          placeholder={t("media.add_tag_placeholder")}
                          onUpdate:modelValue={(value: string) => (newTag.value = value)}
                        />
                        <UiButton size="small" onClick={suggest}>{t("media.flow.suggest")}</UiButton>
                        {online.value && <UiButton size="small" onClick={proposeTags}>在线标签建议</UiButton>}
                        {onlineTags.value.map(name => <UiButton size="small" disabled={tagSaving.value} onClick={() => applySuggestion(name, undefined, true)}>确认追加 {name}</UiButton>)}
                        {!!onlineTags.value.length && <UiButton size="small" onClick={() => onlineTags.value = []}>取消</UiButton>}
                        {suggestions.value.map(name => <UiButton size="small" disabled={tagSaving.value} onClick={async () => {
                          await applySuggestion(name)
                        }}>+ {name}</UiButton>)}
                        {!!suggestions.value.length && <UiButton size="small" onClick={() => suggestions.value = []}>{t("global.cancel")}</UiButton>}
                        {!!applied.value && <UiButton size="small" disabled={tagSaving.value} onClick={async () => {
                          if (applied.value) await applySuggestion(applied.value.name, applied.value.evidenceId)
                        }}>{t("media.flow.undo")}</UiButton>}
                        <UiButton size="small" loading={tagSaving.value} onClick={addTag}>
                          {t("media.add_tag")}
                        </UiButton>
                      </span>
                    </details>
                  ) : null}
                </div>}
                {state.value && state.value.progress_seconds > 0 && <div class="ol-mist-resume"><div>{t("media.state_progress")}: {formatDuration(state.value.progress_seconds)}{state.value.duration_seconds ? " / " + formatDuration(state.value.duration_seconds) : ""}</div>{state.value.duration_seconds && state.value.duration_seconds > 0 ? <progress max={state.value.duration_seconds} value={Math.min(state.value.progress_seconds,state.value.duration_seconds)} /> : null}</div>}
                {files.value.length > 0 && !playing.value && (
                  <div class="ol-detail-play">
                    <UiButton type="primary" onClick={() => void play(resumeTarget())}>
                      <UiIcon><VideoPlay /></UiIcon>
                      {resumeAtFor(resumeTarget()) > 0 ? t("media.continue_watching") : t("media.play")}
                    </UiButton>
                    {resumeAtFor(resumeTarget()) > 0 && (
                      <span class="ol-detail-resume-time">{formatDuration(resumeAtFor(resumeTarget()))}</span>
                    )}
                    {files.value.length > 1 && <span title={resumeTarget().path}>{resumeTarget().path.split("/").pop()}</span>}
                  </div>
                )}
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
                      {!current.additional_read_only && <UiButton size="small" text={true} onClick={openPlaylistDialog}>
                        <UiIcon style={{ marginRight: "4px" }}><Plus /></UiIcon>
                        {t("media.add_to_playlist")}
                      </UiButton>}
                      {/* 字幕搜索要登录（会写回媒体目录） */}
                      {!mediaTrackPolicy(current).restricted && <UiButton size="small" text={true} onClick={openSubtitleDialog}>
                        {t("media.subtitles")}
                      </UiButton>}
                      {(state.value?.progress_seconds ||
                        state.value?.watched ||
                        Object.keys(fileStates.value).length > 0) && (
                        <UiButton size="small" text={true} loading={clearBusy.value} onClick={() => void clearProgress()}>
                          {t("media.clear_progress")}
                        </UiButton>
                      )}
                    </div>
                  </div>
                )}
              </div>
            </div>
          </div>

          {playing.value && playerSrc.value && (
            <MediaPlayer
              theaterOpen={theaterOpen.value}
              onTheaterChange={open => theaterOpen.value = open}
              immersive={layout.value === "cinema"}
              src={playerSrc.value}
              autoplay={true}
              itemId={itemId.value}
              startAt={startAt.value}
              poster={playerPoster.value}
              title={`${current.title} · ${playing.value.path.split("/").pop()}`}
              externalPlayers={externalPlayers.value}
              restrictedSource={mediaTrackPolicy(current).restricted}
              publishedSpriteAvailable={current?.content_protected === true && playing.value.published_sprite_available === true}
              protectedTransportAvailable={current?.content_protected === true && playing.value.published_transport_available === true}
              protectedTranscodeAvailable={current?.content_protected === true && playing.value.published_transcode_available === true}
              protectedHlsAvailable={current?.content_protected === true && playing.value.published_hls_available === true}
              onSourceError={clearTracks}
              hasPrev={hasPrev.value}
              hasNext={hasNext.value}
              nextLabel={nextLabel.value}
              tracks={subtitleTracks.value}
              fileId={playing.value.id} filePath={playing.value.path}
              danmaku={danmakuItems.value}
              episodes={episodes.value}
              onEpisode={onEpisode}
              onDanmakuSaved={onDanmakuSaved}
              refreshSource={onRetry}
              onProgress={onProgress}
              onPaused={onPaused}
              onDuration={onDuration}
              onSeek={onSeek}
              onCompleted={onCompleted}
              onPrev={onPrev}
              onNext={onNext}
              versions={playingVersions.value}
              onVersionChange={onVersionChange}
              onClose={() => layout.value === "cinema" ? (layout.value = "player") : closePlayer()}
            />
          )}

          {!playing.value && <nav class="ol-mist-detail-tabs" aria-label={t("media.tab_libraries")}><UiButton size="small" aria-pressed={detailSection.value === "overview"} onClick={() => { detailSection.value = "overview"; jumpDetail(detailOverview.value) }}>{t("media.detail_overview")}</UiButton><UiButton size="small" aria-pressed={detailSection.value === "files"} onClick={() => { detailSection.value = "files"; jumpDetail(detailFiles.value) }}>{t("media.files")} ({files.value.length})</UiButton><UiButton size="small" aria-pressed={detailSection.value === "metadata"} onClick={() => { detailSection.value = "metadata"; jumpDetail(detailMeta.value) }}>{t("media.detail_metadata")}</UiButton>{user.isLogin && !mediaTrackPolicy(current).restricted && <UiButton size="small" onClick={openSubtitleDialog}>{t("media.subtitles")}</UiButton>}</nav>}
          <div class="ol-mist-detail-split">
          {/* 多文件条目播放中已有选集面板：隐藏底部文件列表，避免重复列表和白占位；单文件条目仍保留操作区 */}
          {!(playing.value && files.value.length > 1) && (
          <div class="ol-media-detail-files" ref={detailFiles} tabindex={-1}>
            <div class="ol-media-section-title">
              {t("media.files")} <span class="ol-media-section-count">{groups.value.length}</span>
              {current.graph_managed && <select class="ol-version-select" aria-label={t("media.graph_library_scope")} data-graph-library-scope value={libraryScope.value ?? ""} onChange={e=>selectLibrary((e.target as HTMLSelectElement).value)}>
                <option value="">{t("media.graph_all_permitted_libraries")}</option>
                {(current.graph_libraries??[]).map(lib=><option value={lib.id} key={lib.id}>{lib.name}</option>)}
              </select>}
            </div>
            {seasons.value.length > 1 && (
              <div class="ol-media-facet-row">
                {["", ...seasons.value].map(value => (
                  <button type="button" key={value} aria-pressed={season.value === value}
                    class={["ol-media-chip-tag", season.value === value && "is-on"]}
                    onClick={() => { season.value = value; resolution.value = "" }}>
                    {value ? t("media.season_name") + " " + value : t("media.season_all")}
                  </button>
                ))}
              </div>
            )}
            {resolutions.value.length > 1 && (
              <div class="ol-media-facet-row">
                <span class="ol-media-facet-label">{t("media.tpl_resolution")}</span>
                {["", ...resolutions.value].map(value => (
                  <button type="button" key={value} aria-pressed={resolution.value === value}
                    class={["ol-media-chip-tag", resolution.value === value && "is-on"]}
                    onClick={() => (resolution.value = value)}>
                    {value || t("media.filter_all")}
                  </button>
                ))}
              </div>
            )}
            {user.isLogin && !mediaTrackPolicy(current).restricted && <div class="ol-gap-tools">
              <input type="number" min={0} placeholder={t("media.season_name")} aria-label={t("media.flow.season")}
                value={gapSeason.value} onInput={e => gapSeason.value = (e.target as HTMLInputElement).value}/>
              <UiButton size="small" onClick={() => void checkGaps()}>{t("media.flow.gaps")}</UiButton>
              {(gapPage.value > 1 || hasNextGap.value) && <>
                <UiButton disabled={gapPage.value <= 1} onClick={() => void checkGaps(gapPage.value - 1)}>‹</UiButton>
                {gapPage.value}
                <UiButton disabled={!hasNextGap.value} onClick={() => void checkGaps(gapPage.value + 1)}>›</UiButton>
              </>}
            </div>}
            {jobs.value.map(job => <div key={job.id} style={{overflowWrap:"anywhere"}}>
              S{job.season}E{job.episode} · {t("media.flow." + job.stage)} · {job.tool} · {job.version} · {job.targetPath} · {job.transferId ?? job.taskId}
              {job.stage.endsWith("_failed") && <UiButton size="small" onClick={() => void submitJob(job)}>{t("media.flow.retry")}</UiButton>}
            </div>)}
            {resources.value.length > 0 && <div>
              <select value={tool.value} onChange={e => tool.value = (e.target as HTMLSelectElement).value}>
                {tools.value.map(name => <option value={name}>{name}</option>)}
              </select>
              {resources.value.map(row => <div key={row.resourceRef}>{row.title} · {row.version} · {row.source} · {row.target}
                <UiButton size="small" disabled={!tool.value} onClick={() => void submitJob(row)}>{t("media.flow.download")}</UiButton>
              </div>)}
            </div>}
            {gaps.value.map(gap => <div>S{gap.season}E{gap.episode} · {t("media.flow." + gap.state)} · {gap.title} {gap.reason && t("media.flow." + gap.reason)} {gap.taskId}
              {gap.state === "no_source" && <UiButton size="small" disabled={searching.value} onClick={() => void searchEpisode(gap)}>{t("media.flow.search_episode")}</UiButton>}
              {["download","retry"].includes(gap.state) && <UiButton size="small" onClick={() => void fill(gap)}>{t("media.flow." + gap.state)}</UiButton>}
            </div>)}
            {missingFiles.value.map(file => (
              <div class="ol-dialog-hint">
                {t("media.missing_file")} · {file.name}
                {user.isLogin && file.fileId && <UiButton size="small" onClick={async () => {
                  if (file.fileId) {
                    stageMediaManagement({ kind: "relink", libraryId: current.library_id, fileId: file.fileId,
                      returnTo: router.currentRoute.value.fullPath })
                    if (await router.push({ name: "manage-media-import" })) clearMediaManagement()
                  }
                }}>{t("media.flow.relink")}</UiButton>}
                {file.disposition && <span> · {t(`media.retention.${file.disposition}`)}
                  {file.reasons?.map(reason => <span> · {t(`media.retention.${reason}`)}</span>)}
                </span>}
              </div>
            ))}
            {files.value.length === 0 ? (
              <div class="ol-dialog-hint">{t("media.no_files")}</div>
            ) : (
              groups.value.map(([key, options]) => {
                const file = options.find(f => f.id === versions.value[key])
                  ?? options[resumeIndex(options, fileStates.value)]!
                const position = resumeAtFor(file)
                return (
                <div
                  key={key}
                  class={
                    playing.value?.id === file.id || Number(route.query.focus) === file.id
                      ? "ol-media-file is-active"
                      : "ol-media-file"
                  }
                >
                  <UiIcon class="ol-media-file-icon"><VideoCamera /></UiIcon>
                  {options.length > 1 ? (
                    <select class="ol-media-file-name ol-version-select" value={file.id}
                      aria-label={key + " " + t("media.file_version")}
                      onChange={event => { versions.value[key] = Number((event.target as HTMLSelectElement).value) }}>
                      {options.map(option => (
                        <option key={option.id} value={option.id}>
                          {option.version_label ? option.version_label + " · " : ""}{episodeLabel(option)} · {option.resolution || humanSize(option.size)}
                        </option>
                      ))}
                    </select>
                  ) : <span class="ol-media-file-name" title={file.path}>
                    {file.version_label ? file.version_label + " · " : ""}{episodeLabel(file)}
                  </span>}
                  {user.isLogin && !current.graph_managed && <UiButton size="small" {...{ title: t("media.flow.locate") }} aria-label={t("media.flow.locate")} onClick={() => void router.push({
                    name: "files", query: { path: pathDir(file.path), focus: file.path },
                  })}><UiIcon><FolderOpened /></UiIcon></UiButton>}
                  <span class="ol-media-file-meta">
                    {user.isLogin && !mediaTrackPolicy(current).restricted && <span title="mpv">{current.id}/{file.id} · </span>}
                    {file.resolution || "-"} · {formatDuration(file.duration_seconds)} ·{" "}
                    {humanSize(file.size)}
                    {fileStates.value[file.id]?.watched ? " · " + t("media.state_watched")
                      : position > 0 ? " · " + t("media.continue_watching") + " " + formatDuration(position) : ""}
                  </span>
                  {user.isLogin && !mediaTrackPolicy(current).restricted && <UiButton size="small" {...{ title: t("media.file_download") }} aria-label={t("media.file_download")} onClick={async () => {
                    const res = await fsGet(file.path)
                    if (res.code === 200) window.location.assign(downloadLink(file.path, res.data.sign))
                    else toast.error(res.message)
                  }}><UiIcon><Download /></UiIcon></UiButton>}
                  <UiButton size="small" type="primary" plain={true} onClick={() => void play(file)}>
                    {t("media.play")}
                  </UiButton>
                  <UiButton
                    size="small" {...{ title: t("media.immersive_play") }} aria-label={t("media.immersive_play")}
                    onClick={() => void router.push({ name: "media-play", params: { id: itemId.value }, query: { file: file.id } })}
                  >
                    <UiIcon><FullScreen /></UiIcon>
                  </UiButton>
                </div>
                )
              })
            )}
          </div>
          )}

          <aside class="ol-mist-detail-aside" ref={detailMeta} tabindex={-1}>
            <div class="ol-media-section-title">{t("media.detail_metadata")}</div>
            <dl class="ol-mist-media-facts"><dt>{t("media.choose_type")}</dt><dd>{t(current.type === MediaLibraryType.Movie ? "media.type_movie" : current.type === MediaLibraryType.TvShow ? "media.type_tv" : current.type === MediaLibraryType.Code ? "media.type_code" : "media.type_mixed")}</dd>{current.year && <><dt>{t("media.filter_year")}</dt><dd>{current.year}</dd></>}{current.metadata_provider && <><dt>{t("media.choose_source")}</dt><dd>{current.metadata_provider}</dd></>}<dt>{t("media.files")}</dt><dd>{files.value.length}</dd></dl>
            {!mediaTrackPolicy(current).restricted && <ItemFields key={current.id} id={current.id} library={current.library_id} />}
            <div class="ol-media-detail-foot">
            <span>{t("media.last_scan")}: {formatTime(current.updatedAt)}</span>
            <span class="ol-media-source-path" title={current.directory_path}>
              {current.directory_path}
            </span>
            {(user.isLogin || settings.homeGuestAccess) && current.directory_path ? (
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

          </aside>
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
                    <PluginSubtitlePanel itemId={itemId.value} libraryId={libraryScope.value ?? 0} files={files.value} language={subtitleLang.value} active={subtitleDialog.value} selectedFileId={playing.value?.id ?? 0} />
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
