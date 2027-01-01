import type { MediaAssociationLink as Link } from "~/api/media/association"

export type AssociationMode = "open" | "display"
const identity = (link: Link) => [link.libraryId, link.itemId, link.fileId].join(":")
export const associationKey = (link: Link) => identity(link) + ":" + link.revision

/** Keep only rows returned for this exact request; never infer a new library from matching names or paths. */
export function collectAssociations(requestedPaths: readonly string[], rows: readonly Link[]): Map<string, Link[]> {
  const requested = new Set(requestedPaths)
  const groups = new Map<string, Map<string, Link>>()
  const ambiguous = new Map<string, Set<string>>()
  for (const link of rows) {
    if (!requested.has(link.path)) continue
    const key = identity(link)
    const group = groups.get(link.path) ?? new Map<string, Link>()
    const conflict = ambiguous.get(link.path) ?? new Set<string>()
    groups.set(link.path, group)
    ambiguous.set(link.path, conflict)
    if (conflict.has(key)) continue
    const previous = group.get(key)
    if (previous && (previous.revision !== link.revision || previous.hidden !== link.hidden ||
      previous.missing !== link.missing || previous.title !== link.title)) {
      // A conflicting duplicate is not an exact target; avoid choosing either revision.
      group.delete(key); conflict.add(key); continue
    }
    if (!previous) group.set(key, link)
  }
  return new Map(Array.from(groups, ([path, group]) => [path, Array.from(group.values())
    .sort((a, b) => a.libraryId - b.libraryId || a.itemId - b.itemId || a.fileId - b.fileId)]))
}

export function associationAction(link: Link, mode: AssociationMode, canDisplay: boolean): "open" | "display" | null {
  if (mode === "display" || link.hidden) return canDisplay ? "display" : null
  return "open"
}

export function currentAssociation(rows: readonly Link[], selected: Link): Link | undefined {
  return rows.find(row => row.path === selected.path && associationKey(row) === associationKey(selected)
    && row.hidden === selected.hidden && row.missing === selected.missing && row.title === selected.title)
}