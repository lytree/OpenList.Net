import { defineComponent, onMounted, ref } from "vue"
import { UiAlert, UiButton, UiCard, UiEmpty, UiIcon, UiTag, confirm, toast } from "~/ui"
import { Refresh, Upload } from "~/ui/icons"
import { t, locale } from "~/i18n"
import { getToken } from "~/api/client"
import {
  confirmPluginAction,
  confirmPluginInstall,
  getPluginSettings,
  listPlugins,
  newRequestId,
  previewPluginAction,
  previewPluginInstall,
  savePluginSettings,
  type PluginDescriptor,
  type PluginOverview,
  type PluginSettingFieldView,
  type PluginSettingsForm,
} from "~/api/plugins"
import "~/styles/plugins-extra.scss"

/**
 * 管理台 · 插件管理（/ @manage/plugins）。
 *
 * 首期覆盖插件 SDK 与宿主提供的全部管理动作：
 * - 查看运行版本、待生效版本、可回退版本、兼容性与脱敏错误；
 * - 上传插件包预检（列出能力、冲突与信任提示）→ 确认安装（待重启生效）；
 * - 启用 / 停用 / 回退 / 卸载：先展示影响预览，再凭预览确认提交；
 * - 按实例读写插件配置：敏感字段只写、不回显，提交空值表示未改动。
 */
export default defineComponent({
  name: "PluginsPage",
  setup() {
    const overview = ref<PluginOverview | null>(null)
    const loading = ref(true)
    const error = ref("")
    const busy = ref("")
    const uploadBusy = ref(false)
    const fileInput = ref<HTMLInputElement | null>(null)
    type PendingCommand =
      | { kind: "install"; pluginId: string; previewId: string; requestId: string; session: string }
      | { kind: "action"; pluginId: string; action: string; previewId: string; requestId: string; session: string }
    const unresolved = ref<PendingCommand | null>(null)
    const retryBusy = ref(false)

    const editing = ref<string | null>(null)
    const settingsForm = ref<PluginSettingsForm | null>(null)
    const settingsValues = ref<Record<string, string>>({})
    const settingsLoading = ref(false)

    const lang = () => (locale.value || "zh-CN").toLowerCase().startsWith("en") ? "en-US" : "zh-CN"

    async function load() {
      loading.value = true
      error.value = ""
      const resp = await listPlugins()
      loading.value = false
      if (resp.code !== 200 || !resp.data) {
        error.value = resp.message || t("plugins.load_failed")
        return
      }
      overview.value = resp.data
    }

    function statusType(status: string): "success" | "info" | "warning" | "danger" {
      switch (status) {
        case "loaded":
          return "success"
        case "pendingRestart":
          return "warning"
        case "disabled":
        case "skipped":
          return "info"
        default:
          return "danger"
      }
    }

    function statusText(status: string): string {
      const key = `plugins.status_${status}`
      const text = t(key)
      return text === key ? status : text
    }

    // A lost/5xx response is not evidence of rejection. Keep the exact
    // approved tuple and let the user retry that same request ID, not a new
    // mutation. The authoritative list remains independently refreshable.
    async function finishCommand(command: PendingCommand) {
      if (command.session !== getToken()) {
        unresolved.value = null
        toast.error(t("plugins.session_changed"))
        await load()
        return
      }
      try {
        const response = command.kind === "install"
          ? await confirmPluginInstall(command.previewId, command.requestId)
          : await confirmPluginAction(command.pluginId, command.action, command.previewId, command.requestId)
        if (response.code === 200 && response.data) {
          unresolved.value = null
          toast.success(response.data.message || t("plugins.action_done"))
          if (editing.value === command.pluginId) await closeSettings()
          await load()
          return
        }
        if (response.code === undefined || response.code === -1 || response.code >= 500 ||
            response.code === 200) {
          unresolved.value = command
          toast.error(t("plugins.confirm_unknown"))
          await load()
          return
        }
        unresolved.value = null
        toast.error(response.message || t("plugins.action_failed"))
        await load()
      } catch {
        unresolved.value = command
        toast.error(t("plugins.confirm_unknown"))
      }
    }

    async function retryCommand() {
      if (!unresolved.value || retryBusy.value || busy.value || uploadBusy.value) return
      retryBusy.value = true
      try { await finishCommand(unresolved.value) }
      finally { retryBusy.value = false }
    }

    async function onFileSelected(event: Event) {
      const input = event.target as HTMLInputElement
      const file = input.files?.[0]
      input.value = ""
      if (!file || unresolved.value || busy.value || uploadBusy.value) return
      uploadBusy.value = true
      try {
        const resp = await previewPluginInstall(file)
        if (resp.code !== 200 || !resp.data) {
          toast.error(resp.message || t("plugins.preview_failed"))
          return
        }
        const preview = resp.data
        const lines = [
          `${t("plugins.package")}: ${preview.displayName || preview.pluginId} ${preview.version}`,
          preview.isUpgrade && preview.upgradeFromVersion
            ? `${t("plugins.upgrade_from")} ${preview.upgradeFromVersion} → ${preview.version}`
            : "",
          ...preview.capabilities.map((c) => `· ${c.type}/${c.providerId} (v${c.contractVersion})`),
          ...preview.issues.map((i) => `${i.isError ? "✗" : "!"} ${i.message}`),
          "",
          preview.trustNotice,
        ].filter(Boolean)
        if (!preview.valid) {
          toast.error(preview.issues.filter((i) => i.isError).map((i) => i.message).join("; ") || t("plugins.package_invalid"))
          return
        }
        const ok = await confirm({
          title: t("plugins.install_confirm"),
          description: lines.join("\n"),
          danger: false,
          confirmText: t("global.confirm"),
          cancelText: t("global.cancel"),
        })
        if (!ok) return
        const command: PendingCommand = { kind: "install", pluginId: preview.pluginId,
          previewId: preview.previewId, requestId: newRequestId(), session: getToken() }
        await finishCommand(command)
      } finally {
        uploadBusy.value = false
      }
    }

    async function runAction(plugin: PluginDescriptor, action: string, version?: string) {
      if (busy.value || uploadBusy.value || unresolved.value || retryBusy.value) return
      busy.value = `${plugin.id}:${action}`
      try {
        const previewResp = await previewPluginAction(plugin.id, action, version)
        if (previewResp.code !== 200 || !previewResp.data) {
          toast.error(previewResp.message || t("plugins.action_failed"))
          return
        }
        const preview = previewResp.data
        const description = [
          plugin.name,
          ...preview.affects,
          ...preview.warnings,
        ].map((line) => `· ${line}`).join("\n")
        const ok = await confirm({
          title: t("plugins.action_confirm"),
          description,
          danger: action === "uninstall" || action === "rollback",
          confirmText: t("global.confirm"),
          cancelText: t("global.cancel"),
        })
        if (!ok) return
        const command: PendingCommand = { kind: "action", pluginId: plugin.id, action,
          previewId: preview.previewId, requestId: newRequestId(), session: getToken() }
        await finishCommand(command)
      } finally {
        busy.value = ""
      }
    }

    async function openSettings(plugin: PluginDescriptor) {
      if (editing.value === plugin.id) {
        await closeSettings()
        return
      }
      editing.value = plugin.id
      settingsForm.value = null
      settingsLoading.value = true
      const resp = await getPluginSettings(plugin.id, "default", lang())
      settingsLoading.value = false
      if (resp.code !== 200 || !resp.data) {
        toast.error(resp.message || t("plugins.settings_load_failed"))
        editing.value = null
        return
      }
      settingsForm.value = resp.data
      const values: Record<string, string> = {}
      for (const field of resp.data.fields) {
        values[field.key] = field.sensitive ? "" : field.value ?? ""
      }
      settingsValues.value = values
    }

    async function closeSettings() {
      editing.value = null
      settingsForm.value = null
      settingsValues.value = {}
    }

    async function saveSettings() {
      const form = settingsForm.value
      if (!form || busy.value || unresolved.value || uploadBusy.value || retryBusy.value) return
      busy.value = `settings:${form.pluginId}`
      try {
        const resp = await savePluginSettings(form.pluginId, form.instanceId, settingsValues.value, form.revision, lang())
        if (resp.code !== 200 || !resp.data) {
          toast.error(resp.message || t("plugins.settings_save_failed"))
          return
        }
        settingsForm.value = resp.data.form
        const values: Record<string, string> = {}
        for (const field of resp.data.form.fields) {
          values[field.key] = field.sensitive ? "" : field.value ?? ""
        }
        settingsValues.value = values
        toast.success(resp.data.requiresRestart ? t("plugins.settings_saved_restart") : t("plugins.settings_saved"))
        await load()
      } finally {
        busy.value = ""
      }
    }

    function setFieldValue(key: string, value: string) {
      settingsValues.value = { ...settingsValues.value, [key]: value }
    }

    function renderField(field: PluginSettingFieldView) {
      const value = settingsValues.value[field.key] ?? ""
      if (field.options && field.options.length > 0) {
        return (
          <select
            class="ol-plugins-input"
            value={value}
            onChange={(e: Event) => setFieldValue(field.key, (e.target as HTMLSelectElement).value)}
          >
            <option value="">-</option>
            {field.options.map((opt) => (
              <option value={opt.value}>{opt.label?.[lang()] || opt.label?.["zh-CN"] || opt.label?.["en-US"] || opt.value}</option>
            ))}
          </select>
        )
      }
      if (field.kind === "boolean") {
        return (
          <select
            class="ol-plugins-input"
            value={value}
            onChange={(e: Event) => setFieldValue(field.key, (e.target as HTMLSelectElement).value)}
          >
            <option value="">-</option>
            <option value="true">{t("plugins.bool_true")}</option>
            <option value="false">{t("plugins.bool_false")}</option>
          </select>
        )
      }
      if (field.kind === "number") {
        return (
          <input
            class="ol-plugins-input"
            type="number"
            min={field.min ?? undefined}
            max={field.max ?? undefined}
            step="any"
            value={value}
            onInput={(e: Event) => setFieldValue(field.key, (e.target as HTMLInputElement).value)}
          />
        )
      }
      return (
        <input
          class="ol-plugins-input"
          type={field.sensitive ? "password" : "text"}
          autocomplete="off"
          maxlength={field.maxLength ?? undefined}
          placeholder={field.sensitive && field.hasValue ? t("plugins.secret_keep") : ""}
          value={value}
          onInput={(e: Event) => setFieldValue(field.key, (e.target as HTMLInputElement).value)}
        />
      )
    }

    onMounted(() => void load())

    return () => (
      <div class="ol-manage-page ol-plugins-page">
        <UiCard shadow="never">
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("plugins.title")}</h2>
            <div class="ol-manage-actions">
              <input
                ref={fileInput}
                class="ol-plugins-file"
                type="file"
                accept=".zip,application/zip"
                onChange={onFileSelected}
              />
              <UiButton
                size="small"
                type="primary"
                loading={uploadBusy.value}
                disabled={!!unresolved.value || !!busy.value || retryBusy.value}
                onClick={() => fileInput.value?.click()}
              >
                <UiIcon>
                  <Upload />
                </UiIcon>
                {t("plugins.upload")}
              </UiButton>
              <UiButton size="small" loading={loading.value} onClick={() => void load()}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("global.refresh")}
              </UiButton>
            </div>
          </div>
          <p class="ol-plugins-sub">{t("plugins.subtitle")}</p>
          {overview.value?.trustNotice && (
            <UiAlert type="warning" showIcon={true} closable={false} title={overview.value.trustNotice} />
          )}
          {overview.value?.skipExternal && (
            <UiAlert type="info" showIcon={true} closable={false} title={t("plugins.skip_external_active")} />
          )}
          {unresolved.value && (
            <div class="ol-plugins-unresolved" role="status">
              <UiAlert type="warning" closable={false} title={t("plugins.confirm_unknown")} />
              <UiButton size="small" type="primary" loading={retryBusy.value} onClick={() => void retryCommand()}>
                {t("plugins.retry_same_request")}
              </UiButton>
            </div>
          )}
          {error.value && (
            <UiAlert type="error" showIcon={true} closable={false} title={error.value} />
          )}
          {overview.value && overview.value.diagnostics.length > 0 && (
            <div class="ol-plugins-diagnostics">
              {overview.value.diagnostics.map((d, i) => (
                <UiAlert key={i} type="error" showIcon={true} closable={false} title={`${d.code}: ${d.message}`} />
              ))}
            </div>
          )}
        </UiCard>

        {!loading.value && overview.value && overview.value.plugins.length === 0 && !error.value && (
          <UiEmpty description={t("plugins.empty")} />
        )}

        {overview.value?.plugins.map((plugin) => (
          <UiCard key={plugin.id} shadow="never" class="ol-plugins-card">
            <div class="ol-plugins-head">
              <div class="ol-plugins-head-main">
                <div class="ol-plugins-name-row">
                  <strong class="ol-plugins-name">{plugin.name}</strong>
                  <UiTag size="small" type={statusType(plugin.status)}>
                    {statusText(plugin.status)}
                  </UiTag>
                  {plugin.official && (
                    <UiTag size="small" type="info">{t("plugins.official")}</UiTag>
                  )}
                  <UiTag size="small" type="info">
                    {plugin.source === "builtin" ? t("plugins.source_builtin") : plugin.source === "preinstalled" ? t("plugins.source_preinstalled") : t("plugins.source_external")}
                  </UiTag>
                  {!plugin.enabled && (
                    <UiTag size="small" type="info">{t("plugins.disabled_tag")}</UiTag>
                  )}
                  {plugin.requiresRestart && (
                    <UiTag size="small" type="warning">{t("plugins.requires_restart")}</UiTag>
                  )}
                </div>
                <div class="ol-plugins-meta">
                  <span class="ol-plugins-mono">{plugin.id}</span>
                  {plugin.activeVersion && <span>{t("plugins.active_version")}: {plugin.activeVersion}</span>}
                  {plugin.pendingVersion && plugin.pendingVersion !== plugin.activeVersion && (
                    <span>{t("plugins.pending_version")}: {plugin.pendingVersion}</span>
                  )}
                  {plugin.previousVersion && (
                    <span>{t("plugins.previous_version")}: {plugin.previousVersion}</span>
                  )}
                  {plugin.sdkRange && <span>SDK {plugin.sdkRange}</span>}
                </div>
                {plugin.dispatchQuiesced && <UiTag size="small" type="warning">{t("plugins.dispatch_quiesced")}</UiTag>}
                                {plugin.dispatchAvailable && <UiTag size="small" type="success">{t(plugin.source === "builtin" ? "plugins.bridge_ready" : "plugins.dispatch_ready")}</UiTag>}
                {plugin.source === "builtin" && <div class="ol-plugins-meta">{t("plugins.bridge_scope")}</div>}
                {plugin.capabilities.length > 0 && (
                  <div class="ol-plugins-caps">
                    {plugin.capabilities.map((cap) => (
                      <UiTag key={`${cap.type}:${cap.providerId}`} size="small" type={cap.dispatchAvailable ? "success" : cap.implemented ? "warning" : "info"}>
                        {cap.type}/{cap.providerId} · v{cap.contractVersion} · {t(cap.dispatchAvailable ? "plugins.capability_ready" : cap.implemented ? "plugins.capability_blocked" : "plugins.capability_declared")}
                      </UiTag>
                    ))}
                  </div>
                )}
                {(plugin.dispatchAvailable || plugin.dispatchQuiesced) && <div class="ol-plugins-meta" title={t("plugins.dispatch_scope")}>
                  <span>{t("plugins.dispatch_counts")}</span><span>{t("plugins.dispatch_active")}: {plugin.activeDispatchCount ?? 0}</span>
                  <span>{t("plugins.dispatch_completed")}: {plugin.completedDispatchCount ?? 0}</span>
                  <span>{t("plugins.dispatch_failed")}: {plugin.failedDispatchCount ?? 0}</span>
                </div>}
                {plugin.errorMessage && (
                  <UiAlert
                    type="error"
                    showIcon={true}
                    closable={false}
                    title={`${plugin.errorCode || "error"}: ${plugin.errorMessage}`}
                  />
                )}
              </div>
              <div class="ol-plugins-actions">
                {plugin.enabled ? (
                  <UiButton
                    size="small"
                    loading={busy.value === `${plugin.id}:disable`}
                    disabled={!!unresolved.value || uploadBusy.value || retryBusy.value || (!!busy.value && busy.value !== `${plugin.id}:disable`)}
                    onClick={() => void runAction(plugin, "disable")}
                  >
                    {t("plugins.action_disable")}
                  </UiButton>
                ) : (
                  <UiButton
                    size="small"
                    type="primary"
                    loading={busy.value === `${plugin.id}:enable`}
                    disabled={!!unresolved.value || uploadBusy.value || retryBusy.value || (!!busy.value && busy.value !== `${plugin.id}:enable`)}
                    onClick={() => void runAction(plugin, "enable")}
                  >
                    {t("plugins.action_enable")}
                  </UiButton>
                )}
                {plugin.previousVersion && (
                  <UiButton
                    size="small"
                    loading={busy.value === `${plugin.id}:rollback`}
                    disabled={!!unresolved.value || uploadBusy.value || retryBusy.value || (!!busy.value && busy.value !== `${plugin.id}:rollback`)}
                    onClick={() => void runAction(plugin, "rollback", plugin.previousVersion ?? undefined)}
                  >
                    {t("plugins.action_rollback")}
                  </UiButton>
                )}
                {plugin.source !== "preinstalled" && plugin.source !== "builtin" && (
                  <span title={plugin.activeVersion ? t("plugins.uninstall_active_blocked") : undefined}><UiButton
                    size="small"
                    type="danger"
                    loading={busy.value === `${plugin.id}:uninstall`}
                    disabled={!!plugin.activeVersion || !!unresolved.value || uploadBusy.value || retryBusy.value || (!!busy.value && busy.value !== `${plugin.id}:uninstall`)}
                    onClick={() => void runAction(plugin, "uninstall")}
                  >
                    {t("plugins.action_uninstall")}
                  </UiButton></span>
                )}
                {plugin.settings.length > 0 && (
                  <UiButton size="small" onClick={() => void openSettings(plugin)}>
                    {editing.value === plugin.id ? t("plugins.settings_close") : t("plugins.settings")}
                  </UiButton>
                )}
              </div>
            </div>

            {editing.value === plugin.id && (
              <div class="ol-plugins-settings">
                {settingsLoading.value && <p>{t("plugins.settings_loading")}</p>}
                {settingsForm.value && (
                  <div class="ol-plugins-settings-form">
                    {settingsForm.value.fields.map((field) => (
                      <label key={field.key} class="ol-plugins-field">
                        <span class="ol-plugins-field-label">
                          {field.label || field.key}
                          {field.required && <em class="ol-plugins-required">*</em>}
                          {field.sensitive && <UiTag size="small" type="info">{t("plugins.sensitive")}</UiTag>}
                        </span>
                        {renderField(field)}
                        {field.help && <span class="ol-plugins-field-help">{field.help}</span>}
                        {field.sensitive && field.hasValue && !field.value && (
                          <span class="ol-plugins-field-help">{t("plugins.secret_keep")}</span>
                        )}
                      </label>
                    ))}
                    <div class="ol-plugins-settings-footer">
                      <span class="ol-plugins-field-help">{t("plugins.settings_instance_hint")}</span>
                      <UiButton
                        size="small"
                        type="primary"
                        loading={busy.value === `settings:${plugin.id}`}
                        disabled={!!unresolved.value || uploadBusy.value || retryBusy.value}
                        onClick={() => void saveSettings()}
                      >
                        {t("plugins.save")}
                      </UiButton>
                    </div>
                  </div>
                )}
              </div>
            )}
          </UiCard>
        ))}
      </div>
    )
  },
})
