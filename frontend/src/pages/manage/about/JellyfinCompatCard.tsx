import { computed, defineComponent, onMounted, ref } from "vue"
import {
  UiAlert,
  UiButton,
  UiCard,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiEmpty,
  UiForm,
  UiFormField,
  UiIcon,
  UiInput,
  UiSelect,
  UiSelectOption,
  UiTag,
  confirm,
  toast,
} from "~/ui"
import { CopyDocument, Delete, Edit, Plus, Refresh } from "~/ui/icons"
import { formatTime } from "~/utils/format"
import { t } from "~/i18n"
import {
  createJellyfinClient,
  deleteJellyfinClient,
  getJellyfinStatus,
  listJellyfinClients,
  listJellyfinRequests,
  updateJellyfinClient,
  type JellyfinClientInput,
  type JellyfinClientRecord,
  type JellyfinCompatStatus,
  type JellyfinRequestEntry,
} from "~/api/jellyfin"
import "~/styles/jellyfin-extra.scss"

function emptyForm(): JellyfinClientInput {
  return {
    client: "",
    version: "",
    platform: "",
    device: "",
    sample: "",
    serverCommit: "",
    result: "partial",
    steps: "",
    notes: "",
  }
}

function resultLabel(result: string): string {
  if (result === "passed") return t("jellyfin.result_passed")
  if (result === "failed") return t("jellyfin.result_failed")
  return t("jellyfin.result_partial")
}

function resultTagType(result: string): "success" | "danger" | "warning" {
  if (result === "passed") return "success"
  if (result === "failed") return "danger"
  return "warning"
}

/**
 * 管理台「关于」页的 Jellyfin 兼容性卡片（0.9.3）。
 *
 * 三件事必须一眼能看到：
 * 1. 实验开关是否真的挂上了 `/jellyfin`（读服务端进程内状态，不看环境变量）；
 * 2. 服务地址与「限制 / 回退」口径 —— 缺真机全流程验证时保持实验性；
 * 3. 客户端验证记录（只有 passed 才列为已验证）与最近脱敏请求（便于定位失败步骤）。
 */
export default defineComponent({
  name: "JellyfinCompatCard",
  setup() {
    const status = ref<JellyfinCompatStatus | null>(null)
    const clients = ref<JellyfinClientRecord[]>([])
    const requests = ref<JellyfinRequestEntry[]>([])
    const loading = ref(false)
    const error = ref("")

    const dialogOpen = ref(false)
    const editing = ref<JellyfinClientRecord | null>(null)
    const saving = ref(false)
    const form = ref<JellyfinClientInput>(emptyForm())

    const verifiedCount = computed(() => clients.value.filter((c) => c.result === "passed").length)
    const approvedSummary = computed(() =>
      t("jellyfin.clients_approved", { verified: verifiedCount.value, total: clients.value.length }),
    )

    async function load() {
      if (loading.value) return
      loading.value = true
      error.value = ""
      try {
        const [statusResp, clientsResp, requestsResp] = await Promise.all([
          getJellyfinStatus(),
          listJellyfinClients(),
          listJellyfinRequests(20),
        ])
        if (statusResp.code !== 200 || !statusResp.data) {
          error.value = t("jellyfin.load_failed", {
            msg: statusResp.message || t("jellyfin.unknown_error"),
          })
          return
        }
        status.value = statusResp.data
        if (clientsResp.code === 200) clients.value = clientsResp.data ?? []
        if (requestsResp.code === 200) requests.value = requestsResp.data ?? []
      } catch (err) {
        error.value = t("jellyfin.load_failed", {
          msg: err instanceof Error ? err.message : t("jellyfin.unknown_error"),
        })
      } finally {
        loading.value = false
      }
    }

    async function copyBaseUrl() {
      const url = status.value?.baseUrl
      if (!url) return
      try {
        await navigator.clipboard.writeText(url)
        toast.success(t("jellyfin.copied"))
      } catch {
        toast.warning(t("jellyfin.copy_failed"))
      }
    }

    function openCreate() {
      editing.value = null
      form.value = emptyForm()
      dialogOpen.value = true
    }

    function openEdit(record: JellyfinClientRecord) {
      editing.value = record
      form.value = {
        client: record.client,
        version: record.version,
        platform: record.platform,
        device: record.device,
        sample: record.sample,
        serverCommit: record.serverCommit,
        result: record.result || "partial",
        steps: record.steps,
        notes: record.notes ?? "",
      }
      dialogOpen.value = true
    }

    async function save() {
      if (saving.value) return
      const input = form.value
      if (!input.client.trim() || !input.version.trim()) {
        toast.warning(t("jellyfin.required"))
        return
      }
      if (input.result === "passed" && !input.steps.trim()) {
        toast.warning(t("jellyfin.steps_required"))
        return
      }
      saving.value = true
      try {
        const resp = editing.value
          ? await updateJellyfinClient(editing.value.id, input)
          : await createJellyfinClient(input)
        if (resp.code !== 200) {
          toast.error(
            t("jellyfin.client_save_failed", {
              msg: resp.message || t("jellyfin.unknown_error"),
            }),
          )
          return
        }
        toast.success(t("jellyfin.client_saved"))
        dialogOpen.value = false
        await load()
      } catch (err) {
        toast.error(
          t("jellyfin.client_save_failed", {
            msg: err instanceof Error ? err.message : t("jellyfin.unknown_error"),
          }),
        )
      } finally {
        saving.value = false
      }
    }

    async function remove(record: JellyfinClientRecord) {
      const ok = await confirm({
        title: t("jellyfin.client_delete_confirm_title"),
        description: t("jellyfin.client_delete_confirm_body", {
          client: record.client,
          version: record.version,
        }),
        confirmText: t("jellyfin.delete"),
        cancelText: t("jellyfin.cancel"),
        danger: true,
      })
      if (!ok) return
      try {
        const resp = await deleteJellyfinClient(record.id)
        if (resp.code !== 200) {
          toast.error(
            t("jellyfin.client_delete_failed", {
              msg: resp.message || t("jellyfin.unknown_error"),
            }),
          )
          return
        }
        toast.success(t("jellyfin.client_deleted"))
        await load()
      } catch (err) {
        toast.error(
          t("jellyfin.client_delete_failed", {
            msg: err instanceof Error ? err.message : t("jellyfin.unknown_error"),
          }),
        )
      }
    }

    onMounted(() => void load())

    return () => (
      <UiCard shadow="never" class="ol-jf-card" v-loading={loading.value}>
        <div class="ol-manage-toolbar">
          <h2 class="ol-manage-h2 ol-jf-title">
            <span>{t("jellyfin.title")}</span>
            {status.value && (
              <UiTag size="small" type={status.value.enabled ? "success" : "info"}>
                {status.value.enabled ? t("jellyfin.state_on") : t("jellyfin.state_off")}
              </UiTag>
            )}
            <UiTag size="small" type="warning">{t("jellyfin.experimental")}</UiTag>
          </h2>
          <div class="ol-manage-actions">
            <UiButton size="small" loading={loading.value} onClick={() => void load()}>
              <UiIcon>
                <Refresh />
              </UiIcon>
              {t("jellyfin.refresh")}
            </UiButton>
          </div>
        </div>

        {error.value && (
          <UiAlert
            type="error"
            showIcon={true}
            closable={false}
            class="ol-about-alert"
            title={error.value}
          />
        )}

        {status.value && (
          <>
            <div class="ol-jf-rows">
              <div class="ol-jf-row">
                <span class="ol-jf-key">{t("jellyfin.row_base_url")}</span>
                <span class="ol-jf-val ol-jf-url-row">
                  <code class="ol-jf-url">{status.value.baseUrl}</code>
                  <UiButton size="small" onClick={() => void copyBaseUrl()}>
                    <UiIcon>
                      <CopyDocument />
                    </UiIcon>
                    {t("jellyfin.copy")}
                  </UiButton>
                </span>
              </div>
              <div class="ol-jf-row">
                <span class="ol-jf-key">{t("jellyfin.row_switch")}</span>
                <span class="ol-jf-val">
                  {status.value.enabled ? t("jellyfin.switch_on_hint") : t("jellyfin.switch_off_hint")}
                </span>
              </div>
              <div class="ol-jf-row">
                <span class="ol-jf-key">{t("jellyfin.row_version")}</span>
                <span class="ol-jf-val">
                  {status.value.version || "-"}
                  {status.value.commit ? ` · #${status.value.commit.slice(0, 10)}` : ""}
                </span>
              </div>
              <div class="ol-jf-row">
                <span class="ol-jf-key">{t("jellyfin.row_sessions")}</span>
                <span class="ol-jf-val">{status.value.sessionCount}</span>
              </div>
            </div>

            <section class="ol-jf-limits">
              <h3 class="ol-about-h3">{t("jellyfin.limits_title")}</h3>
              <ul class="ol-jf-limit-list">
                <li>{t("jellyfin.limit_scope")}</li>
                <li>{t("jellyfin.limit_auth")}</li>
                <li>{t("jellyfin.limit_playback")}</li>
                <li>{t("jellyfin.limit_rollback")}</li>
              </ul>
            </section>

            <section class="ol-jf-section">
              <div class="ol-jf-section-head">
                <div class="ol-jf-section-title">
                  <h3 class="ol-about-h3">{t("jellyfin.clients_title")}</h3>
                  <span class="ol-jf-note">{approvedSummary.value}</span>
                </div>
                <UiButton size="small" onClick={openCreate}>
                  <UiIcon>
                    <Plus />
                  </UiIcon>
                  {t("jellyfin.client_add")}
                </UiButton>
              </div>
              <p class="ol-jf-note ol-jf-note-block">{t("jellyfin.clients_note")}</p>
              {clients.value.length === 0 ? (
                <UiEmpty description={t("jellyfin.clients_empty")} />
              ) : (
                <div class="ol-jf-clients">
                  {clients.value.map((record) => (
                    <div key={record.id} class="ol-jf-client">
                      <div class="ol-jf-client-head">
                        <strong class="ol-jf-client-name">{record.client}</strong>
                        <span class="ol-jf-client-ver">{record.version}</span>
                        <UiTag size="small" type={resultTagType(record.result)}>
                          {resultLabel(record.result)}
                        </UiTag>
                        <span class="ol-jf-spacer" />
                        <UiButton size="small" onClick={() => openEdit(record)}>
                          <UiIcon>
                            <Edit />
                          </UiIcon>
                          {t("global.edit")}
                        </UiButton>
                        <UiButton size="small" onClick={() => void remove(record)}>
                          <UiIcon>
                            <Delete />
                          </UiIcon>
                          {t("global.delete")}
                        </UiButton>
                      </div>
                      <div class="ol-jf-client-meta">
                        <span>
                          {t("jellyfin.row_platform")}:{" "}
                          {[record.platform, record.device].filter(Boolean).join(" · ") || "-"}
                        </span>
                        <span>
                          {t("jellyfin.row_sample")}: {record.sample || "-"}
                        </span>
                        <span>
                          {t("jellyfin.row_commit")}:{" "}
                          {record.serverCommit ? record.serverCommit.slice(0, 10) : "-"}
                        </span>
                        <span>
                          {t("jellyfin.row_verified_at")}: {formatTime(record.verifiedAt, "-")}
                        </span>
                      </div>
                      <pre class="ol-jf-steps">{record.steps || "-"}</pre>
                      {record.notes && <p class="ol-jf-notes">{record.notes}</p>}
                    </div>
                  ))}
                </div>
              )}
            </section>

            <section class="ol-jf-section">
              <div class="ol-jf-section-head">
                <h3 class="ol-about-h3">{t("jellyfin.requests_title")}</h3>
              </div>
              <p class="ol-jf-note ol-jf-note-block">{t("jellyfin.requests_note")}</p>
              {requests.value.length === 0 ? (
                <UiEmpty description={t("jellyfin.requests_empty")} />
              ) : (
                <div class="ol-jf-requests">
                  <table class="ol-jf-table">
                    <thead>
                      <tr>
                        <th>{t("jellyfin.col_time")}</th>
                        <th>{t("jellyfin.col_method")}</th>
                        <th>{t("jellyfin.col_path")}</th>
                        <th>{t("jellyfin.col_status")}</th>
                        <th>{t("jellyfin.col_duration")}</th>
                      </tr>
                    </thead>
                    <tbody>
                      {requests.value.map((entry, index) => (
                        <tr key={`${entry.time}-${index}`} class={entry.failed ? "is-failed" : ""}>
                          <td>{formatTime(entry.time, "-")}</td>
                          <td>{entry.method}</td>
                          <td class="ol-jf-path" title={entry.path}>
                            {entry.path}
                          </td>
                          <td>{entry.status}</td>
                          <td>{entry.durationMs} ms</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </section>
          </>
        )}

        <UiDialog
          open={dialogOpen.value}
          onOpenChange={(open: boolean) => (dialogOpen.value = open)}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "620px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {editing.value ? t("jellyfin.client_edit") : t("jellyfin.client_add")}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <UiForm labelWidth="150px">
                  <UiFormField label={t("jellyfin.field_client")} required={true}>
                    <UiInput
                      modelValue={form.value.client}
                      placeholder={t("jellyfin.field_client_placeholder")}
                      onUpdate:modelValue={(v: string) => (form.value.client = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("jellyfin.field_version")} required={true}>
                    <UiInput
                      modelValue={form.value.version}
                      placeholder={t("jellyfin.field_version_placeholder")}
                      onUpdate:modelValue={(v: string) => (form.value.version = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("jellyfin.field_platform")}>
                    <UiInput
                      modelValue={form.value.platform}
                      placeholder={t("jellyfin.field_platform_placeholder")}
                      onUpdate:modelValue={(v: string) => (form.value.platform = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("jellyfin.field_device")}>
                    <UiInput
                      modelValue={form.value.device}
                      placeholder={t("jellyfin.field_device_placeholder")}
                      onUpdate:modelValue={(v: string) => (form.value.device = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("jellyfin.field_sample")}>
                    <UiInput
                      modelValue={form.value.sample}
                      placeholder={t("jellyfin.field_sample_placeholder")}
                      onUpdate:modelValue={(v: string) => (form.value.sample = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("jellyfin.field_commit")}
                    description={t("jellyfin.field_commit_help")}
                  >
                    <UiInput
                      modelValue={form.value.serverCommit}
                      placeholder="0123456789abcdef"
                      onUpdate:modelValue={(v: string) => (form.value.serverCommit = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("jellyfin.field_result")} required={true}>
                    <UiSelect
                      modelValue={form.value.result}
                      onUpdate:modelValue={(v: string) => (form.value.result = v)}
                    >
                      <UiSelectOption value="partial" label={t("jellyfin.result_partial")} />
                      <UiSelectOption value="passed" label={t("jellyfin.result_passed")} />
                      <UiSelectOption value="failed" label={t("jellyfin.result_failed")} />
                    </UiSelect>
                  </UiFormField>
                  <UiFormField
                    label={t("jellyfin.field_steps")}
                    required={form.value.result === "passed"}
                    description={t("jellyfin.field_steps_help")}
                  >
                    <UiInput
                      type="textarea"
                      rows={4}
                      modelValue={form.value.steps}
                      placeholder={t("jellyfin.field_steps_placeholder")}
                      onUpdate:modelValue={(v: string) => (form.value.steps = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("jellyfin.field_notes")}>
                    <UiInput
                      type="textarea"
                      rows={2}
                      modelValue={form.value.notes}
                      placeholder={t("jellyfin.field_notes_placeholder")}
                      onUpdate:modelValue={(v: string) => (form.value.notes = v)}
                    />
                  </UiFormField>
                </UiForm>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("jellyfin.cancel")}</UiButton>
                </UiDialogClose>
                <UiButton variant="default" loading={saving.value} onClick={() => void save()}>
                  {t(saving.value ? "jellyfin.saving" : "jellyfin.save")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      </UiCard>
    )
  },
})
