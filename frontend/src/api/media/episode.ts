import { http } from "../client"
import type { Resp } from "../types"

export type Gap = { season: number; episode: number; state: string; candidateId?: number; title?: string; jobId?: number; taskId?: string; reason?: string }
export type EpisodeJob = { id: number; stage: string; season: number; episode: number; version: string; targetPath: string; tool: string; taskId?: string; transferId?: string }
export type EpisodeResource = { resourceRef: string; source: string; title: string; target: string; version: string }

const ROOT = "/media/manage/episode"
const item = (id: number) => ROOT + "/items/" + id
const job = (id: number) => ROOT + "/episode-downloads/" + id

export const mediaListGaps = (id: number, page: number, season?: number, perPage = 25) =>
  http.get<Gap[]>(item(id) + "/gaps", { params: { page, perPage, season } }) as Promise<Resp<Gap[]>>
export const mediaListEpisodeJobs = (id: number) =>
  http.get<EpisodeJob[]>(item(id) + "/episode-downloads") as Promise<Resp<EpisodeJob[]>>
export const mediaGetEpisodeJob = (id: number) =>
  http.get<EpisodeJob>(job(id)) as Promise<Resp<EpisodeJob>>
export const mediaFindEpisodeResources = (id: number, season: number, episode: number, q: string) =>
  http.get<EpisodeResource[]>(item(id) + "/episode-resources", { params: { season, episode, q } }) as Promise<Resp<EpisodeResource[]>>
export const mediaSubmitEpisodeJob = (id: number, input: { resourceRef: string; tool: string; requestId: string }) =>
  http.post<EpisodeJob>(item(id) + "/episode-downloads", input) as Promise<Resp<EpisodeJob>>
export const mediaRetryEpisodeJob = (id: number, input: { stage: string; requestId: string }) =>
  http.post<EpisodeJob>(job(id) + "/retry", input) as Promise<Resp<EpisodeJob>>
export const mediaFillGap = (id: number, gap: Gap) =>
  http.post<{ candidate: number }>(item(id) + "/gaps", gap) as Promise<Resp<{ candidate: number }>>
