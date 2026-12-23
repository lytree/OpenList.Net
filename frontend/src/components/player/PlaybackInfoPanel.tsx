import { defineComponent, ref, watch, type PropType } from "vue"
import { t } from "~/i18n"
import { medianValue, playbackReasonKey, type PlaybackInfoSnapshot } from "./playbackInfo"
import "~/styles/playback-info.scss"

/** 播放信息里单类指标的展示：原始采样与中位数。 */
function formatSamples(values: number[], unit: string): string {
  if (values.length === 0) return t("media.playback_info_no_samples")
  const median = medianValue(values)
  const samples = values.map((value) => `${value}${unit}`).join(" / ")
  return `${samples} · ${t("media.playback_info_median")} ${median ?? "-"}${unit}`
}

function formatReason(code: string): string {
  const key = playbackReasonKey(code)
  if (!key) return code
  const text = t(key)
  return text === key ? code : text
}

function formatVideo(info: PlaybackInfoSnapshot): string {
  const video = info.video
  if (!video) return "—"
  const size = video.width && video.height ? `${video.width}×${video.height}` : ""
  const fps = video.fps ? `${Math.round(video.fps * 100) / 100} fps` : ""
  return [video.codec, size, fps].filter(Boolean).join(" · ") || "—"
}

function formatAudio(info: PlaybackInfoSnapshot): string {
  const audio = info.audio
  if (!audio) return "—"
  const label = [audio.label, audio.language].filter(Boolean).join(" / ")
  const channels = audio.channels ? `${audio.channels}ch` : ""
  return [audio.codec, label, channels].filter(Boolean).join(" · ") || "—"
}

/**
 * 播放信息面板：实际方式、触发原因、编码 / 音轨 / 字幕、可用操作、失败原因与采样指标。
 * 复制诊断只复制已脱敏的纯文本，不包含任何播放地址。
 */
export default defineComponent({
  name: "PlaybackInfoPanel",
  props: {
    open: Boolean,
    info: { type: Object as PropType<PlaybackInfoSnapshot>, required: true },
    diagnostics: { type: String, default: "" },
  },
  emits: {
    close: () => true,
    action: (_id: string) => true,
  },
  setup(props, { emit }) {
    const copied = ref(false)
    let copyTimer: ReturnType<typeof setTimeout> | null = null

    watch(
      () => props.open,
      (open) => {
        if (open) copied.value = false
      },
    )

    async function copyDiagnostics() {
      const text = props.diagnostics
      if (!text) return
      try {
        if (navigator.clipboard?.writeText) {
          await navigator.clipboard.writeText(text)
        } else {
          const area = document.createElement("textarea")
          area.value = text
          area.setAttribute("readonly", "")
          area.style.position = "fixed"
          area.style.opacity = "0"
          document.body.appendChild(area)
          area.select()
          document.execCommand("copy")
          area.remove()
        }
        copied.value = true
        if (copyTimer) clearTimeout(copyTimer)
        copyTimer = setTimeout(() => (copied.value = false), 2000)
      } catch {
        copied.value = false
      }
    }

    return () => {
      if (!props.open) return null
      const info = props.info
      return (
        <div
          class="ol-playback-info-panel"
          role="dialog"
          aria-label={t("media.playback_info_title")}
          onClick={(event: MouseEvent) => event.stopPropagation()}
          onDblclick={(event: MouseEvent) => event.stopPropagation()}
        >
          <div class="ol-playback-info-head">
            <strong>{t("media.playback_info_title")}</strong>
            <button type="button" aria-label={t("media.playback_info_close")} onClick={() => emit("close")}>
              ×
            </button>
          </div>

          {info.failure ? (
            <div class="ol-playback-info-failure" role="alert">
              <span>{t(info.failure.labelKey)}</span>
              <small>{info.failure.code}</small>
            </div>
          ) : null}

          <dl class="ol-playback-info-list">
            <dt>{t("media.playback_info_mode")}</dt>
            <dd>{t(info.modeLabelKey)}</dd>

            <dt>{t("media.playback_info_quality")}</dt>
            <dd>
              {info.qualityLabel ? t(info.qualityLabel) : info.qualityId}
              {info.container ? ` · ${info.container}` : ""}
            </dd>

            <dt>{t("media.playback_info_reason")}</dt>
            <dd>
              {info.reasons.length > 0
                ? info.reasons.map((reason) => (
                    <span class="ol-playback-info-chip" key={reason}>
                      {formatReason(reason)}
                    </span>
                  ))
                : t("media.playback_info_none")}
            </dd>

            <dt>{t("media.playback_info_video")}</dt>
            <dd>{formatVideo(info)}</dd>

            <dt>{t("media.playback_info_audio")}</dt>
            <dd>{formatAudio(info)}</dd>

            <dt>{t("media.playback_info_subtitle")}</dt>
            <dd>
              {info.subtitle
                ? [info.subtitle.label, info.subtitle.language].filter(Boolean).join(" / ") ||
                  t("media.playback_info_none")
                : t("media.playback_info_none")}
            </dd>

            <dt>{t("media.playback_info_retries")}</dt>
            <dd>
              {info.retries.used}/{info.retries.max}
            </dd>

            <dt>{t("media.playback_info_first_frame")}</dt>
            <dd>{formatSamples(info.metrics.firstFrame, "ms")}</dd>

            <dt>{t("media.playback_info_seek")}</dt>
            <dd>{formatSamples(info.metrics.seek, "ms")}</dd>

            <dt>{t("media.playback_info_resume")}</dt>
            <dd>{formatSamples(info.metrics.resume, "s")}</dd>
          </dl>

          <div class="ol-playback-info-actions">
            {info.actions.map((action) => (
              <button
                type="button"
                key={action.id}
                class="ol-playback-info-action"
                data-action={action.id}
                onClick={() => emit("action", action.id)}
              >
                {t(action.labelKey)}
              </button>
            ))}
            <button
              type="button"
              class="ol-playback-info-copy"
              onClick={() => void copyDiagnostics()}
            >
              {copied.value ? t("media.playback_info_copied") : t("media.playback_info_copy")}
            </button>
          </div>

          <pre class="ol-playback-info-diagnostics">{props.diagnostics}</pre>
        </div>
      )
    }
  },
})
