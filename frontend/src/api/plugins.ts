import { http } from "./client"

/** 后端插件管理 API 的 DTO 与调用封装（/api/admin/plugins）。 */

export interface PluginIssue {
  code: string
  message: string
  isError: boolean
  path?: string | null
}

export interface PluginSettingOption {
  value: string
  label: Record<string, string>
}

export interface PluginSettingField {
  key: string
  kind: string
  required: boolean
  sensitive: boolean
  restartRequired: boolean
  label: Record<string, string>
  help?: Record<string, string> | null
  options?: PluginSettingOption[] | null
  min?: number | null
  max?: number | null
  maxLength?: number | null
}

export interface PluginCapabilityDescriptor {
  type: string
  providerId: string
  contractVersion: string
  configSchemaVersion: number
  implemented: boolean
  dispatchAvailable?: boolean
}

export interface PluginDescriptor {
  id: string
  name: string
  source: string
  official: boolean
  version?: string | null
  activeVersion?: string | null
  desiredVersion?: string | null
  pendingVersion?: string | null
  previousVersion?: string | null
  enabled: boolean
  status: string
  errorCode?: string | null
  errorMessage?: string | null
  requiresRestart: boolean
  sdkRange?: string | null
  targetFramework?: string | null
  runtimeIds?: string[] | null
  dispatchAvailable?: boolean
  dispatchQuiesced?: boolean
  activeDispatchCount?: number
  completedDispatchCount?: number
  failedDispatchCount?: number
  capabilities: PluginCapabilityDescriptor[]
  legacyAliases: string[]
  settings: PluginSettingField[]
  installedVersions: string[]
}

export interface PluginDiagnostic {
  code: string
  message: string
  pluginId?: string | null
}

export interface PluginOverview {
  plugins: PluginDescriptor[]
  diagnostics: PluginDiagnostic[]
  trustNotice: string
  dataDirectoryMasked: string
  skipExternal: boolean
}

export interface PluginInstallPreview {
  previewId: string
  expiresAt: string
  packageSha256: string
  packageBytes: number
  pluginId: string
  displayName: string
  version: string
  sdkRange: string
  targetFramework: string
  official: boolean
  isUpgrade: boolean
  upgradeFromVersion?: string | null
  valid: boolean
  requiresRestart: boolean
  trustNotice: string
  issues: PluginIssue[]
  capabilities: PluginCapabilityDescriptor[]
  settings: PluginSettingField[]
  legacyAliases: string[]
}

export interface PluginInstallConfirmation {
  requestId: string
  pluginId: string
  version: string
  pendingVersion?: string | null
  previousVersion?: string | null
  requiresRestart: boolean
  message: string
}

export interface PluginActionPreview {
  previewId: string
  expiresAt: string
  pluginId: string
  action: string
  fromVersion?: string | null
  toVersion?: string | null
  requiresRestart: boolean
  affects: string[]
  warnings: string[]
}

export interface PluginActionConfirmation {
  requestId: string
  pluginId: string
  action: string
  targetVersion?: string | null
  requiresRestart: boolean
  message: string
}

export interface PluginSettingFieldView {
  key: string
  kind: string
  required: boolean
  sensitive: boolean
  restartRequired: boolean
  label: string
  help?: string | null
  value?: string | null
  hasValue: boolean
  options?: PluginSettingOption[] | null
  min?: number | null
  max?: number | null
  maxLength?: number | null
}

export interface PluginSettingsForm {
  pluginId: string
  instanceId: string
  revision: number
  fields: PluginSettingFieldView[]
}

export interface PluginSettingsSaveResult {
  requiresRestart: boolean
  form: PluginSettingsForm
}

export function newRequestId(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") return crypto.randomUUID()
  return `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`
}

export const listPlugins = () => http.get<PluginOverview>("/admin/plugins")

export const previewPluginInstall = (file: File) => {
  const form = new FormData()
  form.append("package", file, file.name)
  return http.post<PluginInstallPreview>("/admin/plugins/install/preview", form, {
    headers: { "Content-Type": "multipart/form-data" },
  })
}

export const confirmPluginInstall = (previewId: string, requestId: string) =>
  http.post<PluginInstallConfirmation>("/admin/plugins/install/confirm", { previewId, requestId })

export const previewPluginAction = (id: string, action: string, version?: string) =>
  http.post<PluginActionPreview>(`/admin/plugins/${encodeURIComponent(id)}/actions`, { action, version })

export const confirmPluginAction = (id: string, action: string, previewId: string, requestId: string) =>
  http.post<PluginActionConfirmation>(`/admin/plugins/${encodeURIComponent(id)}/actions`, {
    action,
    previewId,
    requestId,
  })

export const getPluginSettings = (id: string, instanceId: string, lang: string) =>
  http.get<PluginSettingsForm>(
    `/admin/plugins/${encodeURIComponent(id)}/instances/${encodeURIComponent(instanceId)}/settings`,
    { params: { lang } },
  )

export const savePluginSettings = (
  id: string,
  instanceId: string,
  values: Record<string, string>,
  expectedRevision: number,
  language: string,
) =>
  http.post<PluginSettingsSaveResult>(
    `/admin/plugins/${encodeURIComponent(id)}/instances/${encodeURIComponent(instanceId)}/settings`,
    { values, expectedRevision, language },
  )
