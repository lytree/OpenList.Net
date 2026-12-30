import { http } from "../client"
import type { Resp } from "../types"

export type { MediaAssociationLink as Link } from "./association"
export type { Gap } from "./episode"
export type { Issue } from "./governance"
export type { Missing } from "./cleanup"
/** Shared AI transport only; management calls belong in typed API modules. */
export const readMedia = <T>(path: string) => http.get<T>("/media/" + path) as Promise<Resp<T>>
export const writeMedia = <T>(path: string, body: object) => http.post<T>("/media/" + path, body) as Promise<Resp<T>>
export function requestKey() {
  return Array.from(crypto.getRandomValues(new Uint32Array(4)), n => n.toString(16).padStart(8, "0")).join("")
}
