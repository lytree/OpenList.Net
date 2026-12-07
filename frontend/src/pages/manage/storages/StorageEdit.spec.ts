import { beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setLocale, t } from "~/i18n"
import type { DriverInfo, DriverInfoItem, StorageWithDriver } from "~/api/types"

/**
 * 编辑态回填（回归守卫）。
 *
 * 曾经的真 bug：编辑页只把 `addition` 反序列化回 formModel 就收工了。但
 * `mount_path` / `order` / `remark` / `web_proxy` / `webdav_policy` / `enable_sign` /
 * `extract_folder` / `order_by` / `order_direction` 是 `x_storages` 的**独立列**
 * （页面顶部 `TOP_LEVEL`，`buildAddition` 也明确不把它们写进 addition），
 * 所以那几格永远停在 `defaultValue()`：挂载路径空白、备注空白、排序 0、
 * 代理/签名开关全关 —— 表现就是「编辑存储时看不到已保存的信息」。
 *
 * 第二个坑是回填时序：`driver` 上的 watcher 会在下一个微任务里跑
 * `applyDefaults()`，把刚回填的值抹回默认值。本 spec 用 flushPromises 覆盖它。
 */

const routerPush = vi.fn()

vi.mock("vue-router", () => ({
  useRoute: () => ({ params: { id: "7" } }),
  useRouter: () => ({ push: routerPush }),
}))

const api = vi.hoisted(() => ({
  listDrivers: vi.fn(),
  getStorage: vi.fn(),
  getDriverInfo: vi.fn(),
  createStorage: vi.fn(),
  updateStorage: vi.fn(),
}))

vi.mock("~/api/admin", () => api)

const item = (name: string, type: DriverInfoItem["type"], extra: Partial<DriverInfoItem> = ({} as Partial<DriverInfoItem>)): DriverInfoItem =>
  ({ name, type, default: "", options: "", required: false, help: "", ...extra }) as DriverInfoItem

/** Local 驱动的字段表：够覆盖 string / number / bool / select 四类控件。 */
const DRIVER_INFO: DriverInfo = {
  common: [
    item("mount_path", "string", { required: true }),
    item("order", "number"),
    item("remark", "text"),
    item("cache_expiration", "number", { default: "30", required: true }),
    item("custom_cache_policies", "text", { default: "" }),
    item("web_proxy", "bool", { default: "" }),
    item("webdav_policy", "select", { options: "302_redirect,use_proxy_url,native_proxy", default: "302_redirect", required: true }),
    item("down_proxy_url", "text"),
    item("disable_proxy_sign", "bool", { default: "false" }),
    item("order_by", "select", { options: "name,size,modified" }),
    item("order_direction", "select", { options: "asc,desc" }),
    item("extract_folder", "select", { options: "front,back" }),
    item("disable_index", "bool", { default: "false", required: true }),
    item("enable_sign", "bool", { default: "false", required: true }),
  ],
  additional: [item("root_folder_path", "string", { default: "G:/Share" })],
  config: {
    name: "Local",
    local_sort: true,
    only_local: false,
    only_proxy: false,
    no_cache: false,
    no_upload: false,
    need_ms: false,
    default_root: "",
  },
}

/**
 * 注意 `addition` 里**只有非顶层项**（后端 buildAddition 就是这么写的），
 * 顶层字段一律取自 storage 的列 —— 这正是回填时必须分开读的原因。
 */
const STORAGE: StorageWithDriver = {
  id: 7,
  mount_path: "/media/library",
  driver: "Local",
  driver_name: "本机存储",
  addition: JSON.stringify({
    cache_expiration: 90,
    down_proxy_url: "http://proxy.local:8080",
    disable_proxy_sign: true,
    disable_index: true,
    root_folder_path: "G:/Share/Films",
  }),
  order: 3,
  disabled: true,
  remark: "我的媒体库",
  status: "work",
  order_by: "modified",
  order_direction: "desc",
  extract_folder: "front",
  web_proxy: true,
  webdav_policy: "native_proxy",
  enable_sign: true,
  modified: "2026-12-01T00:00:00Z",
}

type Wrapper = ReturnType<typeof mount>

function fieldOf(wrapper: Wrapper, name: string) {
  // 标签可能落在 `storages.common.<name>`、`drivers.Local.<name>`，也可能回退成原始字段名。
  const candidates = [t(`storages.common.${name}`), t(`drivers.Local.${name}`), name]
  const field = wrapper.findAll(".ui-form-field").find((f) => {
    const label = f.find(".ui-form-field__label").text()
    return candidates.includes(label)
  })
  if (!field) throw new Error(`没有找到字段「${name}」`)
  return field
}

const inputValue = (wrapper: Wrapper, name: string) =>
  (fieldOf(wrapper, name).find(".ui-input__control").element as HTMLInputElement).value

const numberValue = (wrapper: Wrapper, name: string) =>
  (fieldOf(wrapper, name).find(".ui-input-number__control").element as HTMLInputElement).value

const switchChecked = (wrapper: Wrapper, name: string) =>
  fieldOf(wrapper, name).find('[role="switch"]').attributes("aria-checked")

const selectText = (wrapper: Wrapper, name: string) => fieldOf(wrapper, name).find(".ui-select").text()

describe("存储编辑页回填已保存的配置", () => {
  beforeEach(() => {
    setLocale("zh")
    routerPush.mockReset()

    api.listDrivers.mockResolvedValue({ code: 200, data: { Local: DRIVER_INFO }, message: "" })
    api.getStorage.mockResolvedValue({ code: 200, data: STORAGE, message: "" })
    api.getDriverInfo.mockResolvedValue({ code: 200, data: DRIVER_INFO, message: "" })
    api.createStorage.mockResolvedValue({ code: 200, data: {}, message: "" })
    api.updateStorage.mockResolvedValue({ code: 200, data: {}, message: "" })
  })

  async function mountEditPage() {
    // 动态 import：`vi.mock` 必须先生效，页面模块才会拿到被替身的 API / 路由。
    const { default: StorageEdit } = await import("~/pages/manage/storages/StorageEdit")
    const wrapper = mount(StorageEdit)
    // 两次 flush：一次等 init 的 await 链，一次等 driver watcher 的微任务。
    await flushPromises()
    await flushPromises()
    return wrapper
  }

  it("顶层列（挂载路径 / 排序 / 备注）显示已保存的值", async () => {
    const wrapper = await mountEditPage()

    expect(inputValue(wrapper, "mount_path")).toBe("/media/library")
    expect(numberValue(wrapper, "order")).toBe("3")
    expect(inputValue(wrapper, "remark")).toBe("我的媒体库")
  })

  it("顶层布尔列（网页代理 / 启用签名）按已保存的开关状态显示", async () => {
    const wrapper = await mountEditPage()

    expect(switchChecked(wrapper, "web_proxy")).toBe("true")
    expect(switchChecked(wrapper, "enable_sign")).toBe("true")
    // 页面顶部的「禁用存储」是独立开关（不在 common 里），也要回填。
    expect(wrapper.findAll('[role="switch"]').at(-1)?.attributes("aria-checked")).toBe("true")
  })

  it("顶层下拉列（WebDAV 策略 / 排序字段 / 文件夹位置）显示已保存的选项", async () => {
    const wrapper = await mountEditPage()

    expect(selectText(wrapper, "webdav_policy")).toContain(t("storages.common.webdav_policys.native_proxy"))
    expect(selectText(wrapper, "order_by")).toContain(t("storages.common.order_bys.modified"))
    expect(selectText(wrapper, "extract_folder")).toContain(t("storages.common.extract_folders.front"))
  })

  it("addition 里的通用项与驱动扩展项都回填（数字 / 布尔 / 字符串）", async () => {
    const wrapper = await mountEditPage()

    expect(numberValue(wrapper, "cache_expiration")).toBe("90")
    expect(inputValue(wrapper, "down_proxy_url")).toBe("http://proxy.local:8080")
    expect(switchChecked(wrapper, "disable_proxy_sign")).toBe("true")
    expect(switchChecked(wrapper, "disable_index")).toBe("true")
    expect(inputValue(wrapper, "root_folder_path")).toBe("G:/Share/Films")
  })

  it("保存时把「列 + addition」原样写回，顶层字段不会丢", async () => {
    const wrapper = await mountEditPage()

    const saveButton = wrapper.findAll("button").find((b) => b.text() === t("global.update"))
    expect(saveButton).toBeTruthy()
    await saveButton!.trigger("click")
    await flushPromises()

    expect(api.updateStorage).toHaveBeenCalledTimes(1)
    const req = api.updateStorage.mock.calls[0][0]
    expect(req).toMatchObject({
      id: 7,
      mount_path: "/media/library",
      driver: "Local",
      order: 3,
      remark: "我的媒体库",
      disabled: true,
      web_proxy: true,
      webdav_policy: "native_proxy",
      enable_sign: true,
      extract_folder: "front",
      order_by: "modified",
      order_direction: "desc",
    })
    const addition = JSON.parse(req.addition)
    expect(addition.cache_expiration).toBe(90)
    expect(addition.root_folder_path).toBe("G:/Share/Films")
    // 顶层字段按约定不进 addition，否则会变成两份真源。
    expect(addition).not.toHaveProperty("mount_path")
    expect(addition).not.toHaveProperty("remark")
  })
})
