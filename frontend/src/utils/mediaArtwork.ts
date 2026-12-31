export interface MediaArtworkAvailability {
  poster_available?: boolean
  backdrop_available?: boolean
  poster_path?: string | null
  backdrop_path?: string | null
}

// Protected DTOs carry an explicit hint and never the source path. False is
// authoritative; a missing flag is the independent legacy contract.
export function hasMediaArtwork(item: MediaArtworkAvailability | null | undefined, kind: "poster" | "backdrop" = "poster"): boolean {
  if (!item) return false
  const hint = kind === "poster" ? item.poster_available : item.backdrop_available
  return typeof hint === "boolean" ? hint : Boolean(kind === "poster" ? item.poster_path : item.backdrop_path)
}
