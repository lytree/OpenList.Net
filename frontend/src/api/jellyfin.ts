import { http } from "./client"
import type { Resp } from "./types"

/**
 * Jellyfin 兼容层管理 API（`/api/admin/jellyfin/*`，0.9.3）。
 *
 * 端点始终要求管理员，且不受 `OPENLIST_JELLYFIN` 开关影响 —— 关闭时仍能查看地址、
 * 限制与验证记录，用于回退后复核。字段由后端统一 camelCase 序列化。
 */

export interface JellyfinCompatStatus {
  /** 本进程启动时是否挂载了 `/jellyfin` 路由。 */
  enabled: boolean
  /** 是否仍属实验性兼容层（0.9.3 恒为 true：缺真机全流程验证）。 */
  experimental: boolean
  /** 挂载前缀，固定 `/jellyfin`。 */
  path: string
  /** 管理台展示的服务地址（当前请求源站 + `/jellyfin`）。 */
  baseUrl: string
  version: string
  commit: string
  /** 当前有效的设备令牌会话数。 */
  sessionCount: number
  /** 已留档的客户端验证记录数。 */
  clientCount: number
}

export interface JellyfinClientRecord {
  id: number
  client: string
  version: string
  platform: string
  device: string
  sample: string
  serverCommit: string
  /** `passed`（全流程通过，列为已验证）/ `partial` / `failed`。 */
  result: string
  /** 逐项结果（每行一项）。 */
  steps: string
  notes: string | null
  verifiedAt: string | null
  createdAt: string
  updatedAt: string
}

export interface JellyfinClientInput {
  client: string
  version: string
  platform: string
  device: string
  sample: string
  serverCommit: string
  result: string
  steps: string
  notes: string
}

export interface JellyfinRequestEntry {
  time: string
  method: string
  /** 已脱敏路径：只有路径，不含 query / 令牌 / 请求头。 */
  path: string
  status: number
  durationMs: number
  failed: boolean
}

export const getJellyfinStatus = (): Promise<Resp<JellyfinCompatStatus>> =>
  http.get<JellyfinCompatStatus>("/admin/jellyfin/status")

export const listJellyfinClients = (): Promise<Resp<JellyfinClientRecord[]>> =>
  http.get<JellyfinClientRecord[]>("/admin/jellyfin/clients")

export const createJellyfinClient = (input: JellyfinClientInput): Promise<Resp<JellyfinClientRecord>> =>
  http.post<JellyfinClientRecord>("/admin/jellyfin/clients", input)

export const updateJellyfinClient = (
  id: number,
  input: JellyfinClientInput,
): Promise<Resp<JellyfinClientRecord>> =>
  http.put<JellyfinClientRecord>(`/admin/jellyfin/clients/${id}`, input)

export const deleteJellyfinClient = (id: number): Promise<Resp<unknown>> =>
  http.delete(`/admin/jellyfin/clients/${id}`)

export const listJellyfinRequests = (limit = 20): Promise<Resp<JellyfinRequestEntry[]>> =>
  http.get<JellyfinRequestEntry[]>("/admin/jellyfin/requests", { params: { limit } })
