import { onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { mediaGetFileBookmarks, mediaSaveFileBookmarks } from "~/api/media"
import { t } from "~/i18n"
import {
  SUBTITLE_BACKGROUNDS,
  SUBTITLE_FONTS,
  parseSubtitleBackground,
  parseSubtitleFont,
  type SubtitleBackground,
  type SubtitleFont,
} from "./subtitleStyle"

const MAX_AUDIO_DELAY = 3

function clampDelay(value: number): number {
  return Number.isFinite(value) ? Math.min(MAX_AUDIO_DELAY, Math.max(0, value)) : 0
}

export function usePlaybackTools(video: () => HTMLVideoElement | null, identity: () => string,
  tracks: () => TextTrack[], finish: () => void, fileId: () => number = () => 0,
  diagnostics?: () => string[], persistLocal: () => boolean = () => true) {
  const open = ref(false)
  const gestures = ref(localStorage.getItem("player.gestures") !== "off")
  const blocked = ref(localStorage.getItem("player.blocked") || "")
  const mirror = ref(false)
  const fit = ref("contain")
  const second = ref(-1)
  const offset = ref(0)
  const font = ref(Number(localStorage.getItem("player.font")) || 20)
  const subtitleFont = ref<SubtitleFont>(parseSubtitleFont(localStorage.getItem("player.subtitle_font")))
  const subtitleBg = ref<SubtitleBackground>(parseSubtitleBackground(localStorage.getItem("player.subtitle_bg")))
  const audioDelay = ref(clampDelay(Number(localStorage.getItem("player.audio_delay")) || 0))
  const stats = ref("")
  const jump = ref(0)
  const loop = ref(false)
  const a = ref(-1)
  const b = ref(-1)
  const marks = ref<number[]>([])
  const intro = ref(0)
  const outro = ref(0)
  let skipped = false
  let markVersion = 0
  let marksToken = 0
  let saveBusy = false
  let saveQueued = false
  let dirty = false
  const original = new WeakMap<TextTrackCue, [number, number]>()
  const key = () => "player.marks." + identity()
  function saveLocal() {
    if (persistLocal()) localStorage.setItem(key(), JSON.stringify({ marks: marks.value, intro: intro.value, outro: outro.value }))
  }
  /** 登录用户且有媒体文件 id 时，书签/片头片尾存服务端；游客或读取失败仍用本地。 */
  async function loadRemote() {
    const id = fileId()
    if (id <= 0 || !getToken()) return
    const token = marksToken
    const resp = await mediaGetFileBookmarks(id)
    if (token !== marksToken || id !== fileId() || dirty) return
    if (resp.code !== 200 || !resp.data) return
    markVersion = Number(resp.data.version) || 0
    const remote = resp.data
    const hasRemote = markVersion > 0 || (remote.marks?.length ?? 0) > 0 || remote.intro > 0 || remote.outro > 0
    if (!hasRemote) return
    marks.value = Array.isArray(remote.marks) ? remote.marks.filter(Number.isFinite) : []
    intro.value = Math.max(0, Number(remote.intro) || 0)
    outro.value = Math.max(0, Number(remote.outro) || 0)
    saveLocal()
  }
  async function flushSave(id: number) {
    saveBusy = true
    try {
      let conflicts = 0
      while (id === fileId()) {
        saveQueued = false
        const resp = await mediaSaveFileBookmarks(id, {
          marks: marks.value.slice(),
          intro: intro.value,
          outro: outro.value,
          version: markVersion,
        })
        if (resp.code === 200) {
          markVersion = Number(resp.data) || markVersion
        } else if (resp.code === 409 && conflicts < 1) {
          conflicts++
          const fresh = await mediaGetFileBookmarks(id)
          if (fresh.code === 200 && fresh.data) markVersion = Number(fresh.data.version) || markVersion
          else break
          continue
        } else break
        if (!saveQueued) break
      }
    } finally {
      saveBusy = false
    }
  }
  function save() {
    dirty = true
    saveLocal()
    const id = fileId()
    if (id <= 0 || !getToken()) return
    if (saveBusy) { saveQueued = true; return }
    void flushSave(id)
  }
  watch(identity, () => {
    marksToken++
    markVersion = 0
    dirty = false
    a.value = b.value = second.value = -1
    offset.value = jump.value = 0
    skipped = loop.value = false
    marks.value = []
    intro.value = outro.value = 0
    try {
      const data = JSON.parse(persistLocal() ? localStorage.getItem(key()) || "{}" : "{}")
      if (Array.isArray(data.marks)) marks.value = data.marks.filter(Number.isFinite)
      intro.value = Math.max(0, Number(data.intro) || 0)
      outro.value = Math.max(0, Number(data.outro) || 0)
    } catch { /* Ignore a malformed local preference. */ }
    void loadRemote()
  }, { immediate: true })
  function seek(seconds: number) {
    const v = video()
    if (v && Number.isFinite(v.duration)) v.currentTime = Math.min(v.duration, Math.max(0, seconds))
  }
  function syncCues() {
    for (const track of tracks()) {
      if (!track.cues || track.mode === "disabled") continue
      for (const cue of Array.from(track.cues)) {
        const times = original.get(cue) ?? [cue.startTime, cue.endTime] as [number, number]
        original.set(cue, times)
        cue.startTime = Math.max(0, times[0] + offset.value)
        cue.endTime = Math.max(0.01, times[1] + offset.value)
      }
    }
  }
  watch(offset, syncCues)
  watch(second, (index, previous) => {
    const all = tracks()
    const old = all[previous]
    if (old) old.mode = "disabled"
    const current = all[index]
    if (current) current.mode = "showing"
  })
  /**
   * 音画同步：把声音经 Web Audio 延迟节点再送到输出（0–3 秒）。
   *
   * 只有用户真的调过延迟才建立音频图：`createMediaElementSource` 会把该 video 永久改道，
   * 且跨域直链在没有 CORS 时会被静音，所以非同源地址直接放弃（保持原声）。
   */
  let audioGraph: { ctx: AudioContext; delay: DelayNode } | null = null
  let resumeAudio: (() => void) | null = null
  function applyAudioDelay(seconds: number) {
    const v = video()
    if (!v) return
    if (seconds <= 0 && !audioGraph) return
    try {
      if (!audioGraph) {
        const current = v.currentSrc || v.src || ""
        if (current) {
          try {
            if (new URL(current, location.href).origin !== location.origin) return
          } catch { /* 相对地址解析失败时按同源处理 */ }
        }
        const ctor = window.AudioContext
          || (window as unknown as { webkitAudioContext?: typeof AudioContext }).webkitAudioContext
        if (!ctor) return
        const ctx = new ctor()
        const source = ctx.createMediaElementSource(v)
        const delay = ctx.createDelay(MAX_AUDIO_DELAY + 0.5)
        source.connect(delay)
        delay.connect(ctx.destination)
        audioGraph = { ctx, delay }
        resumeAudio = () => { if (audioGraph?.ctx.state === "suspended") void audioGraph.ctx.resume() }
        v.addEventListener("play", resumeAudio)
      }
      audioGraph.delay.delayTime.value = clampDelay(seconds)
      if (audioGraph.ctx.state === "suspended") void audioGraph.ctx.resume()
    } catch {
      audioGraph = null
    }
  }
  if (audioDelay.value > 0) applyAudioDelay(audioDelay.value)

  function tick() {
    const v = video()
    if (!v || !Number.isFinite(v.duration)) return
    if (!skipped && v.currentTime < 1 && intro.value > 0 && intro.value < v.duration) seek(intro.value)
    skipped = true
    if (a.value >= 0 && b.value > a.value && v.currentTime >= b.value) seek(a.value)
    if (outro.value > 0 && outro.value < v.duration && v.currentTime >= v.duration - outro.value && !v.paused) {
      v.pause()
      finish()
    }
    if (open.value) {
      const frames = v.getVideoPlaybackQuality?.()
      const buffer = v.buffered.length ? Math.max(0, v.buffered.end(v.buffered.length - 1) - v.currentTime) : 0
      const lines = [
        v.videoWidth + "×" + v.videoHeight + " · Buffer " + buffer.toFixed(1) + "s · Dropped " + (frames?.droppedVideoFrames ?? "—"),
      ]
      if (diagnostics) lines.push(...diagnostics().filter(Boolean))
      stats.value = lines.join("\n")
    }
  }

  let touch: { x: number; y: number; start: number; speed: number; held: boolean; moved: boolean } | undefined
  let timer = 0
  let lastTap = 0
  let ignoreUntil = 0
  function down(e: PointerEvent) {
    const v = video()
    if (!gestures.value || e.pointerType !== "touch" || !e.isPrimary || !v) return
    touch = { x: e.clientX, y: e.clientY, start: v.currentTime, speed: v.playbackRate, held: false, moved: false }
    window.clearTimeout(timer)
    timer = window.setTimeout(() => {
      if (touch && !v.paused) { touch.held = true; v.playbackRate = 2 }
    }, 450)
  }
  function move(e: PointerEvent) {
    if (!touch || !e.isPrimary || touch.held) return
    const dx = e.clientX - touch.x
    const dy = e.clientY - touch.y
    if (Math.abs(dx) + Math.abs(dy) < 12) return
    window.clearTimeout(timer)
    if (Math.abs(dy) > Math.abs(dx)) { touch = undefined; return }
    touch.moved = true
  }
  function up(e: PointerEvent) {
    if (!touch || !e.isPrimary) return
    const v = video()
    window.clearTimeout(timer)
    if (touch.held && v) v.playbackRate = touch.speed
    if (touch.held || touch.moved) {
      ignoreUntil = Date.now() + 450
      if (touch.moved && e.type !== "pointercancel") seek(touch.start + (e.clientX - touch.x) / 4)
    } else if (v && e.type !== "pointercancel") {
      if (Date.now() - lastTap < 280) {
        const r = v.getBoundingClientRect()
        seek(v.currentTime + (e.clientX < r.left + r.width / 2 ? -10 : 10))
        ignoreUntil = Date.now() + 450
        lastTap = 0
      } else lastTap = Date.now()
    }
    touch = undefined
  }
  onBeforeUnmount(() => {
    window.clearTimeout(timer)
    if (resumeAudio) video()?.removeEventListener("play", resumeAudio)
    if (audioGraph) {
      void audioGraph.ctx.close().catch(() => undefined)
      audioGraph = null
    }
  })
  const sections = ["tools_picture", "tools_playback", "tools_tracks"] as const
  const section = ref<typeof sections[number]>("tools_picture")
  const closeButton = ref<HTMLButtonElement>()
  watch(open, visible => {
    if (visible) closeButton.value?.focus({ preventScroll: true })
  }, { flush: "post" })
  const render = (close: () => void) => open.value && <div class="ol-play-tools"
    onClick={e => { e.stopPropagation(); if (e.target === e.currentTarget) close() }}
    onDblclick={e => e.stopPropagation()}>
    <div class="ol-tool-sheet" role="dialog" aria-label={t("media.tools_title")}>
      <header>
        <strong>{t("media.tools_title")}</strong>
        <button ref={closeButton} aria-label={t("media.settings_close")} onClick={close}>×</button>
      </header>
      <div class="ol-tool-sections">
        {sections.map(key => <button key={key} aria-pressed={section.value === key}
          onClick={() => section.value = key}>{t("media." + key)}</button>)}
      </div>
      {section.value === "tools_picture" && <div key="picture" class="ol-tool-group">
        <div class="ol-tool-row">
          {(["contain", "fill", "cover"] as const).map((mode, i) => <button aria-pressed={fit.value === mode} onClick={() => fit.value = mode}>
            {t(["media.tools_fit", "media.tools_fill", "media.tools_crop"][i]!)}</button>)}
          <button aria-pressed={mirror.value} onClick={() => mirror.value = !mirror.value}>{t("media.tools_mirror")}</button>
        </div>
        <label>{t("media.tools_gesture")} <input type="checkbox" checked={gestures.value} onChange={() => {
          gestures.value = !gestures.value
          localStorage.setItem("player.gestures", gestures.value ? "on" : "off")
        }} /></label>
        <input aria-label={t("media.tools_words")} placeholder={t("media.tools_words")} value={blocked.value} onInput={e => {
          blocked.value = (e.target as HTMLInputElement).value
          localStorage.setItem("player.blocked", blocked.value)
        }} />
        {stats.value && <details><summary>{t("media.playback_info")}</summary><small>{stats.value}</small></details>}
      </div>}
      {section.value === "tools_playback" && <div key="playback" class="ol-tool-group">
        <label>{t("media.tools_loop")} <input type="checkbox" checked={loop.value} onChange={() => {
          const v = video()
          if (v) v.loop = loop.value = !loop.value
        }} /></label>
        <label>{t("media.tools_seek")} <input type="number" min="0" value={jump.value} onChange={e => {
          jump.value = Math.max(0, Number((e.target as HTMLInputElement).value))
          seek(jump.value)
        }} /></label>
        <div class="ol-tool-row">
          <button onClick={() => { a.value = video()?.currentTime ?? 0; b.value = -1 }}>A {a.value >= 0 ? a.value.toFixed(1) : ""}</button>
          <button disabled={a.value < 0} onClick={() => b.value = video()?.currentTime ?? 0}>B {b.value >= 0 ? b.value.toFixed(1) : ""}</button>
          <button aria-label={t("media.tools_clear_ab")} disabled={a.value < 0} onClick={() => a.value = b.value = -1}>×</button>
          <button onClick={() => {
            const n = Math.floor(video()?.currentTime ?? 0)
            if (!marks.value.includes(n)) { marks.value.push(n); save() }
          }}>+ {t("media.tools_mark")}</button>
        </div>
        {marks.value.length > 0 && <div class="ol-tool-row">{marks.value.map((n, i) => <span key={n}><button onClick={() => seek(n)}>{n}s</button>
          <button aria-label={t("media.tools_remove_mark") + " " + n + "s"} onClick={() => { marks.value.splice(i, 1); save() }}>×</button></span>)}</div>}
        <label>{t("media.tools_intro")} <input type="number" min="0" value={intro.value} onChange={e => { intro.value = Number((e.target as HTMLInputElement).value); save() }} /></label>
        <label>{t("media.tools_outro")} <input type="number" min="0" value={outro.value} onChange={e => { outro.value = Number((e.target as HTMLInputElement).value); save() }} /></label>
      </div>}
      {section.value === "tools_tracks" && <div key="tracks" class="ol-tool-group">
        <label>{t("media.tools_offset")} <input type="number" step="0.1" value={offset.value} onChange={e => offset.value = Number((e.target as HTMLInputElement).value)} /></label>
        <label>{t("media.tools_font")} <input type="range" min="12" max="48" value={font.value} onInput={e => {
          font.value = Number((e.target as HTMLInputElement).value)
          localStorage.setItem("player.font", String(font.value))
        }} /><small>{font.value}px</small></label>
        <label>{t("media.tools_subtitle_font")} <select value={subtitleFont.value} onChange={e => {
          subtitleFont.value = (e.target as HTMLSelectElement).value as SubtitleFont
          localStorage.setItem("player.subtitle_font", subtitleFont.value)
        }}>
          {SUBTITLE_FONTS.map(id => <option value={id}>{t("media.subtitle_font_" + id)}</option>)}
        </select></label>
        <label>{t("media.tools_subtitle_bg")} <select value={subtitleBg.value} onChange={e => {
          subtitleBg.value = (e.target as HTMLSelectElement).value as SubtitleBackground
          localStorage.setItem("player.subtitle_bg", subtitleBg.value)
        }}>
          {SUBTITLE_BACKGROUNDS.map(id => <option value={id}>{t("media.subtitle_bg_" + id)}</option>)}
        </select></label>
        <label title={t("media.tools_audio_delay_hint")}>{t("media.tools_audio_delay")}
          <input type="range" min="0" max={MAX_AUDIO_DELAY} step="0.1" value={audioDelay.value} onInput={e => {
            audioDelay.value = clampDelay(Number((e.target as HTMLInputElement).value))
            localStorage.setItem("player.audio_delay", String(audioDelay.value))
            applyAudioDelay(audioDelay.value)
          }} /> <small>{audioDelay.value.toFixed(1)}s</small></label>
        {tracks().length > 1 && <label>{t("media.tools_second")} <select value={second.value} onChange={e => second.value = Number((e.target as HTMLSelectElement).value)}>
          <option value="-1">—</option>{tracks().map((track, i) => <option value={i}>{track.label}</option>)}
        </select></label>}
      </div>}
    </div>
  </div>
  return {
    tick, down, move, up, blocked, render, open, gestures, mirror, fit, font,
    subtitleFont, subtitleBg, audioDelay, syncCues, suppress: () => Date.now() < ignoreUntil,
  }
}
