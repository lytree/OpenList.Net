import { describe, expect, it } from "vitest"
import {
  fileLocation,
  mediaSearchLocation,
  searchNodeDirectory,
  searchNodePath,
  sourceDirectoryLocation,
} from "~/utils/mediaLinks"

describe("媒体与文件互跳链接", () => {
  it("文件名进入媒体搜索并由 vue-router 编码查询参数", () => {
    expect(mediaSearchLocation("Movie A [2026]")).toEqual({
      name: "media-search",
      query: { q: "Movie A [2026]" },
    })
  })

  it("优先使用后端 path，缺失时由 parent/name 拼接", () => {
    expect(searchNodePath({ path: "/media/a.mkv", parent: "/ignored", name: "b.mkv" })).toBe(
      "/media/a.mkv",
    )
    expect(searchNodePath({ path: "", parent: "/media", name: "a.mkv" })).toBe("/media/a.mkv")
    expect(searchNodePath({ path: null, parent: "/", name: "a.mkv" })).toBe("/a.mkv")
    expect(searchNodePath({ path: "relative/a.mkv", parent: "/", name: "a.mkv" })).toBe(
      "/relative/a.mkv",
    )
  })

  it("目录与文件都通过完整 path 打开，源目录不指向具体文件", () => {
    expect(fileLocation("/media/a.mkv")).toEqual({
      name: "files",
      query: { path: "/media/a.mkv" },
    })
    expect(sourceDirectoryLocation("/media/Album")).toEqual({
      name: "files",
      query: { path: "/media/Album" },
    })
  })

  it("父目录缺失时从完整路径推导展示目录", () => {
    const node = { path: "/media/Album/a.mkv", parent: "", name: "a.mkv" }
    expect(searchNodeDirectory(node)).toBe("/media/Album")
  })
})
