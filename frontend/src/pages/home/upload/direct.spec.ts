import { afterEach, beforeEach, expect, it, vi } from "vitest"
import { setLocale } from "~/i18n"
import { HttpDirectUpload, PendingDirectUpload } from "./direct"

const post = vi.hoisted(() => vi.fn())
vi.mock("~/api/client", () => ({ http: { post } }))
vi.mock("./util", () => ({ calculateHash: async () => ({ sha256: "a".repeat(64) }) }))

let status = 200
const send = vi.fn()
class Transport extends EventTarget {
  upload = new EventTarget()
  status = status
  open = vi.fn()
  setRequestHeader = vi.fn()
  send() {
    send()
    this.dispatchEvent(new Event(this.status ? "load" : "error"))
  }
}
beforeEach(() => {
  setLocale("zh")
  vi.stubGlobal("XMLHttpRequest", Transport)
  send.mockClear()
  post.mockReset().mockResolvedValueOnce({
    code: 200,
    data: { url: "https://example.org/upload", headers: { "x-amz-meta-openlist-id": "sample" } },
  })
})
afterEach(() => vi.unstubAllGlobals())

const upload = () => HttpDirectUpload("/disk/sub/a.txt", new File(["abc"], "sub/a.txt"), vi.fn(),
  { password: "", rapid: false, overwrite: true })

it.each([200, 0])("PUT 状态 %i 时由后端核对结果，始终只发一次", async (code) => {
  status = code
  post.mockResolvedValueOnce({ code: 200 })
  await expect(upload()).resolves.toBeUndefined()
  expect(send).toHaveBeenCalledTimes(1)
  expect(post.mock.calls[0][1].sha256).toBe("a".repeat(64))
  expect(post.mock.calls[1]).toEqual(["/fs/verify_direct_upload",
    { path: "/disk/sub", file_name: "a.txt", file_size: 3, upload_id: "sample" }])
})

it("重新核对只查原对象，不重签或上传", async () => {
  status = 0
  post.mockResolvedValueOnce({ code: 409 }).mockResolvedValueOnce({ code: 200 })
  const failure = await upload().catch((error: unknown) => error)
  expect(failure).toBeInstanceOf(PendingDirectUpload)
  expect(await (failure as PendingDirectUpload).verify()).toBe(true)
  expect(post.mock.calls[2]).toEqual(post.mock.calls[1])
  expect(send).toHaveBeenCalledTimes(1)
})

it.each([[412, "目标已存在"], [0, "待核对"], [200, "待核对"]] as const)("未核对成功 %i", async (code, message) => {
  status = code
  post.mockResolvedValueOnce({ code: 409 })
  await expect(upload()).rejects.toThrow(message)
  expect(send).toHaveBeenCalledTimes(1)
})
