import { fsGet } from "~/api/fs"
import { rawLink } from "~/utils/link"
import { episodeGroups } from "./mediaCatalog"

export async function resolvePlayback(path: string) {
  const response = await fsGet(path)
  if (response.code !== 200 || !response.data) return { ...response, data: null }
  const { sign, raw_url } = response.data
  return { ...response, data: { sign, url: rawLink(path, raw_url, sign) } }
}

export function adjacent(files: {id: number; path: string}[], index: number, direction: 1 | -1) {
  if (!files[index]) return -1
  const groups = episodeGroups(files)
  const current = groups.findIndex(([, entries]) => entries.includes(files[index]))
  const file = groups[current + direction]?.[1][0]
  return file ? files.indexOf(file) : -1
}
