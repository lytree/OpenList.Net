import { pathDir, pathJoin } from "~/utils/path"

/** 文件对象到媒体全局搜索的统一跳转参数；不按路径猜测媒体条目 id。 */
export function mediaSearchLocation(name: string) {
  return { name: "media-search", query: { q: name } }
}

/** 搜索节点可能只给 parent/name；统一成可在文件页打开的完整路径。 */
export function searchNodePath(node: { path?: string | null; parent: string; name: string }): string {
  const direct = node.path?.trim()
  if (direct) return direct.startsWith("/") ? direct : `/${direct}`
  return pathJoin(node.parent || "/", node.name)
}

/**
 * 搜索结果的打开位置：目录停在目录本身，文件打开文件详情。
 * 文件页通过 `?path=` 判断文件/目录，因此两者都使用完整对象路径。
 */
export function fileLocation(path: string) {
  return { name: "files", query: { path } }
}

/** 条目详情的「在文件中显示」：打开源目录，而不是选中某个媒体文件。 */
export function sourceDirectoryLocation(directoryPath: string) {
  const normalized = directoryPath.trim() || "/"
  return fileLocation(normalized)
}

/** 供搜索结果展示的父目录，兼容 path 缺失与根目录。 */
export function searchNodeDirectory(node: { path?: string | null; parent: string; name: string }): string {
  if (node.parent) return node.parent
  return pathDir(searchNodePath(node))
}
