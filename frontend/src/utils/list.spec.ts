import { describe, expect, it } from "vitest"
import { ObjType, type Obj } from "~/api/types"
import { filterObjs, naturalOrder, pageList, paginate, sortFiles } from "./list"

function obj(name: string, isDir = false, type = ObjType.UNKNOWN): Obj {
  return {
    name,
    size: isDir ? 0 : 100,
    is_dir: isDir,
    created: "2026-01-01T00:00:00Z",
    modified: "2026-01-01T00:00:00Z",
    thumb: "",
    type,
  }
}

describe("自然排序", () => {
  const files = [11, 1, 10, 3, 2].map(n => obj(`${n}.jpg`))
  it("目录置顶，文件名升降序按数字比较，同大小和时间按名称排序", () => {
    const rows = [...files, obj("第10章", true), obj("第2章", true)]
    for (const key of ["name", "size", "modified"] as const) {
      expect(sortFiles(rows, key).map(row => row.name)).toEqual(["第2章", "第10章", "1.jpg", "2.jpg", "3.jpg", "10.jpg", "11.jpg"])
    }
    expect(sortFiles(rows, "name", "desc").map(row => row.name)).toEqual(["第10章", "第2章", "11.jpg", "10.jpg", "3.jpg", "2.jpg", "1.jpg"])
  })
  it("播放列表名称包含多段数字", () => {
    const rows = ["第10季第1集", "第2季第10集", "第2季第3集"].map(name => ({ name }))
    expect(rows.sort(naturalOrder).map(row => row.name)).toEqual(["第2季第3集", "第2季第10集", "第10季第1集"])
  })
  it("中文数字和阿拉伯数字混排，保留原名", () => {
    const expected = ["第一章.jpg", "第2章.jpg", "第十章.jpg", "第十一章.jpg", "第一百零二章.jpg", "第两百章.jpg", "第二〇二四章.jpg", "第一万章.jpg"]
    const rows = [...expected].reverse().map(name => obj(name))
    expect(sortFiles(rows).map(row => row.name)).toEqual(expected)
    expect(sortFiles(rows, "name", "desc")).toEqual(rows)
  })
  it("纯数字文件、中文季集和同值编号排序稳定", () => {
    for (const expected of [
      ["一.png", "二.png", "九.png", "十.png", "二十.png", "一百.png"],
      ["第二季第3集", "第二季第十集", "第十季第一集"],
      ["列表02", "列表2", "列表二", "列表十一"],
      ["不惑", "三体", "十面埋伏", "一生"],
    ]) {
      expect([...expected].reverse().map(name => ({ name })).sort(naturalOrder).map(row => row.name)).toEqual(expected)
    }
  })
})

describe("filterObjs", () => {
  const objs = [obj("Pic", true), obj("README.md"), obj("readme.txt"), obj("a.MP4")]

  it("空关键字原样返回（同一个引用，避免无谓重排）", () => {
    expect(filterObjs(objs, "")).toBe(objs)
    expect(filterObjs(objs, "   ")).toBe(objs)
  })

  it("大小写不敏感", () => {
    expect(filterObjs(objs, "readme").map((o) => o.name)).toEqual(["README.md", "readme.txt"])
    expect(filterObjs(objs, "mp4").map((o) => o.name)).toEqual(["a.MP4"])
  })

  it("首尾空格被忽略", () => {
    expect(filterObjs(objs, "  pic ").map((o) => o.name)).toEqual(["Pic"])
  })

  it("无匹配返回空数组", () => {
    expect(filterObjs(objs, "zzz")).toEqual([])
  })
})

describe("paginate", () => {
  const items = Array.from({ length: 25 }, (_, i) => i)

  it("pageSize<=0 表示不分页", () => {
    const r = paginate(items, 3, 0)
    expect(r.items).toHaveLength(25)
    expect(r.pages).toBe(1)
    expect(r.page).toBe(1)
  })

  it("正常切片", () => {
    const r = paginate(items, 2, 10)
    expect(r.items).toEqual([10, 11, 12, 13, 14, 15, 16, 17, 18, 19])
    expect(r.total).toBe(25)
    expect(r.pages).toBe(3)
    expect(r.page).toBe(2)
  })

  it("最后一页不满", () => {
    expect(paginate(items, 3, 10).items).toEqual([20, 21, 22, 23, 24])
  })

  it("页码越界被夹回合法区间", () => {
    expect(paginate(items, 99, 10).page).toBe(3)
    expect(paginate(items, 99, 10).items).toEqual([20, 21, 22, 23, 24])
    expect(paginate(items, 0, 10).page).toBe(1)
    expect(paginate(items, -5, 10).page).toBe(1)
    // 非整数页码（分页组件偶尔给字符串）退化为第 1 页而不是 NaN 切片
    expect(paginate(items, Number.NaN, 10).page).toBe(1)
  })

  it("空列表也有 1 页", () => {
    const r = paginate<number>([], 1, 10)
    expect(r.items).toEqual([])
    expect(r.pages).toBe(1)
    expect(r.total).toBe(0)
  })
})

describe("pageList", () => {
  it("只有一页时返回 [1]", () => {
    expect(pageList(1, 1)).toEqual([1])
    expect(pageList(1, 0)).toEqual([1])
  })

  it("页数少时全部列出，不插省略号", () => {
    expect(pageList(1, 5)).toEqual([1, 2, 3, 4, 5])
    expect(pageList(3, 5)).toEqual([1, 2, 3, 4, 5])
  })

  it("页数多时首末页恒在，当前页 ±1，中间插省略号", () => {
    expect(pageList(1, 20)).toEqual([1, 2, "…", 20])
    expect(pageList(10, 20)).toEqual([1, "…", 9, 10, 11, "…", 20])
    expect(pageList(20, 20)).toEqual([1, "…", 19, 20])
  })

  it("越界页码被夹回区间内", () => {
    expect(pageList(99, 20)).toEqual([1, "…", 19, 20])
    expect(pageList(0, 20)).toEqual([1, 2, "…", 20])
  })
})
