import { describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { nextTick } from "vue"
import type { Component } from "vue"
import { setToken } from "~/api/client"
const plugin = vi.hoisted(() => ({ available: vi.fn() }))
vi.mock("~/api/tasks", () => ({ pluginDownloadAvailable: plugin.available, pluginDownloadSubmit: vi.fn() }))

/**
 * 工具栏弹窗的迁移基线（ElDialog → UiDialog 组合）。
 *
 * 只守「拼得起来」这一件事：每个弹窗打开后都有 role=dialog 的卡片、标题文案、
 * 页脚按钮。样式与交互在 ui/overlay.spec.ts 里已经守过，这里不再重复；
 * 但少了这一层，某个弹窗把零件顺序写错（比如忘了 UiDialogPortal）就只能靠肉眼发现。
 */

vi.mock("~/api/fs", () => ({
  fsPutFile: vi.fn(async () => ({ code: 200, message: "" })),
  fsRemoveEmptyDirectory: vi.fn(async () => ({ code: 200, message: "" })),
  fsRecursiveMove: vi.fn(async () => ({ code: 200, message: "" })),
  fsArchiveDecompress: vi.fn(async () => ({ code: 200, message: "" })),
  checkOfflineDownload: vi.fn(async () => ({ code: 200, data: { configured: true, connected: true, writable: true, schemes: ["https"] } })),
  fetchOfflineDownloadTools: vi.fn(async () => ({ code: 200, data: ["aria2"] })),
  fsAddOfflineDownload: vi.fn(async () => ({ code: 200, message: "" })),
  fsDirs: vi.fn(async () => ({ code: 200, data: { dirs: ["/a", "/a/b"] } })),
  DeletePolicy: {
    DeleteOnUploadSucceed: 0,
    DeleteOnUploadFailed: 1,
    DeleteNever: 2,
    DeleteAlways: 3,
    UploadDownloadStream: 4,
  },
}))

import NewFileDialog from "~/pages/home/toolbar/NewFileDialog"
import RemoveEmptyDirDialog from "~/pages/home/toolbar/RemoveEmptyDirDialog"
import RecursiveMoveDialog from "~/pages/home/toolbar/RecursiveMoveDialog"
import DecompressDialog from "~/pages/home/toolbar/DecompressDialog"
import { checkOfflineDownload, fetchOfflineDownloadTools } from "~/api/fs"
import OfflineDownloadDialog from "~/pages/home/toolbar/OfflineDownloadDialog"
import FolderPickerDialog from "~/components/FolderPickerDialog"

interface Case {
  name: string
  C: Component
  props: Record<string, unknown>
  title: string
}

const CASES: Case[] = [
  { name: "NewFileDialog", C: NewFileDialog, props: { visible: true, dir: "/", password: "" }, title: "新建文件" },
  { name: "RemoveEmptyDirDialog", C: RemoveEmptyDirDialog, props: { visible: true, dir: "/" }, title: "删除空目录" },
  { name: "RecursiveMoveDialog", C: RecursiveMoveDialog, props: { visible: true, dir: "/", target: null }, title: "递归移动" },
  { name: "DecompressDialog", C: DecompressDialog, props: { visible: true, dir: "/", target: null }, title: "解压" },
  { name: "OfflineDownloadDialog", C: OfflineDownloadDialog, props: { visible: true, dir: "/", initialUrls: [] }, title: "离线下载" },
  { name: "FolderPickerDialog", C: FolderPickerDialog, props: { visible: true, title: "选择目标目录", initialDir: "/" }, title: "选择目标目录" },
]

describe("工具栏弹窗", () => {
  it("磁力链接优先使用已配置的 qBittorrent", async () => {
    vi.mocked(fetchOfflineDownloadTools).mockResolvedValueOnce({ code: 200, message: "", data: ["SimpleHttp", "aria2", "qBittorrent"] })
    const wrapper = mount(OfflineDownloadDialog, {
      props: { visible: true, dir: "/target", initialUrls: ["magnet:?xt=urn:btih:abc"] },
      attachTo: document.body,
    })
    await flushPromises()
    expect(checkOfflineDownload).toHaveBeenLastCalledWith("qBittorrent", "/target")
    wrapper.unmount()
  })

  it("迅雷链接直接交给本机客户端", async () => {
    vi.mocked(checkOfflineDownload).mockClear()
    const wrapper = mount(OfflineDownloadDialog, {
      props: { visible: true, dir: "/target", initialUrls: ["thunder://QUF0ZXN0Wlo="] },
      attachTo: document.body,
    })
    try {
      await flushPromises()
      expect(checkOfflineDownload).not.toHaveBeenCalled()
      expect(document.body.textContent).toContain("打开本机迅雷")
    } finally {
      wrapper.unmount()
      document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
    }
  })

  it("keeps existing qBittorrent selection responsive while a plugin availability request is pending", async () => {
    let resolve!: (value: unknown) => void
    plugin.available.mockReset().mockReturnValueOnce(new Promise(ok => { resolve = ok }))
    setToken("synthetic-session")
    vi.mocked(fetchOfflineDownloadTools).mockResolvedValueOnce({ code: 200, message: "", data: ["SimpleHttp", "qBittorrent"] })
    const wrapper = mount(OfflineDownloadDialog, {
      props: { visible: true, dir: "/target", initialUrls: ["magnet:?xt=urn:btih:abc"] },
      attachTo: document.body,
    })
    try {
      await flushPromises()
      expect(plugin.available).toHaveBeenCalledTimes(1)
      expect(checkOfflineDownload).toHaveBeenLastCalledWith("qBittorrent", "/target")
      await wrapper.setProps({ visible: false })
      resolve({ code: 200, data: true })
      await flushPromises()
      expect(checkOfflineDownload).toHaveBeenLastCalledWith("qBittorrent", "/target")
    } finally {
      wrapper.unmount()
      setToken(null)
    }
  })
  for (const item of CASES) {
    it(`${item.name} 用 UiDialog 零件拼出卡片`, async () => {
      const wrapper = mount(item.C, { props: item.props, attachTo: document.body })
      await nextTick()
      await nextTick()
      await nextTick()

      expect(document.querySelector('[data-slot="dialog-title"]')?.textContent).toBe(item.title)
      expect(document.querySelector('[data-slot="dialog-popup"]')?.getAttribute("role")).toBe("dialog")
      expect(document.querySelectorAll('[data-slot="dialog-footer"] button').length).toBeGreaterThan(0)

      wrapper.unmount()
      document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
    })
  }
})
