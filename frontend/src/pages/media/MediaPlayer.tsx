import { computed, defineComponent, onMounted, onUnmounted, ref, watch, type PropType } from "vue"
import { UiButton, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { Close, RefreshRight } from "~/ui/icons"
import {
  buildExternalPlayerUrl,
  type ExternalPlayer,
} from "~/utils/externalPlayers"
import { mediaSpriteMeta, mediaSpriteUrl, type MediaSpriteMeta } from "~/api/media"
import { t } from "~/i18n"

/**
 * 媒体详情页的内嵌播放器。
 *
 * **为什么不复用首页的 `VideoPreview`**：它把「同目录兄弟视频做剧集列表」绑在
 * 路由 query 上（`?path=&preview=video`），媒体详情页没有这套路由语义；
 * 而媒体页自己就掌握条目的全部文件清单，切集 = 点下一行，不需要路由跳转。
 *
 * 进度上报由父组件（ItemDetail）负责：播放器只负责「现在第几秒」，
 * 节流、写回哪个条目、要不要标记看完，都是媒体域的事。
 */

const RATES = [0.5, 0.75, 1, 1.25, 1.5, 2]

/** 播放器要挂的字幕轨道（VTT Blob URL 由父组件准备好）。 */
export interface PlayerSubtitleTrack {
  /** `<track src>`：通常是 Blob URL。 */
  src: string
  /** 显示名（文件名）。 */
  label: string
  /** BCP-47 语言标签。 */
  lang: string
}

/** 秒 → mm:ss / h:mm:ss（时间轴悬浮提示用）。 */
function formatClock(seconds: number): string {
  const total = Math.max(0, Math.floor(seconds))
  const h = Math.floor(total / 3600)
  const m = Math.floor((total % 3600) / 60)
  const s = total % 60
  const mm = String(m).padStart(2, "0")
  const ss = String(s).padStart(2, "0")
  return h > 0 ? `${h}:${mm}:${ss}` : `${mm}:${ss}`
}

export default defineComponent({
  name: "MediaPlayer",
  props: {
    src: { type: String, required: true },
    /** 起播位置（秒），来自条目的 `progress_seconds`。 */
    startAt: { type: Number, default: 0 },
    poster: { type: String, default: "" },
    title: { type: String, default: "" },
    /** 条目 id：用于取时间轴预览精灵图（0 = 不请求）。 */
    itemId: { type: Number, default: 0 },
    /** 设置项 `media_external_players` 解析后的外部播放器清单（空数组则不渲染入口）。 */
    externalPlayers: {
      type: Array as PropType<ExternalPlayer[]>,
      default: () => [],
    },
    /** 是否有「下一集」（同一条目的下一个文件，或同一系列的下一条目）。 */
    hasNext: { type: Boolean, default: false },
    /** 下一集的展示名（文件名 / 条目标题）；空则浮层只显示「下一集」。 */
    nextLabel: { type: String, default: "" },
    /** 字幕轨道（空数组则不渲染字幕选择器）。 */
    tracks: {
      type: Array as PropType<PlayerSubtitleTrack[]>,
      default: () => [],
    },
  },
  emits: {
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
    ended: () => true,
    /** 用户点了「下一集」浮层（父组件决定跳文件还是跳条目）。 */
    next: () => true,
    close: () => true,
  },
  setup(props, { emit }) {
    const videoRef = ref<HTMLVideoElement | null>(null)
    const rate = ref(1)
    const failed = ref(false)
    /** startAt 只消费一次：续播 seek 之后用户再拖回开头不该再被拽走。 */
    const startAtConsumed = ref(false)

    /** 字幕轨道：-1 = 关闭，其余为 `props.tracks` 下标。 */
    const activeTrack = ref(-1)
    /** 画面旋转角度（0/90/180/270），竖屏视频或摆正的拍摄素材用。 */
    const rotation = ref(0)

    function applyTrackMode(index: number) {
      const video = videoRef.value
      if (!video) return
      for (let i = 0; i < video.textTracks.length; i++) {
        video.textTracks[i]!.mode = i === index ? "showing" : "disabled"
      }
    }

    function rotate() {
      rotation.value = (rotation.value + 90) % 360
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
     * 顶部工具条 3 秒无操作自动收起（原生 controls 不替换，仍是浏览器自带的进度条/音量）。
     * 收起只影响标题、倍速、外部播放器、关闭这一排；鼠标一动立刻回来。
     */
    const barVisible = ref(true)
    let barTimer: ReturnType<typeof setTimeout> | null = null

    function hideBarLater() {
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

    // ---- 时间轴预览（精灵图） ------------------------------------------
    const currentSeconds = ref(0)
    const duration = ref(0)
    const sprite = ref<MediaSpriteMeta | null>(null)
    /** 悬停位置比例 0–1；null 表示没在悬停。 */
    const hoverRatio = ref<number | null>(null)
    let spriteRequested = false

    async function loadSprite() {
      if (spriteRequested || !props.itemId) return
      spriteRequested = true
      const resp = await mediaSpriteMeta(props.itemId)
      if (resp.code === 200 && resp.data) sprite.value = resp.data
    }

    function ratioFromEvent(event: MouseEvent): number {
      const el = event.currentTarget as HTMLElement | null
      if (!el) return 0
      const rect = el.getBoundingClientRect()
      if (rect.width <= 0) return 0
      return Math.min(1, Math.max(0, (event.clientX - rect.left) / rect.width))
    }

    function onTimelineMove(event: MouseEvent) {
      if (!sprite.value) return
      hoverRatio.value = ratioFromEvent(event)
    }

    function onTimelineLeave() {
      hoverRatio.value = null
    }

    function onTimelineClick(event: MouseEvent) {
      const video = videoRef.value
      if (!video || duration.value <= 0) return
      video.currentTime = ratioFromEvent(event) * duration.value
      emit("seek")
      hoverRatio.value = null
    }

    /** 当前播放位置（进度条填充宽度）。 */
    const progressPercent = computed(() =>
      duration.value > 0 ? Math.min(100, (currentSeconds.value / duration.value) * 100) : 0,
    )

    /**
     * 悬停时浮出的预览帧：按比例映射到 10×10 网格里的一格，用 `background-position` 取图。
     * 与一次性向服务端要帧相比，一次请求就换 100 个预览点。
     */
    const spritePreview = computed(() => {
      const meta = sprite.value
      const ratio = hoverRatio.value
      if (!meta || ratio === null) return null
      const total = meta.columns * meta.rows
      const index = Math.min(total - 1, Math.max(0, Math.floor(ratio * total)))
      const col = index % meta.columns
      const row = Math.floor(index / meta.columns)
      return {
        seconds: ratio * duration.value,
        style: {
          backgroundImage: `url(${mediaSpriteUrl(props.itemId)})`,
          backgroundSize: `${meta.frame_width * meta.columns}px ${meta.frame_height * meta.rows}px`,
          backgroundPosition: `-${col * meta.frame_width}px -${row * meta.frame_height}px`,
          width: `${meta.frame_width}px`,
          height: `${meta.frame_height}px`,
          left: `${Math.min(Math.max(ratio * 100, 8), 92)}%`,
        },
      }
    })

    /** `video.duration` 在元数据到位前是 NaN，统一在这里挡掉。 */
    function knownDuration(video: HTMLVideoElement): number {
      return Number.isFinite(video.duration) && video.duration > 0 ? video.duration : 0
    }

    function onLoadedMetadata() {
      const video = videoRef.value
      if (!video) return
      const length = knownDuration(video)
      duration.value = length
      if (length > 0) emit("duration", length)
      // 元数据到位才算真正开播：片头标题卡从这一刻开始计时。
      flashTitleCard()
      // 元数据到位才知道时长：这时再去要精灵图，避免对不可播放的源白发一次请求。
      void loadSprite()
      // `<track>` 元素在视频加载元数据后才进入 textTracks，这时才能设置显示模式。
      applyTrackMode(activeTrack.value)
      if (startAtConsumed.value) return
      if (props.startAt > 5 && length > 0 && props.startAt < length - 10) {
        video.currentTime = props.startAt
      }
      startAtConsumed.value = true
    }

    function onTimeUpdate() {
      const video = videoRef.value
      if (!video || !video.currentTime) return
      currentSeconds.value = video.currentTime
      emit("progress", video.currentTime, knownDuration(video))
    }

    /** 拖动：换源（`emptied`）与元数据回填引起的 seek 不算用户拖动，这里不区分 —— 见调用方口径。 */
    function onSeeking() {
      emit("seek")
    }

    function onEnded() {
      emit("ended")
    }

    watch(activeTrack, (index) => applyTrackMode(index))

    watch(
      () => props.src,
      () => {
        // 换源（切集）重置：新文件从 0 开始（续播位置由父组件传新的 startAt）
        startAtConsumed.value = false
        failed.value = false
        currentSeconds.value = 0
        duration.value = 0
        hoverRatio.value = null
        // 换集时上一集的字幕不跟过来（轨道由父组件重新准备），旋转也回到正向。
        activeTrack.value = -1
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

    function onError() {
      failed.value = true
    }

    /**
     * 交给本机播放器：`src` 可能是相对路径（`/p/...`），先补成绝对地址再套模板。
     * 自定义协议被浏览器拦截时 `window.open` 返回 null —— 这里不弹窗，保持静默失败，
     * 与首页外置预览的策略一致（无法可靠区分「没装」和「被拦」）。
     */
    function openExternal(playerId: string) {
      const player = props.externalPlayers.find((p) => p.id === playerId)
      if (!player) return
      const absolute = new URL(props.src, location.origin).toString()
      window.open(buildExternalPlayerUrl(player, absolute), "_blank", "noopener")
    }

    onMounted(pokeBar)

    onUnmounted(() => {
      if (titleTimer) clearTimeout(titleTimer)
      if (barTimer) clearTimeout(barTimer)
      // 关页面/关播放器前把最后位置交出去，别丢最近几秒
      const video = videoRef.value
      if (video && video.currentTime > 0) emit("progress", video.currentTime, knownDuration(video))
    })

    return () => (
      <div class="ol-mediaplayer" onMousemove={pokeBar} onMouseleave={leaveBar}>
        {/* 工具条：3 秒无操作收起（`.is-hidden` 只改透明度/位移，不影响布局跳变）。 */}
        <div class={["ol-mediaplayer-bar", !barVisible.value && "is-hidden"]} aria-hidden={!barVisible.value}>
          <span class="ol-mediaplayer-title">{props.title}</span>
          <UiTag size="small" type="info">
            {t("media.resume_hint")}
          </UiTag>
          {props.externalPlayers.length > 0 ? (
            <UiDropdown
              trigger="click"
              onCommand={(id: string) => openExternal(id)}
              v-slots={{
                default: () => (
                  <UiButton size="small" text={true}>
                    {t("media.external_player")}
                  </UiButton>
                ),
                dropdown: () => (
                  <UiDropdownMenu>
                    {props.externalPlayers.map((player) => (
                      <UiDropdownItem key={player.id} command={player.id}>
                        {player.name}
                      </UiDropdownItem>
                    ))}
                  </UiDropdownMenu>
                ),
              }}
            />
          ) : null}
          <UiSelect
            modelValue={rate.value}
            size="xs"
            style={{ width: "90px" }}
            onUpdate:modelValue={(value: string) => {
              rate.value = Number(value)
              if (videoRef.value) videoRef.value.playbackRate = rate.value
            }}
          >
            {RATES.map((value) => (
              <UiSelectOption key={value} label={`${value}x`} value={value} />
            ))}
          </UiSelect>
          {props.tracks.length > 0 ? (
            <UiSelect
              modelValue={activeTrack.value}
              size="xs"
              style={{ width: "150px" }}
              onUpdate:modelValue={(value: number | string) => (activeTrack.value = Number(value))}
            >
              <UiSelectOption label={t("media.subtitle_off")} value={-1} />
              {props.tracks.map((track, index) => (
                <UiSelectOption key={track.src} label={track.label} value={index} />
              ))}
            </UiSelect>
          ) : null}
          {/* 原生 title 不能直接挂组件（TSX 类型拒绝），包一层 span 承载提示 */}
          <span title={t("media.rotate")}>
            <UiButton size="small" text={true} onClick={rotate}>
              <UiIcon style={{ transform: `rotate(${rotation.value}deg)` }}>
                <RefreshRight />
              </UiIcon>
            </UiButton>
          </span>
          <UiButton size="small" onClick={() => emit("close")}>
            <UiIcon style={{ marginRight: "4px" }}><Close /></UiIcon>
            {t("media.stop")}
          </UiButton>
        </div>
        {failed.value ? (
          <div class="ol-mediaplayer-failed">{t("media.play_failed")}</div>
        ) : (
          <>
            <div class="ol-mediaplayer-stage">
              <video
                ref={videoRef}
                class="ol-mediaplayer-video"
                src={props.src}
                poster={props.poster || undefined}
                controls={true}
                preload="metadata"
                style={rotation.value ? { transform: `rotate(${rotation.value}deg)` } : undefined}
                onLoadedmetadata={onLoadedMetadata}
                onTimeupdate={onTimeUpdate}
                onSeeking={onSeeking}
                onEnded={onEnded}
                onError={onError}
              >
                {props.tracks.map((track) => (
                  <track
                    key={track.src}
                    kind="subtitles"
                    src={track.src}
                    srclang={track.lang || "und"}
                    label={track.label}
                  />
                ))}
              </video>
              {/* 片头 5 秒标题卡：覆盖在画面上方，CSS 动画自己淡出。 */}
              {showTitleCard.value ? (
                <div class="ol-mediaplayer-titlecard">
                  <span class="ol-mediaplayer-titlecard-text">{props.title}</span>
                </div>
              ) : null}
              {/* 结束前 10 秒的「下一集」：点了立即切（不等播完）。 */}
              {showNextOverlay.value ? (
                <button type="button" class="ol-mediaplayer-next" onClick={() => emit("next")}>
                  <span class="ol-mediaplayer-next-kicker">{t("media.next_episode")}</span>
                  {props.nextLabel ? (
                    <span class="ol-mediaplayer-next-name">{props.nextLabel}</span>
                  ) : null}
                </button>
              ) : null}
            </div>
            {/* 时间轴预览：悬停出缩略帧，点击跳转。没有精灵图（ffmpeg 缺失等）时整条不渲染。 */}
            {sprite.value && duration.value > 0 ? (
              <div
                class="ol-mediaplayer-timeline"
                title={t("media.timeline_preview")}
                onMousemove={onTimelineMove}
                onMouseleave={onTimelineLeave}
                onClick={onTimelineClick}
              >
                <div
                  class="ol-mediaplayer-timeline-fill"
                  style={{ width: `${progressPercent.value}%` }}
                />
                {spritePreview.value ? (
                  <div class="ol-mediaplayer-sprite" style={spritePreview.value.style}>
                    <span class="ol-mediaplayer-sprite-time">
                      {formatClock(spritePreview.value.seconds)}
                    </span>
                  </div>
                ) : null}
              </div>
            ) : null}
          </>
        )}
      </div>
    )
  },
})
