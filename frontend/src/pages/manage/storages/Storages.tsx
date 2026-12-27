import { defineComponent, ref, onMounted } from "vue"
import { useRouter } from "vue-router"
import { UiAlert, UiButton, UiCard, UiIcon, UiTag, confirm, toast } from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { Delete, Edit, Plus, Refresh, VideoPause, VideoPlay } from "~/ui/icons"
import {
  deleteStorage,
  disableStorage,
  enableStorage,
  listStorageRuntime,
  listStorages,
  loadAllStorages,
} from "~/api/admin"
import type { StorageRuntimeSnapshot, StorageWithDriver } from "~/api/types"
import { formatTime } from "~/utils/format"
import { t } from "~/i18n"
import CapacityCell from "./CapacityCell"

/**
 * 存储管理列表（M2 首个模块）。
 *
 * 表格列来自 `StorageWithDriver`；操作＝编辑 / 启用·禁用 / 删除。
 * 后端 `GET /admin/storage/list` 返回 `{ content, total }`。
 */
export default defineComponent({
  name: "StoragesPage",
  setup() {
    const router = useRouter()
    const list = ref<StorageWithDriver[]>([])
    const runtime = ref<Record<number, StorageRuntimeSnapshot>>({})
    const generation = ref(0)
    const loading = ref(false)
    const error = ref("")

    async function load() {
      loading.value = true
      error.value = ""
      const [resp, runtimeResp] = await Promise.all([listStorages(), listStorageRuntime()])
      loading.value = false
      if (resp.code !== 200) {
        error.value = resp.message
        return
      }
      if (runtimeResp.code !== 200) {
        error.value = runtimeResp.message
        runtime.value = {}
      } else {
        runtime.value = Object.fromEntries(
          (runtimeResp.data ?? []).map((item) => [item.storageId, item]),
        )
      }
      generation.value++
      list.value = resp.data.content
    }
    onMounted(load)

    function reasonText(code?: string | null): string {
      if (!code) return ""
      const key = `storages.runtime.reason_codes.${code}`
      const text = t(key)
      return text === key ? code : text
    }

    function mountTagType(state: string): "success" | "info" | "danger" | "warning" {
      if (state === "mounted") return "success"
      if (state === "pending") return "info"
      if (state === "failed") return "danger"
      return "warning"
    }

    function runtimeReason(snapshot?: StorageRuntimeSnapshot): string {
      if (!snapshot) return ""
      if (snapshot.mountState === "failed" && snapshot.mountReasonCode) {
        return reasonText(snapshot.mountReasonCode)
      }
      if (snapshot.lastAccessState === "failed" && snapshot.reasonCode) {
        return reasonText(snapshot.reasonCode)
      }
      return ""
    }

    async function onDelete(row: StorageWithDriver) {
      if (
        !(await confirm({
          title: t("global.delete"),
          description: t("global.delete_confirm", { name: row.mount_path }),
          danger: true,
        }))
      )
        return
      const resp = await deleteStorage(row.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("global.delete_success"))
      await load()
    }

    async function onToggle(row: StorageWithDriver) {
      const resp = row.disabled ? await enableStorage(row.id) : await disableStorage(row.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      await load()
    }

    async function onReloadAll() {
      const resp = await loadAllStorages()
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("storages.other.start_load_success"))
      await load()
    }

    return () => (
      <div class="ol-manage-page">
        <UiCard shadow="never">
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("manage.sidemenu.storages")}</h2>
            <div class="ol-manage-actions">
              <UiButton size="small" onClick={onReloadAll}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("storages.other.load_all")}
              </UiButton>
              <UiButton
                size="small"
                type="primary"
                onClick={() => router.push("/@manage/storages/edit")}
              >
                <UiIcon>
                  <Plus />
                </UiIcon>
                {t("global.add")}
              </UiButton>
            </div>
          </div>

          {error.value && (
            <UiAlert type="error" showIcon={true} title={error.value} closable={false} />
          )}

          <VexTable data={list.value} size="small" style={{ width: "100%" }}>
            <VexColumn
              label={t("storages.common.mount_path")}
              prop="mount_path"
              minWidth={160}
            />
            <VexColumn label={t("storages.common.driver")} width={150}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  return <UiTag size="small" type="info">{r.driver_name || r.driver}</UiTag>
                },
              }}
            </VexColumn>
            <VexColumn label={t("storages.capacity.title")} minWidth={245}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  return r.disabled || r.status === "disabled" ? "—" :
                    <CapacityCell key={`${generation.value}-${r.id}`} id={r.id} />
                },
              }}
            </VexColumn>
            <VexColumn label={t("storages.common.order")} prop="order" width={80} />
            <VexColumn label={t("storages.runtime.config")} width={90}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  const rt = runtime.value[r.id]
                  const enabled = rt ? rt.enabled : !r.disabled
                  return (
                    <UiTag size="small" type={enabled ? "success" : "info"}>
                      {t(`storages.runtime.${enabled ? "enabled" : "disabled"}`)}
                    </UiTag>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("storages.runtime.mount")} width={130}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  const rt = runtime.value[r.id]
                  if (!rt) return <span class="ol-muted">-</span>
                  return (
                    <UiTag size="small" type={mountTagType(rt.mountState)}>
                      {t(`storages.runtime.mount_state.${rt.mountState}`)}
                    </UiTag>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("storages.runtime.access")} width={150}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  const rt = runtime.value[r.id]
                  if (!rt) return <span class="ol-muted">-</span>
                  const state = rt.lastAccessState
                  return (
                    <div class="ol-media-manage-state">
                      <UiTag
                        size="small"
                        type={state === "ok" ? "success" : state === "failed" ? "danger" : "info"}
                      >
                        {t(`storages.runtime.access_state.${state}`)}
                      </UiTag>
                      {rt.checkedAt && (
                        <span class="ol-field-help" title={rt.checkedAt}>
                          {formatTime(rt.checkedAt)}
                        </span>
                      )}
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("storages.runtime.reason")} minWidth={130}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  const text = runtimeReason(runtime.value[r.id])
                  return text ? (
                    <span class="ol-field-help">{text}</span>
                  ) : (
                    <span class="ol-muted">-</span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn
              label={t("storages.common.remark")}
              prop="remark"
              minWidth={140}
              showOverflowTooltip={true}
            />
            <VexColumn label={t("global.operations")} width={210} align="center">
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  return (
                    <div class="ol-manage-row-ops">
                      <UiButton
                        size="small"
                        text={true}
                        type="primary"
                        onClick={() => router.push(`/@manage/storages/edit/${r.id}`)}
                      >
                        <UiIcon>
                          <Edit />
                        </UiIcon>
                        {t("global.edit")}
                      </UiButton>
                      <UiButton size="small" text={true} onClick={() => onToggle(r)}>
                        <UiIcon>{r.disabled ? <VideoPlay /> : <VideoPause />}</UiIcon>
                        {r.disabled ? t("global.enable") : t("global.disable")}
                      </UiButton>
                      <UiButton
                        size="small"
                        text={true}
                        type="danger"
                        onClick={() => onDelete(r)}
                      >
                        <UiIcon>
                          <Delete />
                        </UiIcon>
                        {t("global.delete")}
                      </UiButton>
                    </div>
                  )
                },
              }}
            </VexColumn>
          </VexTable>
        </UiCard>
      </div>
    )
  },
})
