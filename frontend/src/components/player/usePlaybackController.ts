import { onUnmounted, ref } from "vue"
import {
  mediaReportWatch,
  mediaUpdateFileState,
  mediaUpdateState,
  type MediaPlaybackLocation,
  type UserMediaFileState,
  type UserMediaState,
} from "~/api/media"
import { getToken } from "~/api/client"
import { resumeSeconds } from "~/utils/mediaResume"
import { createWatchTracker } from "~/utils/watchSession"

/** 进度写回间隔（秒）。太密会把 /media/items/{id}/state 打成心跳接口。 */
export const PLAYBACK_SAVE_INTERVAL = 10

export interface PlaybackMeta {
  itemId: number
  fileId: number
  title?: string
  path?: string
  libraryId?: number
  unitId?: string
  unitRevision?: number
}

export interface PlaybackFinished {
  meta: PlaybackMeta
  /** 整个文件播完（false = 中途换文件 / 关闭 / 卸载）。 */
  completed: boolean
  /** 结束时的播放位置（秒）。 */
  position: number
}

export interface PlaybackControllerOptions {
  /** 是否登录：游客不记观看会话与进度写回。 */
  loggedIn: () => boolean
  /** 条目级进度 / 已看写回成功后回调（详情页据此刷新 state 展示）。 */
  onState?: (itemId: number, state: UserMediaState | null) => void
  /** 一段播放结束（换文件 / 播完 / 关闭 / 卸载）时回调；只在确实存在会话时触发。 */
  onFinished?: (event: PlaybackFinished) => void
  onUnitState?: (state: UserMediaFileState) => void
  onUnitConflict?: () => void
}

/**
 * 媒体详情、播放列表和资源库视频预览共用的播放会话。
 *
 * 职责边界：
 * 1. 观看会话：起播 / 换文件开新会话，播完 / 关闭 / 卸载收尾（口径见 utils/watchSession）；
 * 2. 进度写回：10 秒节流写条目级 progress_seconds，暂停时强制立即写回；
 * 3. 元数据：片长、拖动计数，续播点由 {@link resumeFromLocation} 复用按文件续播规则；
 * 4. 重试：递增 reloadKey 通知播放器按当前档位重载（父组件先重签地址再调用 retry()）。
 *
 * 播放器只负责「现在第几秒」，写到哪个条目/文件、节流与空会话判断都在这里。
 */
export function usePlaybackController(options: PlaybackControllerOptions) {
  const currentSeconds = ref(0)
  const duration = ref(0)
  /** 递增触发播放器内部重新加载（父组件重签播放地址后调用 retry()）。 */
  const reloadKey = ref(0)
  const tracker = createWatchTracker(mediaReportWatch)

  let meta: PlaybackMeta | null = null
  let generation = 0
  let latest = 0
  let lastSavedSeconds = 0
  let lastSavedAt = 0
  type UnitSession={token:string;revision:number;blocked:boolean;pending:Promise<void>}
  const sessions=new Map<string,UnitSession>()
  let unitSession:UnitSession|undefined

  function submitUnit(current: PlaybackMeta, session: UnitSession, seconds:number, completed?:boolean, length?:number){
    session.pending=session.pending.then(async()=>{
      if(session.blocked||!session.token||getToken()!==session.token)return
      try{
        const response=await mediaUpdateFileState(current.fileId,{
          expected_unit_revision:session.revision,position_seconds:completed?0:Math.max(0,Math.floor(seconds)),
          duration_seconds:length && length>0?Math.floor(length):undefined,watched:completed?true:undefined,
        },current.libraryId)
        if(response.code!==200||response.data?.unit_id!==current.unitId||response.data.unit_revision==null){
          session.blocked=true;options.onUnitConflict?.();return
        }
        session.revision=response.data.unit_revision
        options.onUnitState?.(response.data)
      }catch{session.blocked=true;options.onUnitConflict?.()}
    })
  }

  function saveState(
    itemId: number,
    patch: { progress_seconds?: number; watched?: boolean },
    ticket: number,
  ) {
    void mediaUpdateState(itemId, patch).then((resp) => {
      if (ticket === generation && resp.code === 200 && resp.data) options.onState?.(itemId, resp.data)
    })
  }

  /**
   * 写入一次进度。`forced=false` 时走 10 秒节流（位置变化与墙钟都满 10 秒才写），
   * 暂停等显式事件传 `forced=true` 立即写回。
   */
  function persist(seconds: number, length = 0, forced = false) {
    if (!meta || (!tracker.active && !unitSession) || !options.loggedIn()) return
    latest = seconds
    if (!forced) {
      const moved = Math.abs(seconds - lastSavedSeconds) >= PLAYBACK_SAVE_INTERVAL
      if (!moved || Date.now() - lastSavedAt < PLAYBACK_SAVE_INTERVAL * 1000) return
    }
    lastSavedSeconds = seconds
    lastSavedAt = Date.now()
    if(meta.unitId && unitSession) submitUnit(meta,unitSession,seconds,undefined,length)
    else { tracker.beat(seconds,length);saveState(meta.itemId,{progress_seconds:Math.floor(seconds)},generation) }
  }

  /** 开一段新会话；上一段仍在进行时先自动收尾。 */
  function start(next: {
    itemId: number
    fileId: number
    startAt?: number
    title?: string
    path?: string
    libraryId?: number
    unitId?: string
    unitRevision?: number
  }) {
    finish(false)
    generation++
    meta = { itemId: next.itemId, fileId: next.fileId, title: next.title, path: next.path,libraryId:next.libraryId,unitId:next.unitId,unitRevision:next.unitRevision }
    const startAt = Math.max(0, next.startAt ?? 0)
    currentSeconds.value = startAt
    duration.value = 0
    latest = lastSavedSeconds = startAt
    lastSavedAt = 0
    if (options.loggedIn() && next.itemId > 0 && next.fileId > 0) {
      if(next.unitId){
        const token=getToken()??"",key=token+":"+next.unitId
        const prior=sessions.get(key),revision=next.unitRevision??0
        unitSession=prior && !prior.blocked && prior.revision>=revision ? prior : {token,revision,blocked:false,pending:Promise.resolve()}
        sessions.set(key,unitSession)
      }else tracker.start(next.itemId, next.fileId,startAt)
    }
  }

  /** 结束当前会话：未播完时补写最后位置；`completed` 表示文件播完。 */
  function finish(completed = false) {
    if (!meta) return
    const current = meta
    const currentUnit=unitSession;unitSession=undefined
    const wasActive = tracker.active || Boolean(currentUnit)
    const position = Math.max(0, Math.floor(latest))
    meta = null
    if (!wasActive) return
    if(currentUnit && current.unitId){
      if(options.loggedIn())submitUnit(current,currentUnit,position,completed,duration.value)
      return
    }
    tracker.end(latest, completed)
    if (!completed && position > 0 && options.loggedIn()) {
      saveState(current.itemId, { progress_seconds: position }, generation)
    }
    if (completed) latest = lastSavedSeconds = 0
    options.onFinished?.({ meta: current, completed, position })
  }

  /** 进度心跳（来自播放器 timeupdate）。 */
  function progress(seconds: number, length = 0) {
    currentSeconds.value = seconds
    if (length > 0) duration.value = length
    latest = seconds
    persist(seconds, length)
  }

  /** 片长已知（元数据到位）：尽早交给会话跟踪器当比例分母。 */
  function setDuration(length: number) {
    if (length > 0) duration.value = length
    if (options.loggedIn() && tracker.active) tracker.setDuration(length)
  }

  /** 用户拖了一次进度条：只计数，搭下一次心跳的车送出去。 */
  function seek() {
    if (options.loggedIn() && tracker.active) tracker.seek()
  }

  /** 暂停时立即写回当前位置（不等节流）。 */
  function pause(seconds: number) {
    currentSeconds.value = seconds
    latest = seconds
    persist(seconds, duration.value, true)
  }

  /** 文件播完。 */
  function complete() {
    finish(true)
  }

  /** 通知播放器重载当前源（父组件重签地址后调用）。 */
  function retry() {
    reloadKey.value += 1
  }

  function dispose() {
    generation++
    finish(false)
  }

  onUnmounted(dispose)

  return {
    currentSeconds,
    duration,
    reloadKey,
    start,
    finish,
    progress,
    setDuration,
    seek,
    pause,
    complete,
    retry,
    dispose,
  }
}

/**
 * 定位结果 → 续播秒数。
 *
 * 复用与媒体详情页相同的按文件续播规则：有文件级状态用文件状态（已看则从头）；
 * 没有文件级状态时只有第一个文件继承条目级存量进度。
 */
export function resumeFromLocation(
  location: MediaPlaybackLocation | null | undefined,
  rows?: UserMediaFileState[],
): number {
  if (!location || !location.item_id || !location.file_id) return 0
  const states: Record<
    number,
    { watched: boolean; position_seconds: number; last_played_at?: string | null }
  > = {}
  for (const row of rows ?? location.file_states ?? []) states[row.file_id] = row
  return resumeSeconds(location.file_id, location.first_file, states, location.progress_seconds ?? 0)
}
