import { http } from "./client"
import type { PResp, TaskInfo } from "./types"

/**
 * 任务 API（`/api/task/...`）。
 *
 * 路由形态与 admin 组不同：类型放在 URL 路径里（`/task/{type}/{done}`），
 * 且 `/api/task` 只需登录、不限管理员 —— 管理员用 `/api/admin/task` 别名走同一套实现
 * （见 `TaskEndpoints.MapTaskRoutes`）。这里统一用 `/task`，普通用户也能看自己的任务。
 *
 * `{type}` 必须用 snake_case 别名（后端 `TypeAliases` 显式映射），不能传 C# 枚举名。
 */

export interface OfflineDetail {
  parentId: string
  externalId?: string
  downloadState?: number
  transferId?: string
  transferState?: number
  dest: string
  files: { path: string; stage: string }[]
  candidates: { id: number; subscriptionId: number; state: string }[]
}

export const offlineDetail = (tid: string): PResp<OfflineDetail> =>
  http.get<OfflineDetail>("/task/offline_detail", { params: { tid } })

export const TASK_TYPES = [
  "copy",
  "move",
  "upload",
  "transfer",
  "download",
  "decompress",
  "decompress_upload",
  "offline_download",
  "offline_download_transfer",
  "aria2_down",
  "aria2_transfer",
  "qbit_down",
  "qbit_transfer",
  "transmission_down",
  "transmission_transfer",
  "thunder_down",
  "thunder_transfer",
  "115_down",
  "115_transfer",
  "pikpak_down",
  "pikpak_transfer",
  "plugin_download",
] as const

export type TaskTypeKey = (typeof TASK_TYPES)[number]

/** `done` 只接受后端约定的两个字面量。 */
export type TaskListState = "done" | "undone"

/** `GET /task/{type}/{done}` → Resp<TaskInfo[]>（注意是裸数组，不是分页信封）。 */
export const listTasks = (type: TaskTypeKey, state: TaskListState): PResp<TaskInfo[]> =>
  http.get<TaskInfo[]>(`/task/${type}/${state}`)

/** 单条动作：cancel / delete / retry（`?tid=`）。 */
export type SingleTaskAction = "cancel" | "delete" | "retry"

export const taskAction = (
  type: TaskTypeKey,
  action: SingleTaskAction,
  tid: string,
): PResp<Record<string, never>> =>
  http.post<Record<string, never>>(`/task/${type}/${action}`, undefined, { params: { tid } })

/** 整类动作：clear_done / clear_succeeded / retry_failed。 */
export type BulkTaskAction = "clear_done" | "clear_succeeded" | "retry_failed"

export const taskBulkAction = (
  type: TaskTypeKey,
  action: BulkTaskAction,
): PResp<Record<string, never>> => http.post<Record<string, never>>(`/task/${type}/${action}`)

/** 批量动作：cancel_some / delete_some / retry_some（body 为 tid 数组）。 */
export type BatchTaskAction = "cancel_some" | "delete_some" | "retry_some"

export const taskBatchAction = (
  type: TaskTypeKey,
  action: BatchTaskAction,
  tids: string[],
): PResp<Record<string, string>> =>
  http.post<Record<string, string>>(`/task/${type}/${action}`, tids)

export interface TaskOverview {
  counts: { type: TaskTypeKey; running: number; failed: number; pending: number }[]
  recent: { type: TaskTypeKey; name: string; state: number; recovery: number }[]
}

export const taskOverview = (): PResp<TaskOverview> =>
  http.get<TaskOverview>("/task/overview") as PResp<TaskOverview>

/** One group of tasks awaiting manual confirmation (restart reconciliation), grouped by type. */
export interface PendingTaskGroup {
  type: TaskTypeKey
  tasks: TaskInfo[]
}

/** `GET /task/pending` — needs-confirmation tasks across every type, filtered by ownership. */
export const taskPending = (): PResp<PendingTaskGroup[]> =>
  http.get<PendingTaskGroup[]>("/task/pending") as PResp<PendingTaskGroup[]>

/** Capability declaration of one task type (E1). */
export interface TaskCapability {
  type: string
  pause: boolean
  resume: boolean
  cancel: boolean
  retry: boolean
  reconcile: "none" | "auto" | "confirm"
}

export const taskCapabilities = (): PResp<TaskCapability[]> =>
  http.get<TaskCapability[]>("/task/capabilities")

/** Manual decision for a task awaiting confirmation after restart reconciliation. */
export type TaskConfirmDecision = "complete" | "retry" | "delete_source"

export const taskConfirm = (
  type: TaskTypeKey,
  tid: string,
  decision: TaskConfirmDecision,
): PResp<TaskInfo> =>
  http.post<TaskInfo>(`/task/${type}/confirm`, undefined, { params: { tid, decision } })

export const taskRecheck = (type: TaskTypeKey, tid: string): PResp<TaskInfo> =>
  http.post<TaskInfo>(`/task/${type}/recheck`, undefined, { params: { tid } })

export interface PluginDownloadCandidateReceipt {
  taskId: string
  candidates: { artifact: { relativePath: string; size: number; sha256: string }; verified: boolean }[]
}
export const pluginDownloadAvailable = (): PResp<boolean> => http.get<boolean>("/task/plugin_download/availability")
export const pluginDownloadSubmit = (source: string): PResp<{ taskId: string; operationId: string }> =>
  http.post("/task/plugin_download/submit", { source })
export const pluginDownloadCandidate = (tid: string): PResp<PluginDownloadCandidateReceipt> =>
  http.get("/task/plugin_download/candidate", { params: { tid } })
export type PluginDispatchKind = "notification" | "event"
export interface PluginBusinessDispatchReview {
  taskId: string
  completionId: string
  candidateDigest: string
  count: number
  occurredAt: string
  retryPolicyEpoch?: string | null
  target: { kind: PluginDispatchKind; pluginId: string; providerId: string; version: string; instanceId: string; configurationRevision: number }
}
export interface PluginBusinessDispatchResult {
  state: "Completed" | "Unknown" | "RetryLater" | "AttemptsExhausted"
  attempts: number
  nextAttemptAt?: string | null
  proposalCount: number
}
export const pluginBusinessDispatchAvailability = (tid: string): PResp<{notification:boolean;event:boolean;reviewEventRecorded?:boolean}> =>
  http.get("/task/plugin_download/dispatch-availability",{params:{tid}})
export const pluginBusinessDispatchPreview = (tid: string,kind: PluginDispatchKind): PResp<PluginBusinessDispatchReview> =>
  http.get("/task/plugin_download/dispatch-preview",{params:{tid,kind}})
export const pluginBusinessDispatchConfirm = (review: PluginBusinessDispatchReview): PResp<PluginBusinessDispatchResult> =>
  http.post("/task/plugin_download/dispatch-confirm",{review})
