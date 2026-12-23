import { describe, expect, it } from "vitest"
import { encodeFsPath, localThunderLink, thunderLink, thumbLink } from "./link"

describe("encodeFsPath", () => {
  it("逐段编码并保留 / 分隔符", () => {
    expect(encodeFsPath("/a b/c#d")).toBe("/a%20b/c%23d")
    expect(encodeFsPath("/")).toBe("/")
  })
})

describe("thunderLink", () => {
  it("包装成 thunder://base64(AA + url + ZZ)", () => {
    const url = `${location.origin}/d/a%20b.mkv?sign=x`
    const link = thunderLink(url)
    expect(link.startsWith("thunder://")).toBe(true)
    expect(atob(link.slice("thunder://".length))).toBe(`AA${url}ZZ`)
  })
})

describe("localThunderLink", () => {
  it("保留迅雷协议，编码中文直链并拒绝非下载协议和多行输入", () => {
    const raw = thunderLink("https://example.org/a")
    expect(localThunderLink(raw)).toBe(raw)
    expect(localThunderLink("https://example.org/电影")).toBe(thunderLink("https://example.org/%E7%94%B5%E5%BD%B1"))
    expect(localThunderLink("javascript:alert(1)")).toBeNull()
    expect(localThunderLink("https://example.org/a\nhttps://example.org/b")).toBeNull()
  })
})

describe("thumbLink", () => {
  it("拼出 /p/{path}?type=thumb&w=&h=", () => {
    const url = thumbLink("/movies/英雄 本色.mkv", null, 320)
    // 路径按段编码（中文也要编码，后端按原路径匹配）
    expect(url).toBe(
      `${location.origin}/p/movies/%E8%8B%B1%E9%9B%84%20%E6%9C%AC%E8%89%B2.mkv?type=thumb&w=320&h=320`,
    )
  })

  it("有签名时带上 sign，没有时不带空的 sign 参数", () => {
    const signed = thumbLink("/a.mp4", "abc+/=", 640)
    expect(signed).toContain("w=640&h=640")
    expect(signed).toContain("&sign=abc%2B%2F%3D")

    const anonymous = thumbLink("/a.mp4")
    expect(anonymous).not.toContain("sign=")
    expect(anonymous).toContain("w=320&h=320")
  })
})
