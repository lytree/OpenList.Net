import { defineComponent, ref, type PropType } from "vue"
import { t } from "~/i18n"
import {
  mediaDanmakuRawUrl,
  mediaFetchBiliDanmaku,
  mediaSaveBiliDanmaku,
} from "~/api/media"
import { parseDanmaku } from "./danmaku/parse"
import {
  DANMAKU_PRESETS,
  activeDanmakuPreset,
  applyDanmakuPreset,
  danmakuSettings,
  resetDanmakuSettings,
} from "./danmaku/settings"
import type { DanmakuItem } from "./danmaku/types"

/**
 * 弹幕设置 + 在线拉取面板（盖在播放器画面右上角）。
 *
 * 弹幕收藏偏好仍是模块级单例（`danmakuSettings`）；在线拉取结果通过 `update:online`
 * 交回舞台与本地弹幕合并渲染，落盘后发 `danmakuSaved` 让父组件重读本地清单。
 */
export default defineComponent({
  name: "DanmakuPanel",
  props: {
    open: { type: Boolean, default: false },
    readOnly: Boolean,
    itemId: { type: Number, default: 0 },
    filePath: { type: String, default: "" },
    /** 合并后实际渲染的弹幕条数（仅展示）。 */
    itemCount: { type: Number, default: 0 },
    /** 关闭面板。 */
    onClose: { type: Function as PropType<() => void>, default: undefined },
    /** 在线拉取 / 清空后回写弹幕清单。 */
    onOnline: { type: Function as PropType<(items: DanmakuItem[]) => void>, default: undefined },
    /** 弹幕落盘后通知父组件重读本地弹幕。 */
    onSaved: { type: Function as PropType<(path: string) => void>, default: undefined },
  },
  setup(props) {
    const pullInput = ref("")
    const pullBusy = ref(false)
    const pullMessage = ref("")
    const pullError = ref("")

    async function pullOnline(save: boolean) {
      const input = pullInput.value.trim()
      if (props.readOnly || !input || pullBusy.value) return
      if (save && props.itemId <= 0) {
        pullError.value = t("global.danmaku_need_media")
        return
      }

      pullBusy.value = true
      pullError.value = ""
      pullMessage.value = ""
      try {
        let items: DanmakuItem[]
        if (save) {
          const saved = await mediaSaveBiliDanmaku(props.itemId, input, 1, props.filePath)
          if (saved.code !== 200 || !saved.data) {
            throw new Error(saved.message || t("global.danmaku_pull_failed"))
          }
          // 服务端已落盘，沿同一条读取路径取回文本 —— 「刚存的」与「下次自动读的」完全一致
          const raw = await fetch(mediaDanmakuRawUrl(props.itemId, saved.data))
          if (!raw.ok) throw new Error(t("global.danmaku_pull_failed"))
          items = parseDanmaku(await raw.text())
          props.onOnline?.(items)
          pullMessage.value = t("global.danmaku_saved")
          props.onSaved?.(saved.data)
        } else {
          const resp = await mediaFetchBiliDanmaku(input, 1)
          if (resp.code !== 200 || typeof resp.data !== "string") {
            throw new Error(resp.message || t("global.danmaku_pull_failed"))
          }
          items = parseDanmaku(resp.data)
          props.onOnline?.(items)
        }

        if (items.length === 0) {
          pullError.value = t("global.danmaku_empty")
          return
        }
        // 拉到东西就打开弹幕，省得用户还要再点一次「弹」
        danmakuSettings.enabled = true
        if (!save) {
          pullMessage.value = t("global.danmaku_pulled", { count: items.length })
          props.onClose?.()
        }
      } catch (error) {
        pullError.value = error instanceof Error ? error.message : t("global.danmaku_pull_failed")
      } finally {
        pullBusy.value = false
      }
    }

    function clearOnline() {
      if (props.readOnly) return
      props.onOnline?.([])
      pullMessage.value = ""
      pullError.value = ""
    }

    return () => {
      if (!props.open) return null
      // Published tracks expose only playback-local controls. A short panel
      // also keeps the close and toggle controls usable in a phone playlist.
      if (props.readOnly) return (
        <div class="ol-danmaku-panel ol-danmaku-panel-readonly" role="dialog" aria-label={t("global.danmaku_settings")}>
          <div class="ol-danmaku-panel-head">
            <span>{t("global.danmaku_settings")}</span>
            <button type="button" class="ol-danmaku-close" aria-label={t("media.settings_close")} onClick={() => props.onClose?.()}>×</button>
          </div>
          <label class="ol-danmaku-row">
            <span>{t("global.danmaku_enabled")}</span>
            <input type="checkbox" checked={danmakuSettings.enabled} onChange={e => { danmakuSettings.enabled = (e.target as HTMLInputElement).checked }} />
            <small class="ol-danmaku-count">{t("global.danmaku_count", {count:props.itemCount})}</small>
          </label>
        </div>
      )
      return (
        <div class="ol-danmaku-panel">
          <div class="ol-danmaku-panel-head">
            <span>{t("global.danmaku_settings")}</span>
            <button type="button" class="ol-danmaku-close" onClick={() => props.onClose?.()}>
              ×
            </button>
          </div>

          <div class="ol-danmaku-presets">
            {DANMAKU_PRESETS.map((preset) => (
              <button
                key={preset.id}
                type="button"
                aria-pressed={activeDanmakuPreset() === preset.id}
                onClick={() => applyDanmakuPreset(preset.id)}
              >
                {t(preset.labelKey)}
              </button>
            ))}
          </div>

          <label class="ol-danmaku-row">
            <span>{t("global.danmaku_opacity")}</span>
            <input
              type="range"
              min="0.1"
              max="1"
              step="0.05"
              value={danmakuSettings.opacity}
              onInput={(event: Event) =>
                (danmakuSettings.opacity = Number((event.target as HTMLInputElement).value))
              }
            />
          </label>
          <label class="ol-danmaku-row">
            <span>{t("global.danmaku_scale")}</span>
            <input
              type="range"
              min="0.6"
              max="1.6"
              step="0.05"
              value={danmakuSettings.scale}
              onInput={(event: Event) =>
                (danmakuSettings.scale = Number((event.target as HTMLInputElement).value))
              }
            />
          </label>
          <label class="ol-danmaku-row">
            <span>{t("global.danmaku_speed")}</span>
            <input
              type="range"
              min="0.5"
              max="2"
              step="0.1"
              value={danmakuSettings.speed}
              onInput={(event: Event) =>
                (danmakuSettings.speed = Number((event.target as HTMLInputElement).value))
              }
            />
          </label>
          <label class="ol-danmaku-row">
            <span>{t("global.danmaku_area")}</span>
            <input
              type="range"
              min="0.25"
              max="1"
              step="0.25"
              value={danmakuSettings.area}
              onInput={(event: Event) =>
                (danmakuSettings.area = Number((event.target as HTMLInputElement).value))
              }
            />
          </label>
          <label class="ol-danmaku-row">
            <span>{t("global.danmaku_density")}</span>
            <input
              type="range"
              min="0.2"
              max="1"
              step="0.1"
              value={danmakuSettings.density}
              onInput={(event: Event) =>
                (danmakuSettings.density = Number((event.target as HTMLInputElement).value))
              }
            />
          </label>
          <label class="ol-danmaku-row">
            <span>{t("global.danmaku_blocked")}</span>
            <input
              type="text"
              placeholder={t("global.danmaku_blocked_hint")}
              value={danmakuSettings.blocked.join(" ")}
              onChange={(event: Event) =>
                (danmakuSettings.blocked = (event.target as HTMLInputElement).value
                  .split(/\s+/)
                  .filter(Boolean))
              }
            />
          </label>

          <div class="ol-danmaku-online">
            <div class="ol-danmaku-online-title">{t("global.danmaku_online")}</div>
            <input
              type="text"
              placeholder={t("global.danmaku_online_hint")}
              value={pullInput.value}
              onInput={(event: Event) => (pullInput.value = (event.target as HTMLInputElement).value)}
            />
            <div class="ol-danmaku-actions">
              <button type="button" disabled={pullBusy.value} onClick={() => void pullOnline(false)}>
                {t("global.danmaku_pull_once")}
              </button>
              <button
                type="button"
                class="is-primary"
                disabled={pullBusy.value || props.itemId <= 0}
                onClick={() => void pullOnline(true)}
              >
                {t("global.danmaku_pull_save")}
              </button>
              <button type="button" class="is-ghost" onClick={clearOnline}>
                {t("global.danmaku_clear")}
              </button>
            </div>
            {pullError.value ? <div class="ol-danmaku-feedback is-error">{pullError.value}</div> : null}
            {pullMessage.value ? <div class="ol-danmaku-feedback">{pullMessage.value}</div> : null}
            <div class="ol-danmaku-tip">
              {props.itemId > 0 ? t("global.danmaku_save_hint") : t("global.danmaku_need_media")}
            </div>
          </div>

          <div class="ol-danmaku-panel-foot">
            <span class="ol-danmaku-count">
              {t("global.danmaku_count", { count: props.itemCount })}
            </span>
            <button type="button" class="is-ghost" onClick={resetDanmakuSettings}>
              {t("global.danmaku_reset")}
            </button>
          </div>
        </div>
      )
    }
  },
})
