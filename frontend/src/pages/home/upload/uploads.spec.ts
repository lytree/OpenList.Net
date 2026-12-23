import { expect, it, vi } from "vitest"
import { useUploaders } from "./uploads"

vi.mock("~/stores/settings", () => ({
  useSettingsStore: () => ({ getBool: () => true }),
}))

it("目录切换后重新判断分片和直传，兼容旧服务", () => {
  let tools: string[] | undefined = ["direct"]
  let multipart: boolean | undefined
  const channels = useUploaders(() => tools, () => multipart)
  const names = () => channels.filter((entry) => entry.available()).map((entry) => entry.name)
  expect(names()).toEqual(["Multipart", "HTTP Direct", "Stream", "Form"])
  tools = ["HttpDirect"]
  multipart = false
  expect(names()).toEqual(["HTTP Direct", "Stream", "Form"])
  tools = undefined
  expect(names()).toEqual(["Stream", "Form"])
})
