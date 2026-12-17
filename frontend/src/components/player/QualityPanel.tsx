import { defineComponent, type PropType } from "vue"
import { t } from "~/i18n"
import type { VideoQualityOption, VideoQualitiesData } from "~/api/fs"

/**
 * 清晰度 / 音轨 / 字幕烧录 / 章节面板（从 VideoJsStage 拆出的展示层）。
 *
 * 只负责把当前状态画出来并把用户选择 emit 回去；换源重试与降级策略由舞台处理。
 */
export default defineComponent({
  name: "QualityPanel",
  props: {
    open: { type: Boolean, default: false },
    probe: { type: Object as PropType<VideoQualitiesData["probe"]>, default: undefined },
    qualities: { type: Array as PropType<VideoQualityOption[]>, default: () => [] },
    qualityId: { type: String, default: "original" },
    suggested: { type: String, default: "original" },
    audioIndex: { type: Number, default: 0 },
    burnIndex: { type: Number, default: -1 },
  },
  emits: {
    select: (_id: string) => true,
    audio: (_index: number) => true,
    burn: (_index: number) => true,
    seek: (_seconds: number) => true,
  },
  setup(props, { emit }) {
    return () => {
      if (!props.open || props.qualities.length === 0) return null
      return (
        <div class="ol-quality-panel">
          <div class="ol-quality-panel-head">{t("media.quality")}</div>
          <div class="ol-quality-list">
            <button
              type="button"
              class={["ol-quality-item", props.qualityId === "original" && "is-active"]
                .filter(Boolean)
                .join(" ")}
              onClick={() => emit("select", "original")}
            >
              {t("media.quality_original")}
            </button>
            <button
              type="button"
              class={["ol-quality-item", props.qualityId === "auto" && "is-active"]
                .filter(Boolean)
                .join(" ")}
              onClick={() => emit("select", "auto")}
            >
              {t("media.auto_quality")}
            </button>
            {props.probe?.codec === "h264" && (
              <button
                type="button"
                class="ol-quality-item"
                onClick={() => emit("select", props.suggested === "audio" ? "audio" : "remux")}
              >
                MP4 · {props.suggested === "audio" ? "AAC" : "Remux"}
              </button>
            )}
            {props.probe && (
              <small>
                {props.probe.codec} · {props.probe.width}×{props.probe.height} ·{" "}
                {props.probe.fps.toFixed(2)} fps
              </small>
            )}
            {props.probe && props.probe.audio.length > 1 && (
              <select
                aria-label={t("media.audio_track")}
                value={props.audioIndex}
                onChange={(e: Event) => emit("audio", Number((e.target as HTMLSelectElement).value))}
              >
                {props.probe.audio.map((audio) => (
                  <option value={audio.index}>
                    {audio.index + 1} · {audio.language} {audio.title} {audio.codec}
                  </option>
                ))}
              </select>
            )}
            {props.probe?.subtitles.some((sub) => sub.codec.endsWith("_subtitle")) && (
              <select
                value={props.burnIndex}
                onChange={(e: Event) => emit("burn", Number((e.target as HTMLSelectElement).value))}
              >
                <option value="-1">{t("media.subtitles")} —</option>
                {props.probe.subtitles
                  .filter((sub) => ["hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle"].includes(sub.codec))
                  .map((sub) => (
                    <option value={sub.index}>
                      {sub.language} · {sub.codec}
                    </option>
                  ))}
              </select>
            )}
            {props.probe?.chapters.map((chapter) => (
              <button
                type="button"
                class="ol-quality-item"
                onClick={() => emit("seek", chapter.start)}
              >
                {Math.floor(chapter.start)}s · {chapter.title}
              </button>
            ))}
            {props.qualities.map((entry) => (
              <button
                key={entry.id}
                type="button"
                class={["ol-quality-item", props.qualityId === entry.id && "is-active"]
                  .filter(Boolean)
                  .join(" ")}
                onClick={() => emit("select", entry.id)}
              >
                {entry.label}
              </button>
            ))}
          </div>
        </div>
      )
    }
  },
})
