import { http } from "../client"
import type { Resp } from "../types"

export type Link = { libraryId: number; revision: number; hidden: boolean; path: string; fileId: number; itemId: number; title: string; missing: boolean }
export type Gap = { season: number; episode: number; state: string; candidateId?: number; title?: string; jobId?: number; taskId?: string; reason?: string }
export type Issue = { kind: string; id: number; path?: string; reason: string; itemId?: number; taskId?: string }
export type Missing = { targetType: string; targetId: number; revision: number; path: string; fileCount: number; reasons: string[]; allowedActions: string[] }
export const readMedia = <T>(path: string) => http.get<T>("/media/" + path) as Promise<Resp<T>>
export const writeMedia = <T>(path: string, body: object) => http.post<T>("/media/" + path, body) as Promise<Resp<T>>
export function requestKey() {
  return Array.from(crypto.getRandomValues(new Uint32Array(4)), n => n.toString(16).padStart(8, "0")).join("")
}

