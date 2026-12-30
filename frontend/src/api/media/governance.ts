import { http } from "../client"
import type { Resp } from "../types"
import type { MediaTag } from "./tags"

export type Issue = { kind: string; id: number; path?: string; reason: string; itemId?: number; taskId?: string }
const ROOT = "/media/manage/governance"

export const mediaListGovernanceIssues = (id: number, page: number) =>
  http.get<Issue[]>(ROOT + "/libraries/" + id + "/issues", { params: { page } }) as Promise<Resp<Issue[]>>
export const mediaApplySuggestedTag = (id: number, input: { name: string; undoEvidenceId?: number; confirmedLabel?: boolean }) =>
  http.post<{ tags: MediaTag[]; evidenceId: number }>(ROOT + "/items/" + id + "/suggested-tag", input) as Promise<Resp<{ tags: MediaTag[]; evidenceId: number }>>
