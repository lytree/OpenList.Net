import { reactive, watch } from "vue"
import type { DanmakuSettings } from "./types"

/**
 * 弹幕偏好：模块级单例 + localStorage 持久化。
 *
 * 为什么不做成 props：同一时刻页面上只有一套弹幕观感，媒体详情页与文件预览
 * 应该共用同一份设置（在详情页调小了字号，回文件预览不该又变大）。做成单例
 * 比给两个播放器各传一份 props 更省事，也不会出现两份状态打架。
 *
 * 键名与 `preview_video_auto_next` / `video_autoplay` 一样用 snake_case 平铺存。
 */
const STORAGE_KEY = "player_danmaku"

export const DEFAULT_DANMAKU_SETTINGS: DanmakuSettings = {
  enabled: true,
  opacity: 0.9,
  scale: 1,
  speed: 1,
  area: 1,
  blocked: [],
}

function clamp(value: number, min: number, max: number, fallback: number): number {
  if (!Number.isFinite(value)) return fallback
  return Math.min(max, Math.max(min, value))
}

/** 读 localStorage；坏数据一律回落到默认值，不让一条脏记录把弹幕永久关掉。 */
function load(): DanmakuSettings {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    if (!raw) return { ...DEFAULT_DANMAKU_SETTINGS }
    const parsed = JSON.parse(raw) as Partial<DanmakuSettings>
    return {
      enabled: parsed.enabled !== false,
      opacity: clamp(Number(parsed.opacity), 0.1, 1, DEFAULT_DANMAKU_SETTINGS.opacity),
      scale: clamp(Number(parsed.scale), 0.6, 1.6, DEFAULT_DANMAKU_SETTINGS.scale),
      speed: clamp(Number(parsed.speed), 0.5, 2, DEFAULT_DANMAKU_SETTINGS.speed),
      area: clamp(Number(parsed.area), 0.25, 1, DEFAULT_DANMAKU_SETTINGS.area),
      blocked: Array.isArray(parsed.blocked)
        ? parsed.blocked.filter((word): word is string => typeof word === "string").slice(0, 100)
        : [],
    }
  } catch {
    return { ...DEFAULT_DANMAKU_SETTINGS }
  }
}

export const danmakuSettings = reactive<DanmakuSettings>(load())

// 单例只在模块加载时建一次，所以这个 watch 的生命周期就是页面生命周期。
watch(
  danmakuSettings,
  (value) => {
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(value))
    } catch {
      // 隐私模式下 localStorage 可能直接抛错，观感设置存不下不影响播放
    }
  },
  { deep: true },
)

/** 恢复默认（设置面板里的「重置」）。 */
export function resetDanmakuSettings(): void {
  Object.assign(danmakuSettings, DEFAULT_DANMAKU_SETTINGS, {
    blocked: [...DEFAULT_DANMAKU_SETTINGS.blocked],
  })
}
