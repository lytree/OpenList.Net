import { http } from "~/api/client"
import type { Resp } from "~/api/types"
export const syncKinds = ["nfo", "poster", "backdrop"] as const
export const syncStates = ["pending", "success", "verified_content", "retained", "superseded", "unknown", "conflict", "offline", "read_only", "rate_limited", "unrecognized"] as const
export type SyncKind = typeof syncKinds[number]
export type SyncState = typeof syncStates[number]
export interface PrimarySyncTaskRow {
  id: string; itemId: number; title: string; targetId: string; kind: SyncKind; targetEnabled: boolean
  state: SyncState; metadataRevision: number; authorityRevision: number; policyRevision: number
  targetRevision: number; currentTargetRevision: number; receiptRevision: number
  attempts: number; updatedAt: string; hasExpectedVersion: boolean; hasActualVersion: boolean
}
export interface PrimarySyncTaskPage { rows: PrimarySyncTaskRow[]; total: number; page: number; pageSize: number }
export interface PrimarySyncTaskQuery { page: number; pageSize: number; workId?: number; targetId?: string; kind?: SyncKind; state?: SyncState }
export const listPrimarySyncTasks = (params: PrimarySyncTaskQuery) =>
  http.get<PrimarySyncTaskPage>("/media/manage/sync/tasks", { params }) as Promise<Resp<PrimarySyncTaskPage>>