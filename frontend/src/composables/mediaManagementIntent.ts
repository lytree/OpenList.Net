import type { MediaAssociationLink } from "~/api/media/association"
import type { MediaLibrary } from "~/api/media"

/** Ephemeral navigation handoff. Never serialize virtual paths in a URL or storage. */
export type MediaManagementIntent =
  | { kind: "import"; paths: string[]; returnTo: string }
  | { kind: "relink"; libraryId: number; fileId: number; returnTo: string }
  | { kind: "display"; link: MediaAssociationLink; returnTo: string }

let pending: MediaManagementIntent | undefined
export function stageMediaManagement(intent: MediaManagementIntent) { pending = intent }
export function consumeMediaManagement() {
  const intent = pending
  pending = undefined
  return intent
}
export function clearMediaManagement() { pending = undefined }

/** Exact VFS path segments, never string-prefix sibling matching; server is authoritative. */
export function eligibleMediaLibraries(libraries: MediaLibrary[], paths: string[]) {
  return libraries.filter(lib => paths.some(path => {
    const root = lib.path.replace(/\/$/, "")
    return path === lib.path || path.startsWith(root + "/")
  }))
}
