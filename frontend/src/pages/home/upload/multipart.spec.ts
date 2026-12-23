import { afterEach, beforeEach, expect, it, vi } from "vitest"
import { setLocale } from "~/i18n"
import { MultipartUpload } from "./multipart"

const http = vi.hoisted(() => ({ post: vi.fn(), put: vi.fn(), get: vi.fn() }))
vi.mock("~/api/client", () => ({ http }))
vi.mock("~/stores/settings", () => ({ useSettingsStore: () => ({ getNumber: () => 1 }) }))
vi.mock("./util", () => ({ calculateHash: async () => ({ sha256: "d".repeat(64) }) }))
vi.mock("./stream", () => ({ StreamUpload: vi.fn() }))

const chunk = 1024 * 1024
const upload = () => MultipartUpload("/disk/a", new File([new Uint8Array(10 * chunk)], "a"),
  vi.fn(), { overwrite: false, rapid: false, password: "" })
const session = {
  upload_id: "sample", chunk_size: chunk, total_chunks: 10, resumed: true,
  received: [[0, 3]], received_bytes: 4 * chunk, state: "receiving",
}

beforeEach(() => {
  vi.useFakeTimers()
  vi.resetAllMocks()
  setLocale("zh")
  http.put.mockResolvedValue({ code: 200, data: session })
})
afterEach(() => vi.useRealTimers())

it("未开启秒传也核对文件身份，只发送剩余六片", async () => {
  http.post.mockResolvedValueOnce({ code: 200, data: session })
    .mockResolvedValueOnce({ code: 200, data: { state: "completed" } })
  const done = upload()
  await vi.runAllTimersAsync()
  await done
  expect(http.post.mock.calls[0][2].headers["X-File-Sha256"]).toBe("d".repeat(64))
  expect(http.put.mock.calls.map((call) => call[2].headers["X-Chunk-Index"])).toEqual([4, 5, 6, 7, 8, 9])
})

it("待核对只调用完成接口，不上传分片", async () => {
  http.post.mockResolvedValueOnce({ code: 200, data: { ...session, state: "pending_verification" } })
    .mockResolvedValueOnce({ code: 409, data: null })
  await expect(upload()).rejects.toThrow("待核对")
  expect(http.put).not.toHaveBeenCalled()
})

it("提交响应丢失后 404 不算成功", async () => {
  http.post.mockResolvedValueOnce({ code: 200, data: session }).mockRejectedValueOnce(new Error())
  http.get.mockResolvedValue({ code: 404, data: null })
  const result = expect(upload()).rejects.toThrow("过期")
  await vi.runAllTimersAsync()
  await result
})
