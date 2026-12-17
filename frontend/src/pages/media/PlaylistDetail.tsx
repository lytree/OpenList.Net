import { useMediaTracks } from "~/components/player/useMediaTracks"
import { computed, defineComponent, nextTick, onMounted, onUnmounted, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiEmpty, UiIcon, UiTag, confirm, toast } from "~/ui"
import { ArrowDown, ArrowLeft, ArrowRight, ArrowUp, Delete, VideoPlay } from "~/ui/icons"
import {
  mediaBatchStates,
  mediaGetPlaylist,
  mediaGetState,
  mediaImageLink,
  mediaListItemFiles,
  mediaListItemFileStates,
  mediaRemovePlaylistItem,
  mediaReorderPlaylist,
  mediaReportWatch,
  mediaUpdateState,
  type MediaFile,
  type MediaItem,
  type MediaPlaylistDetail,
  type UserMediaState,
} from "~/api/media"
import { fsGet } from "~/api/fs"
import { moveIdBy, nextQueuePos, prevQueuePos } from "~/utils/mediaCatalog"
import { rawLink, thumbLink } from "~/utils/link"
import { resumeIndex, resumeSeconds } from "~/utils/mediaResume"
import { createWatchTracker } from "~/utils/watchSession"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import MediaPlayer from "./MediaPlayer"

/**
 * 播放列表详情页 —— `/media/playlists/:id`。
 *
 * 三个职责：排序（走 `POST /items/reorder`，传**完整新顺序**，后端对未列出的成员做
 * 「保持相对顺序追加到末尾」的兜底）、移出、以及**整单连播**。
 *
 * 连播的队列是两层的（条目 → 文件）：一个条目可能由多个分片文件组成，
 * 「下一集」在同一项内是下一片、在项边界上是下一条。这个推进规则抽在
 * `utils/mediaCatalog` 的 `nextQueuePos` / `prevQueuePos` 里，被单测钉住。
 *
 * 为什么在本页播而不再跳详情页：队列语义（上一集/下一集/自动连播）只有持有
 * **完整条目顺序**的地方才能实现，详情页只知道自己那一条。进度写回与详情页同一套
 * 口径（10 秒节流 + 关播放器/离开页面兜底），条目标看过仍然交给 `ended`。
 */

/** 进度写回间隔（秒）。与 ItemDetail 保持一致。 */
const SAVE_INTERVAL_SECONDS = 10

export default defineComponent({
  name: "MediaPlaylistDetail",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()

    const playlist = ref<MediaPlaylistDetail | null>(null)
    const loading = ref(true)
    const busy = ref(false)

    const playlistId = computed(() => Number(route.params.id))
    const items = computed<MediaItem[]>(() => playlist.value?.items ?? [])

    /**
     * 队列里每一条的个人状态（`item_id → state`），只为打「已看」角标。
     *
     * 一次批量取，不逐条 `GET /items/{id}/state`：队列动辄几十条，逐条打会变成
     * 几十个并发请求。列表接口本身不返回个人状态（元数据全局共享、状态每人不同），
     * 所以角标只能由这里补。
     */
    const states = ref<Record<number, UserMediaState>>({})
    const stateOf = (id: number) => states.value[id]

    // ---- 播放队列 ----------------------------------------------------------

    /** 正在播的条目 id；用 id 而不是下标 —— 重排/移出会让下标漂移。 */
    const playingItemId = ref(0)
    const { loadSubtitles, loadDanmaku, subtitleTracks, danmakuItems, clearTracks } = useMediaTracks(playingItemId)
    const watchedFiles = new Set<number>()
    const positions = ref<Record<number, number>>({})
    let generation = 0
    /** 当前条目的文件清单（进队列时才拉，列表页不需要它）。 */
    const playingFiles = ref<MediaFile[]>([])
    /** 当前条目内的文件下标。 */
    const filePos = ref(0)
    const playerSrc = ref("")
    /** 当前文件在 `playAt()` 里现签的签名（拼缩略图占位图复用，不额外发 fs/get）。 */
    const playerSign = ref("")
    const startAt = ref(0)
    const opening = ref(false)
    /**
     * 正在换源（切集）的窗口。
     *
     * `MediaPlayer` 卸载时会把最后位置 emit 一次，而切集时我们在**同一个 tick** 里就把
     * `playingItemId` 换成了新条目 —— 那次迟到的 emit 会带着旧位置写进新条目的进度。
     * 所以换源期间关掉进度落库，等 Vue 把新播放器挂好（`nextTick`）再开。
     */
    const switching = ref(false)
    /** 播放器报上来的最新位置（节流写回用，关播放器时要落盘）。 */
    let lastSeenSeconds = 0
    let lastSavedSeconds = 0
    let lastSavedAt = 0
    /** 当前这一片的片长（秒），0 表示还没拿到。比例类度量靠它当分母。 */
    let lastSeenDuration = 0

    /**
     * 观看会话：一次播放一段。换文件/下一条 = tracker 里换 token；
     * 整个条目播完、关播放器、离开页面各自收尾（口径见 utils/watchSession）。
     */
    const watchSession = createWatchTracker(mediaReportWatch)

    const playingIndex = computed(() => items.value.findIndex((it) => it.id === playingItemId.value))
    const playingItem = computed<MediaItem | null>(() =>
      playingIndex.value >= 0 ? items.value[playingIndex.value] : null,
    )
    const pos = computed(() => ({ item: playingIndex.value, file: filePos.value }))
    const nextPos = computed(() =>
      playingItem.value
        ? nextQueuePos(pos.value, playingFiles.value.length, items.value.length)
        : null,
    )
    const prevPos = computed(() =>
      playingItem.value ? prevQueuePos(pos.value, items.value.length) : null,
    )

    /**
     * 播放器占位图。
     *
     * 有海报就原样用海报（不覆盖）；没有海报时回退到当前文件缩略图 —— 视频取首帧、
     * PDF 取首页，否则进播放器先是一块黑屏。
     *
     * 退化条件：当前条目/文件还没定位到、`thumb_enable` 关闭时返回空串。
     * `MediaPlayer` 把空串渲染成 `poster={undefined}`，所以既不会发请求，也不会有破图。
     */
    const playerPoster = computed(() => {
      const active = playingItem.value
      if (!active) return ""
      if (active.poster_path) return mediaImageLink(active.id)
      const file = playingFiles.value[filePos.value]
      if (!file || !settings.getBool("thumb_enable")) return ""
      const edge = settings.getNumber("thumb_max_size", 320)
      return thumbLink(file.path, playerSign.value, edge)
    })

    let loadId = 0
    async function load() {
      const current = ++loadId
      loading.value = true
      try {
        const resp = await mediaGetPlaylist(playlistId.value)
        if (current !== loadId) return
        if (resp.code === 200) {
          playlist.value = resp.data
          void loadStates()
        } else {
          playlist.value = null
          states.value = {}
          if (resp.code !== 404) toast.error(resp.message)
        }
      } finally {
        if (current === loadId) loading.value = false
      }
    }

    /** 拉队列里所有条目的个人状态。失败只是没角标，不影响列表本身。 */
    async function loadStates() {
      const current = loadId
      const ids = items.value.map((entry) => entry.id)
      if (ids.length === 0) {
        states.value = {}
        return
      }
      const resp = await mediaBatchStates(ids)
      if (current !== loadId || resp.code !== 200) return
      const map: Record<number, UserMediaState> = {}
      for (const state of resp.data ?? []) map[state.item_id] = state
      states.value = map
    }

    onMounted(() => void load())
    watch(playlistId, () => {
      closePlayer()
      void load()
    })

    /**
     * 从第 `itemIndex` 个条目的第 `fileIndex` 个文件开始播。
     *
     * 每次都重新拉文件清单与个人状态：文件清单可能因为重扫而变，续播位置也只能现取。
     */
    async function playAt(itemIndex: number, fileIndex?: number) {
      const target = items.value[itemIndex]
      if (!target || opening.value) return
      const ticket = ++generation
      opening.value = true
      switching.value = true
      try {
        const [filesResp, stateResp, progress] = await Promise.all([
          mediaListItemFiles(target.id),
          mediaGetState(target.id),
          mediaListItemFileStates(target.id),
        ])
        if (generation !== ticket) return
        const files = filesResp.code === 200 ? (filesResp.data ?? []) : []
        if (files.length === 0) {
          toast.warning(t("media.no_files"))
          return
        }
        const entries = progress.code === 200 ? progress.data ?? [] : []
        const byFile = Object.fromEntries(entries.map(row => [row.file_id, row]))
        const safeFile = fileIndex === undefined ? resumeIndex(files, byFile) : Math.min(Math.max(fileIndex, 0), files.length - 1)
        const file = files[safeFile]
        if (!file) return
        // 直链要现签（签名代理 /p/...）；拿不到 raw_url 时 rawLink 会退回 /d。
        const link = await fsGet(file.path)
        if (generation !== ticket) return
        if (link.code !== 200 || !link.data) {
          toast.error(link.message || t("media.play_failed"))
          return
        }

        const state = stateResp.code === 200 ? stateResp.data : null
        watchSession.end(lastSeenSeconds)
        positions.value = Object.fromEntries(entries.map(row => [row.file_id, row.position_seconds]))
        if (target.id !== playingItemId.value) watchedFiles.clear()
        for (const row of entries) if (row.watched) watchedFiles.add(row.file_id)
        playingItemId.value = target.id
        void loadSubtitles(file)
        void loadDanmaku(file)
        playingFiles.value = files
        filePos.value = safeFile
        playerSrc.value = rawLink(file.path, link.data.raw_url, link.data.sign)
        // 缩略图占位图复用同一份签名（签名与路径绑定，无需再打一次 fs/get）
        playerSign.value = link.data.sign ?? ""
        lastSavedSeconds = resumeSeconds(file.id, safeFile === 0, byFile, state?.progress_seconds ?? 0)
        lastSeenDuration = 0
        lastSeenSeconds = lastSavedSeconds
        lastSavedAt = 0
        startAt.value = lastSavedSeconds
        // 换集 = 新的一段会话（tracker 先把上一段收尾）
        watchSession.start(target.id, file.id, startAt.value)
      } finally {
        opening.value = false
        // 新播放器挂载完再放行进度；提前放行会把旧播放器卸载时的那次 emit 记到新条目上
        void nextTick(() => {
          switching.value = false
        })
      }
    }

    function closePlayer() {
      generation++
      clearTracks()
      watchSession.end(lastSeenSeconds)
      void flushProgress()
      playingItemId.value = 0
      playingFiles.value = []
      filePos.value = 0
      playerSrc.value = ""
      playerSign.value = ""
      startAt.value = 0
      lastSeenSeconds = 0
      lastSavedSeconds = 0
    }

    /** 离开播放器/离开页面时把最后位置补写一次（播放器自己也会 emit，节流保证不重复）。 */
    async function flushProgress() {
      const id = playingItemId.value
      if (!id || switching.value || lastSeenSeconds <= 0) return
      if (Math.abs(lastSeenSeconds - lastSavedSeconds) < 2) return
      await saveProgress(lastSeenSeconds)
    }

    async function saveProgress(seconds: number) {
      const id = playingItemId.value
      if (!id) return
      lastSeenSeconds = seconds
      lastSavedSeconds = seconds
      lastSavedAt = Date.now()
      // 心跳与进度同频：一个记"看到哪"，一个记"看了多久"。
      // 片长搭这趟车送出去——服务端算最远/离开比例要用它当分母。
      watchSession.beat(seconds, lastSeenDuration)
      // 进度是后台写：失败不弹错（下一次节流还会再写一次），但也不静默吞掉状态
      await mediaUpdateState(id, { progress_seconds: Math.floor(seconds) })
    }

    function onProgress(seconds: number, duration = 0) {
      if (!playingItemId.value || switching.value || !watchSession.active) return
      if (duration > 0) lastSeenDuration = duration
      lastSeenSeconds = seconds
      const now = Date.now()
      const moved = Math.abs(seconds - lastSavedSeconds) >= SAVE_INTERVAL_SECONDS
      if (!moved || now - lastSavedAt < SAVE_INTERVAL_SECONDS * 1000) return
      void saveProgress(seconds)
    }

    /** 片长一到手就交给跟踪器：续播起播那一发上报还没有分母，补这一发比例才准。 */
    function onDuration(duration: number) {
      lastSeenDuration = duration > 0 ? duration : 0
      if (watchSession.active) watchSession.setDuration(duration)
    }

    /** 用户拖进度条：只计数，搭下一次心跳的车送出去。 */
    function onSeek() {
      watchSession.seek()
    }

    function onCompleted() {
      const current = playingItemId.value
      const file = playingFiles.value[filePos.value]
      if (!file) return
      watchedFiles.add(file.id)
      positions.value[file.id] = 0
      watchSession.end(lastSeenSeconds, true)
      lastSavedSeconds = lastSeenSeconds = 0
      if (current && playingFiles.value.every(entry => watchedFiles.has(entry.id))) {
        // 看完：标记 watched 且进度清零，避免「看完了还从 47 分钟续播」
        void mediaUpdateState(current, { watched: true, progress_seconds: 0 }).then((resp) => {
          // 角标当场生效：否则要等下次进页面才变成「已看」，连播的成就感就断了
          if (resp.code === 200 && resp.data) states.value = { ...states.value, [current]: resp.data }
        })
      }
    }

    async function onEnded() {
      const step = nextPos.value
      if (step) {
        await playAt(step.item, step.file)
        return
      }
      closePlayer()
      if (items.value.length > 0) toast.success(t("media.playlist_finished"))
    }

    const next = () => {
      const step = nextPos.value
      if (step) void playAt(step.item, step.file)
    }
    const previous = () => {
      const step = prevPos.value
      if (step) void playAt(step.item, step.file)
    }

    onUnmounted(() => {
      generation++
      loadId++
      watchSession.end(lastSeenSeconds)
      void flushProgress()
    })

    /**
     * 移动一格。
     *
     * `busy` 是必要的：连点上移时若两个请求并发，后到的 reorder 会拿旧顺序覆盖，
     * 结果看起来「点了没反应」。
     */
    async function move(item: MediaItem, delta: number) {
      const current = playlist.value
      if (!current || busy.value) return
      const ids = current.items.map((entry) => entry.id)
      const nextIds = moveIdBy(ids, item.id, delta)
      // 已经在首/尾：纯函数会原样返回，不必打后端
      if (nextIds.every((id, index) => id === ids[index])) return

      const byId = new Map(current.items.map((entry) => [entry.id, entry]))
      const optimistic = nextIds
        .map((id) => byId.get(id))
        .filter((entry): entry is MediaItem => Boolean(entry))
      playlist.value = { ...current, items: optimistic }

      busy.value = true
      try {
        const resp = await mediaReorderPlaylist(current.id, nextIds)
        if (resp.code === 200) playlist.value = resp.data
        else {
          toast.error(resp.message || t("global.failed"))
          await load()
        }
      } finally {
        busy.value = false
      }
    }

    async function remove(item: MediaItem) {
      const current = playlist.value
      if (!current || busy.value) return
      const ok = await confirm({
        title: t("media.remove"),
        description: t("media.confirm_remove_playlist_item", { title: item.title }),
        danger: true,
      })
      if (!ok) return
      busy.value = true
      try {
        const resp = await mediaRemovePlaylistItem(current.id, item.id)
        if (resp.code === 200) {
          playlist.value = resp.data
          // 移出后队列变短：已取回的状态里留着被删条目也没害处，但下次渲染前先对齐一次更干净
          void loadStates()
          // 播着的那一条被移出了：停掉播放器，别留一个不在队列里的音轨
          if (playingItemId.value === item.id) closePlayer()
          toast.success(t("media.removed_from_playlist"))
        } else {
          toast.error(resp.message || t("global.failed"))
        }
      } finally {
        busy.value = false
      }
    }

    const openItem = (item: MediaItem) =>
      void router.push({ name: "media-item", params: { id: item.id } })

    return () => {
      const current = playlist.value
      const active = playingItem.value
      const activeFile = playingFiles.value[filePos.value]

      return (
        <div class="ol-media">
          <div class="ol-media-toolbar">
            <div class="ol-media-title-row">
              <UiButton size="small" text={true} onClick={() => router.push({ name: "media-playlists" })}>
                <UiIcon style={{ marginRight: "4px" }}>
                  <ArrowLeft />
                </UiIcon>
                {t("media.all_playlists")}
              </UiButton>
              <span class="ol-media-page-title">{current?.name ?? t("media.tab_playlists")}</span>
              <UiTag size="small" type="info">
                {items.value.length === 1
                  ? t("media.playlist_item_one")
                  : t("media.playlist_items", { count: items.value.length })}
              </UiTag>
              <UiButton
                size="small"
                type="primary"
                disabled={items.value.length === 0 || opening.value}
                onClick={() => void playAt(0)}
              >
                <UiIcon style={{ marginRight: "4px" }}>
                  <VideoPlay />
                </UiIcon>
                {t("media.play_all")}
              </UiButton>
            </div>
          </div>

          {current?.description ? (
            <p class="ol-media-playlist-detail-desc">{current.description}</p>
          ) : null}

          {/* 队列导航：位置 + 上一集/下一集。播放器本身只负责「现在第几秒」。 */}
          {playerSrc.value && active ? (
            <div class="ol-media-queue-nav">
              <span class="ol-media-queue-pos">
                {t("media.queue_position", {
                  index: playingIndex.value + 1,
                  total: items.value.length,
                })}
              </span>
              <span class="ol-media-queue-now" title={active.title}>
                {t("media.playing")}: {active.title}
                {playingFiles.value.length > 1 && activeFile
                  ? ` · ${filePos.value + 1}/${playingFiles.value.length}`
                  : ""}
              </span>
              <span title={t("media.prev_item")}>
                <UiButton size="small" disabled={!prevPos.value} onClick={previous}>
                  <UiIcon>
                    <ArrowLeft />
                  </UiIcon>
                </UiButton>
              </span>
              <span title={t("media.next_item")}>
                <UiButton size="small" disabled={!nextPos.value} onClick={next}>
                  <UiIcon>
                    <ArrowRight />
                  </UiIcon>
                </UiButton>
              </span>
            </div>
          ) : null}

          {playerSrc.value && active ? (
            <MediaPlayer
              src={playerSrc.value}
              startAt={startAt.value}
              autoplay={true}
              poster={playerPoster.value}
              title={
                activeFile
                  ? `${active.title} · ${activeFile.path.split("/").pop()}`
                  : active.title
              }
              itemId={playingItemId.value}
              fileId={activeFile?.id ?? 0}
              tracks={subtitleTracks.value}
              danmaku={danmakuItems.value}
              onDanmakuSaved={() => activeFile && void loadDanmaku(activeFile)}
              episodes={playingFiles.value.map(file => ({
                path: file.path, name: file.path.split("/").pop() || file.path, size: file.size,
                watched: watchedFiles.has(file.id), position: positions.value[file.id], duration: file.duration_seconds ?? 0,
              }))}
              onEpisode={(path: string) => {
                const index = playingFiles.value.findIndex(file => file.path === path)
                if (index >= 0 && index !== filePos.value) void playAt(playingIndex.value, index)
              }}
              filePath={activeFile?.path ?? ""}
              hasPrev={Boolean(prevPos.value)}
              hasNext={Boolean(nextPos.value)}
              onPrev={previous}
              onNext={next}
              onProgress={onProgress}
              onPaused={(seconds: number) => { if (watchSession.active && !switching.value) void saveProgress(seconds) }}
              onDuration={onDuration}
              onSeek={onSeek}
              onCompleted={onCompleted}
              onEnded={() => void onEnded()}
              onClose={closePlayer}
            />
          ) : null}

          {items.value.length === 0 && !loading.value ? (
            <UiEmpty description={t("media.no_playlist_items")} />
          ) : (
            <div class="ol-media-queue">
              {items.value.map((item, index) => (
                <div
                  key={item.id}
                  class={
                    item.id === playingItemId.value
                      ? "ol-media-queue-row is-playing"
                      : "ol-media-queue-row"
                  }
                >
                  <span class="ol-media-queue-index">{index + 1}</span>
                  <div class="ol-media-queue-poster" onClick={() => openItem(item)}>
                    {item.poster_path ? (
                      <img src={mediaImageLink(item.id)} alt={item.title} loading="lazy" />
                    ) : (
                      <div class="ol-media-queue-poster-fallback" />
                    )}
                  </div>
                  <div class="ol-media-queue-meta" onClick={() => openItem(item)}>
                    <div class="ol-media-queue-title" title={item.title}>
                      {item.title}
                    </div>
                    <div class="ol-media-queue-sub">
                      {item.year ? <span>{item.year}</span> : null}
                      {item.code ? <span class="ol-media-code">{item.code}</span> : null}
                      {/* 已看角标：状态按页批量取一次，播完当场翻转（见 onEnded） */}
                      {stateOf(item.id)?.watched ? (
                        <span class="ol-media-queue-badge is-watched">{t("media.watched_count")}</span>
                      ) : null}
                    </div>
                  </div>
                  <div class="ol-media-queue-ops">
                    {/* EP 的 ElButton 没有 title 属性，提示挂在 span 上（同管理台写法） */}
                    <span title={t("media.move_up")}>
                      <UiButton
                        size="small"
                        text={true}
                        disabled={index === 0 || busy.value}
                        onClick={() => void move(item, -1)}
                      >
                        <UiIcon>
                          <ArrowUp />
                        </UiIcon>
                      </UiButton>
                    </span>
                    <span title={t("media.move_down")}>
                      <UiButton
                        size="small"
                        text={true}
                        disabled={index === items.value.length - 1 || busy.value}
                        onClick={() => void move(item, 1)}
                      >
                        <UiIcon>
                          <ArrowDown />
                        </UiIcon>
                      </UiButton>
                    </span>
                    {/* 在这里播，而不是跳详情页：队列语义只有本页知道 */}
                    <UiButton
                      size="small"
                      type="primary"
                      plain={true}
                      loading={opening.value && item.id !== playingItemId.value}
                      onClick={() => void playAt(index)}
                    >
                      <UiIcon style={{ marginRight: "4px" }}>
                        <VideoPlay />
                      </UiIcon>
                      {t("media.play")}
                    </UiButton>
                    <span title={t("media.remove")}>
                      <UiButton
                        size="small"
                        text={true}
                        type="danger"
                        disabled={busy.value}
                        onClick={() => void remove(item)}
                      >
                        <UiIcon>
                          <Delete />
                        </UiIcon>
                      </UiButton>
                    </span>
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>
      )
    }
  },
})
