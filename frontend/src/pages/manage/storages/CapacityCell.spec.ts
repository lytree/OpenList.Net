import { flushPromises, mount } from "@vue/test-utils"
import { beforeEach, expect, it, vi } from "vitest"
import { setLocale } from "~/i18n"
import CapacityCell from "./CapacityCell"

const query = vi.hoisted(() => vi.fn())
vi.mock("~/api/admin", () => ({ getStorageCapacity: query }))
beforeEach(() => {
  setLocale("zh")
  query.mockReset()
})

it("仅刷新失败的挂载，零可用空间显示已满", async () => {
  query.mockRejectedValueOnce(new Error("timeout"))
    .mockResolvedValueOnce({ code: 200, data: { status: "unknown" } })
    .mockResolvedValueOnce({ code: 200, data: {
      status: "full", totalBytes: 1024, availableBytes: 0, sampledAt: "2026-12-23T08:00:00Z",
    } })
  const a = mount(CapacityCell, { props: { id: 1 } })
  const b = mount(CapacityCell, { props: { id: 2 } })
  await flushPromises()
  expect(a.text()).toContain("查询失败")
  expect(b.text()).toBe("未知")
  await a.get("button").trigger("click")
  await flushPromises()
  expect(query.mock.calls).toEqual([[1, false], [2, false], [1, true]])
  expect(a.text()).toContain("已满")
  expect(a.text()).toContain("0 B / 1.00 KB")
  expect(a.text()).toContain("采样时间")
  expect(b.text()).toBe("未知")
})
