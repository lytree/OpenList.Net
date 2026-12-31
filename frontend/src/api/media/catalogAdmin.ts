import { http } from "../client"
import type { Resp } from "../types"
import type { MediaPerson } from "./discovery"

const ROOT = "/media/manage/catalog"
export type CatalogPlan = { ids: number[]; field: string; name: string; create: boolean }
export type CatalogRow = { id: number; title: string; revision: number; action: "add" | "replace" | "skip"; before?: number | null; owner?: string | null }
export type CatalogReceipt = { plan: CatalogPlan; target?: number | null; rows: CatalogRow[]; state: "confirm" | "undo" }
export const mediaPreviewCatalogBatch = (input: CatalogPlan) =>
  http.post<{ token: string; rows: CatalogRow[] }>(ROOT + "/batch/preview", input) as Promise<Resp<{ token: string; rows: CatalogRow[] }>>
export const mediaApplyCatalogBatch = (token: string, action: "undo" | "confirm") =>
  http.post<CatalogReceipt>(ROOT + "/batch/" + encodeURIComponent(token) + "/" + action, {}) as Promise<Resp<CatalogReceipt>>
export const mediaRebuildSearchIndex = () => http.post<number>(ROOT + "/search/rebuild", {}) as Promise<Resp<number>>
export const mediaSetPersonAliases = (id: number, aliases: string[]) =>
  http.post<MediaPerson>(ROOT + "/persons/" + id + "/aliases", { aliases }) as Promise<Resp<MediaPerson>>
export const mediaMergePersons = (targetId: number, sourceId: number) =>
  http.post<MediaPerson>(ROOT + "/persons/" + targetId + "/merge", { source_id: sourceId }) as Promise<Resp<MediaPerson>>
