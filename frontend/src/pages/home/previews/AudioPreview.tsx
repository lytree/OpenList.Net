import { defineComponent, ref, type PropType } from "vue"
import { Headset } from "~/ui/icons"
import { UiButton, UiSelect, UiSelectOption, UiSwitch } from "~/ui"
import { humanSize } from "~/utils/format"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import type { PreviewChildProps } from "./types"

const RATES = [0.5, 0.75, 1, 1.25, 1.5, 2]

/** 音频预览使用宿主提供的同目录歌单。 */
export default defineComponent({
  name: "AudioPreview",
  props: {
    obj: { type: Object as PropType<PreviewChildProps["obj"]>, required: true },
    src: { type: String, required: true },
    trackIndex: { type: Number, default: -1 },
    trackCount: { type: Number, default: 0 },
  },
  emits: { trackChange: (_index: number) => true },
  setup(props, { emit }) {
    const audioRef = ref<HTMLAudioElement | null>(null)
    const settings = useSettingsStore()
    // 自动播放由设置项 audio_autoplay 控制（默认关）：此前这里硬编码 true，
    // 打开任意音频就自动出声，且后台开关没有任何效果。
    const autoplay = settings.getBool("audio_autoplay")
    const rate = ref(1)
    const loop = ref(false)
    const failed = ref(false)
    // 封面加载失败（该音频没有内嵌封面 → 后端 404）时退回耳机图标。
    const coverFailed = ref(false)

    function onRateChange(value: unknown) {
      rate.value = Number(value)
      if (audioRef.value) audioRef.value.playbackRate = rate.value
    }

    function onToggleLoop(value: string | number | boolean) {
      loop.value = Boolean(value)
      if (audioRef.value) audioRef.value.loop = loop.value
    }

    return () => (
      <div class="ol-audio-preview">
        <div class="ol-audio-cover">
          {props.obj.thumb && !coverFailed.value ? (
            <img
              src={props.obj.thumb}
              alt=""
              class="ol-audio-cover-img"
              // 没有内嵌封面的音频后端会回 404：退成图标，别留裂图。
              onError={() => (coverFailed.value = true)}
            />
          ) : (
            <Headset class="ol-audio-cover-icon" />
          )}
        </div>
        <div class="ol-audio-title" title={props.obj.name}>
          {props.obj.name}
        </div>
        <div class="ol-preview-hint">{humanSize(props.obj.size)}</div>

        {failed.value ? (
          <div class="ol-preview-empty">{t("home.preview.play_failed")}</div>
        ) : (
          <audio
            ref={audioRef}
            class="ol-audio-el"
            src={props.src}
            controls={true}
            autoplay={autoplay}
            onEnded={() => {
              if (autoplay && !loop.value && props.trackIndex >= 0 && props.trackIndex + 1 < props.trackCount)
                emit("trackChange", props.trackIndex + 1)
            }}
            onLoadedmetadata={() => {
              if (audioRef.value) audioRef.value.playbackRate = rate.value
            }}
            onError={() => (failed.value = true)}
          />
        )}

        {props.trackCount > 1 && props.trackIndex >= 0 && (
          <div class="ol-preview-toolbar ol-audio-tracks">
            <UiButton size="small" disabled={props.trackIndex === 0}
              onClick={() => emit("trackChange", props.trackIndex - 1)}>{t("home.preview.prev_track")}</UiButton>
            <span class="ol-preview-hint">{props.trackIndex + 1} / {props.trackCount}</span>
            <UiButton size="small" disabled={props.trackIndex + 1 >= props.trackCount}
              onClick={() => emit("trackChange", props.trackIndex + 1)}>{t("home.preview.next_track")}</UiButton>
          </div>
        )}
        <div class="ol-preview-toolbar">
          <span class="ol-preview-hint">{t("home.preview.playback_rate")}</span>
          <UiSelect
            modelValue={rate.value}
            size="small"
            style={{ width: "92px" }}
            onUpdate:modelValue={onRateChange}
          >
            {RATES.map((value) => (
              <UiSelectOption key={value} label={`${value}x`} value={value} />
            ))}
          </UiSelect>
          <span class="ol-preview-hint">{t("home.preview.loop")}</span>
          <UiSwitch modelValue={loop.value} size="small" onUpdate:modelValue={onToggleLoop} />
        </div>
      </div>
    )
  },
})
