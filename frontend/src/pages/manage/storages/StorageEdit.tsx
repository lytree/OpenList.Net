import { defineComponent, reactive, ref, computed } from "vue"
import { useRoute, useRouter } from "vue-router"
import {
  UiAlert,
  UiButton,
  UiCard,
  UiForm,
  UiFormField,
  UiIcon,
  UiInput,
  UiInputNumber,
  UiSelect,
  UiSelectOption,
  UiSwitch,
  toast,
} from "~/ui"
import { ArrowLeft } from "~/ui/icons"
import {
  createStorage,
  getDriverInfo,
  getStorage,
  listDrivers,
  updateStorage,
} from "~/api/admin"
import type {
  DriverInfo,
  DriverInfoItem,
  DriverMap,
  StorageWithDriver,
} from "~/api/types"
import DriverForm, { DRIVER_ALIAS } from "~/components/DriverForm"
import { t } from "~/i18n"

/**
 * 存储新增 / 编辑（M2 核心）。
 *
 * 关键分工（以 `StorageService` 后端为真源）：
 * - common 列表里命中 `TOP_LEVEL` 的字段（mount_path/order/remark/web_proxy/
 *   webdav_policy/enable_sign/extract_folder/order_by/order_direction）走
 *   `CreateStorageReq` 顶层；其余 common 项 + 全部 additional 项塞进 `addition`
 *   JSON（驱动挂载时反序列化为 ConfigItems）。`disabled` 是独立开关、不在 common。
 * - 编辑态回填因此也是**两条来源**：顶层字段读 storage 的列，其余读
 *   `storage.addition`。只读 addition 会让挂载路径/备注/排序/代理开关全部停在
 *   默认值（表现为「编辑时看不到已保存的信息」）；只读列则丢掉缓存有效期一类的
 *   通用项。两者缺一不可。
 */
const TOP_LEVEL = new Set([
  "mount_path",
  "order",
  "remark",
  "web_proxy",
  "webdav_policy",
  "enable_sign",
  "extract_folder",
  "order_by",
  "order_direction",
])
/** 这几个顶层字段在页面上单独渲染（更醒目的布局 + 必填标记），不再进 DriverForm。 */
const EXPLICIT = new Set(["mount_path", "order", "remark"])

function defaultValue(item: DriverInfoItem): unknown {
  const d = item.default
  switch (item.type) {
    case "bool":
      return d === "true"
    case "number":
    case "float":
      return d ? Number(d) : 0
    default:
      return d ?? ""
  }
}

/**
 * 把 addition JSON 里的原始值按字段类型归一。
 *
 * 不能直接塞进 formModel：老数据（Go 版 OpenList 写下的）里数字常是字符串
 * `"90"`、布尔也可能是 `"false"`，而 `UiSwitch` 走的是 `Boolean(value)` ——
 * `Boolean("false") === true`，开关会反着显示。数字同理，`UiInputNumber` 拿到
 * 字符串虽然能转，但值非法时会变成 NaN。
 */
function coerceValue(item: DriverInfoItem, raw: unknown): unknown {
  switch (item.type) {
    case "bool":
      return raw === true || raw === "true" || raw === 1 || raw === "1"
    case "number":
    case "float": {
      if (raw === "" || raw === null || raw === undefined) return 0
      const n = Number(raw)
      return Number.isFinite(n) ? n : defaultValue(item)
    }
    default:
      return raw === null || raw === undefined ? "" : String(raw)
  }
}

export default defineComponent({
  name: "StorageEditPage",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const editId = computed<number | null>(() => {
      const id = (route.params as Record<string, string>).id
      return id ? Number(id) : null
    })

    const drivers = ref<DriverMap>({})
    const driver = ref<string>("")
    const info = ref<DriverInfo | null>(null)
    const formModel = reactive<Record<string, unknown>>({})
    const disabled = ref(false)
    const loading = ref(false)
    const saving = ref(false)
    const loadError = ref("")

    function applyDefaults(d: DriverInfo) {
      for (const k of Object.keys(formModel)) delete formModel[k]
      for (const item of d.common) formModel[item.name] = defaultValue(item)
      for (const item of d.additional) formModel[item.name] = defaultValue(item)
    }

    async function ensureInfo(name: string): Promise<DriverInfo | null> {
      if (drivers.value[name]) return drivers.value[name]
      const resp = await getDriverInfo(name)
      if (resp.code !== 200) {
        loadError.value = resp.message
        return null
      }
      drivers.value[name] = resp.data
      return resp.data
    }

    /**
     * 把已保存的存储回填进表单。
     *
     * 前半段是 `x_storages` 的独立列（即 `TOP_LEVEL`，`buildAddition` 不会把它们
     * 写进 addition），后半段才是 addition 里的通用项 + 驱动扩展项。漏掉前半段
     * 就是「编辑页全是默认值、看不到已保存信息」那个 bug。
     */
    function hydrate(st: StorageWithDriver, d: DriverInfo) {
      formModel["mount_path"] = st.mount_path ?? ""
      formModel["order"] = st.order ?? 0
      formModel["remark"] = st.remark ?? ""
      formModel["web_proxy"] = Boolean(st.web_proxy)
      formModel["webdav_policy"] = st.webdav_policy ?? ""
      formModel["enable_sign"] = Boolean(st.enable_sign)
      formModel["extract_folder"] = st.extract_folder ?? ""
      formModel["order_by"] = st.order_by ?? ""
      formModel["order_direction"] = st.order_direction ?? ""

      let addition: Record<string, unknown> = {}
      try {
        addition = JSON.parse(st.addition || "{}")
      } catch {
        /* 旧数据非法 JSON 时忽略，按默认值呈现 */
      }
      for (const item of [...d.common, ...d.additional]) {
        if (TOP_LEVEL.has(item.name)) continue
        if (!(item.name in addition)) continue
        formModel[item.name] = coerceValue(item, addition[item.name])
      }
    }

    /**
     * 切换驱动：拉取驱动信息并重置为该驱动的默认值。
     *
     * 这里刻意**不用 `watch(driver, …)`**：编辑态回填时 `driver.value = st.driver`
     * 也会触发 watcher，而 watcher 的 job 排在微任务里，会在 init 回填之后执行
     * `applyDefaults()`，把刚填好的值又抹回默认值。
     */
    async function selectDriver(name: string) {
      if (!name) return
      const d = await ensureInfo(name)
      // 连点两个驱动时，先发的请求可能后返回；只认当前选中的那个。
      if (!d || driver.value !== name) return
      info.value = d
      applyDefaults(d)
    }

    async function init() {
      loading.value = true
      loadError.value = ""
      try {
        const resp = await listDrivers()
        if (resp.code !== 200) {
          loadError.value = resp.message
          return
        }
        drivers.value = resp.data

        if (editId.value != null) {
          const s = await getStorage(editId.value)
          if (s.code !== 200) {
            loadError.value = s.message
            return
          }
          const st: StorageWithDriver = s.data
          const d = await ensureInfo(st.driver)
          if (!d) return
          driver.value = st.driver
          disabled.value = st.disabled
          info.value = d
          applyDefaults(d)
          hydrate(st, d)
        } else if (Object.keys(resp.data).length) {
          driver.value = Object.keys(resp.data)[0]
          await selectDriver(driver.value)
        }
      } finally {
        loading.value = false
      }
    }

    function buildAddition(d: DriverInfo): string {
      const obj: Record<string, unknown> = {}
      for (const item of d.common) {
        if (!TOP_LEVEL.has(item.name)) obj[item.name] = formModel[item.name]
      }
      for (const item of d.additional) obj[item.name] = formModel[item.name]
      return JSON.stringify(obj)
    }

    async function onSave() {
      if (!info.value || !driver.value) return
      const req = {
        id: editId.value ?? undefined,
        mount_path: String(formModel["mount_path"] ?? ""),
        driver: driver.value,
        order: Number(formModel["order"] ?? 0),
        remark: (formModel["remark"] as string) || null,
        disabled: disabled.value,
        web_proxy: Boolean(formModel["web_proxy"]),
        webdav_policy: (formModel["webdav_policy"] as string) || null,
        enable_sign: Boolean(formModel["enable_sign"]),
        extract_folder: (formModel["extract_folder"] as string) || null,
        order_by: (formModel["order_by"] as string) || null,
        order_direction: (formModel["order_direction"] as string) || null,
        addition: buildAddition(info.value),
      }
      saving.value = true
      const resp = editId.value != null ? await updateStorage(req) : await createStorage(req)
      saving.value = false
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t(editId.value != null ? "global.update_success" : "global.save_success"))
      await router.push("/@manage/storages")
    }

    const driverOptions = computed(() => Object.keys(drivers.value).sort())
    const driverLabel = (name: string) => {
      const mapped = t(`drivers.drivers.${name}`)
      return mapped !== `drivers.drivers.${name}` ? mapped : name
    }
    const commonForForm = computed(() =>
      info.value ? info.value.common.filter((i) => !EXPLICIT.has(i.name)) : [],
    )

    /** 驱动告警取 drivers.config.<driver>.alert 的译文，缺译文时回退后端原文。 */
    function driverAlert(): string {
      const raw = info.value?.config.alert ?? ""
      const name = DRIVER_ALIAS[driver.value] ?? driver.value
      const key = `drivers.config.${name}.alert`
      const mapped = t(key)
      return (mapped !== key ? mapped : raw).split("|")[0]
    }

    init()

    return () => {
      if (loading.value) {
        return <UiAlert type="info" showIcon={true} title={t("global.loading")} />
      }
      if (loadError.value) {
        return <UiAlert type="error" showIcon={true} title={loadError.value} closable={false} />
      }
      return (
        <div class="ol-manage-page">
          <UiCard shadow="never">
            <div class="ol-manage-toolbar">
              <UiButton text={true} onClick={() => router.push("/@manage/storages")}>
                <UiIcon>
                  <ArrowLeft />
                </UiIcon>
                {t("global.back")}
              </UiButton>
              <h2 class="ol-manage-h2">{t(editId.value != null ? "global.edit" : "global.add")}</h2>
            </div>

            {info.value?.config.no_upload && (
              <UiAlert type="warning" title={t("storages.common.no_upload")} closable={false} />
            )}
            {info.value?.config.alert && (
              <UiAlert
                type="warning"
                showIcon={true}
                title={driverAlert()}
                closable={false}
              />
            )}

            <UiForm labelWidth="220px" labelPosition="right">
              <UiFormField label={t("storages.common.driver")}>
                <UiSelect
                  modelValue={driver.value}
                  disabled={editId.value != null}
                  onUpdate:modelValue={(v: string | number | boolean) => {
                    driver.value = v as string
                    void selectDriver(v as string)
                  }}
                >
                  {driverOptions.value.map((name) => (
                    <UiSelectOption key={name} label={driverLabel(name)} value={name} />
                  ))}
                </UiSelect>
              </UiFormField>
              <UiFormField label={t("storages.common.mount_path")} required={true}>
                <UiInput
                  modelValue={String(formModel["mount_path"] ?? "")}
                  onUpdate:modelValue={(v: string) => (formModel["mount_path"] = v)}
                />
              </UiFormField>
              <UiFormField label={t("storages.common.order")}>
                <UiInputNumber
                  modelValue={Number(formModel["order"] ?? 0)}
                  onUpdate:modelValue={(v: number | undefined) => (formModel["order"] = v ?? 0)}
                />
              </UiFormField>
              <UiFormField label={t("storages.common.remark")}>
                <UiInput
                  modelValue={(formModel["remark"] as string) ?? ""}
                  onUpdate:modelValue={(v: string) => (formModel["remark"] = v)}
                />
              </UiFormField>
              <UiFormField label={t("storages.common.storage_disabled")}>
                <UiSwitch
                  modelValue={disabled.value}
                  onUpdate:modelValue={(v: boolean | string | number) => (disabled.value = Boolean(v))}
                />
              </UiFormField>
            </UiForm>

            {info.value && (
              <>
                <h3 class="ol-manage-section">{t("storages.common.common_section")}</h3>
                <DriverForm
                  driver={driver.value}
                  items={commonForForm.value}
                  model={formModel}
                  onChange={(name: string, value: unknown) => (formModel[name] = value)}
                />
                <h3 class="ol-manage-section">{t("storages.common.additional_section")}</h3>
                <DriverForm
                  driver={driver.value}
                  items={info.value.additional}
                  model={formModel}
                  onChange={(name: string, value: unknown) => (formModel[name] = value)}
                />
              </>
            )}

            <div class="ol-manage-form-actions">
              <UiButton onClick={() => router.push("/@manage/storages")}>
                {t("global.cancel")}
              </UiButton>
              <UiButton type="primary" loading={saving.value} onClick={onSave}>
                {t(editId.value != null ? "global.update" : "global.save")}
              </UiButton>
            </div>
          </UiCard>
        </div>
      )
    }
  },
})
