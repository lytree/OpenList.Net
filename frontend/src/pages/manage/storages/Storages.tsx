import { defineComponent, ref, onMounted } from "vue"
import { useRouter } from "vue-router"
import { UiAlert, UiButton, UiCard, UiIcon, UiTag, confirm, toast } from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { Delete, Edit, Plus, Refresh, VideoPause, VideoPlay } from "~/ui/icons"
import {
  deleteStorage,
  disableStorage,
  enableStorage,
  listStorages,
  loadAllStorages,
} from "~/api/admin"
import type { StorageWithDriver } from "~/api/types"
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
    const generation = ref(0)
    const loading = ref(false)
    const error = ref("")

    async function load() {
      loading.value = true
      error.value = ""
      const resp = await listStorages()
      loading.value = false
      if (resp.code !== 200) {
        error.value = resp.message
        return
      }
      generation.value++
      list.value = resp.data.content
    }
    onMounted(load)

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
            <VexColumn label={t("storages.common.status")} width={120}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as StorageWithDriver
                  const off = r.disabled || r.status === "disabled"
                  return (
                    <UiTag size="small" type={off ? "info" : "success"}>
                      {t(`storages.table_fields.status.${off ? "disabled" : "work"}`)}
                    </UiTag>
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
