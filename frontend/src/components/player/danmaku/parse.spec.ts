import { describe, expect, it } from "vitest"
import { normalizeColor, parseBiliXml, parseDanmaku, parseDanmakuJson } from "./parse"

/**
 * 解析器的行为锁定：这些都是「拿到真实文件就会踩」的细节 ——
 * B 站的颜色是十进制、字号 36 才算大字、XML 正文里的实体要被解开。
 */
describe("danmaku parse", () => {
  it("解析 B 站 XML：时间 / 模式 / 十进制颜色 / 大字号", () => {
    const xml = [
      "<i>",
      '<d p="12.5,1,25,16777215,1556360000,0,abc,1">前方高能</d>',
      '<d p="13,5,36,255,1556360000,0,abc,2">顶部 &amp; 大字</d>',
      '<d p="14,4,18,65280,1556360000,0,abc,3">底部</d>',
      "</i>",
    ].join("")

    const items = parseBiliXml(xml)
    expect(items).toHaveLength(3)
    expect(items[0]).toMatchObject({
      time: 12.5,
      mode: 1,
      color: "#ffffff",
      text: "前方高能",
      big: false,
    })
    // 5 = 顶部，36 号字算大；实体 `&amp;` 要还原成 &
    expect(items[1]).toMatchObject({ mode: 5, color: "#0000ff", big: true, text: "顶部 & 大字" })
    // 4 = 底部
    expect(items[2]).toMatchObject({ mode: 4, color: "#00ff00", big: false })
  })

  it("解析 JSON：本项目格式与老播放器的 {c,m} 格式都能吃", () => {
    const json = JSON.stringify([
      { time: 3, text: "第一条", color: "#abc" },
      { c: "4,1,25,16777215", m: "老格式" },
      { time: -1, text: "非法时间" },
      { time: 5, text: "   " },
    ])

    const items = parseDanmakuJson(json)
    expect(items).toHaveLength(2)
    expect(items[0]).toMatchObject({ time: 3, text: "第一条", color: "#aabbcc" })
    expect(items[1]).toMatchObject({ time: 4, text: "老格式" })
  })

  it("按内容自动选解析器，并按时间排序", () => {
    const json = JSON.stringify([
      { time: 9, text: "后" },
      { time: 2, text: "前" },
    ])
    expect(parseDanmaku(json).map((item) => item.text)).toEqual(["前", "后"])
    expect(parseDanmaku("<i><d p='1,1,25,16777215'>只有一条</d></i>")).toHaveLength(1)
  })

  it("剥掉 BOM 再判断格式，坏数据返回空数组", () => {
    const json = JSON.stringify([{ time: 1, text: "带 BOM" }])
    expect(parseDanmaku(`\uFEFF${json}`)).toHaveLength(1)
    expect(parseDanmaku("这不是弹幕")).toEqual([])
    expect(parseDanmaku("")).toEqual([])
  })

  it("颜色归一化：十进制 / #rgb / #rrggbb / 非法值", () => {
    expect(normalizeColor(16777215)).toBe("#ffffff")
    expect(normalizeColor("65280")).toBe("#00ff00")
    expect(normalizeColor("#abc")).toBe("#aabbcc")
    expect(normalizeColor("#A1B2C3")).toBe("#a1b2c3")
    expect(normalizeColor(undefined)).toBe("#ffffff")
    expect(normalizeColor("不是颜色")).toBe("#ffffff")
  })
})
