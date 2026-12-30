/** 自定义字段支持的取值类型（与后端 LibraryExtraction.Validate 对齐）。 */
export const FIELD_TYPES = [
  "text",
  "number",
  "date",
  "boolean",
  "list",
  "select",
  "multi",
  "person",
  "image",
  "link",
] as const
export type FieldType = (typeof FIELD_TYPES)[number]

/** 字段数据来源（与后端 ExtractAsync 的分支对齐）。 */
export const FIELD_SOURCES = [
  "filename",
  "folder",
  "parent",
  "path",
  "json",
  "xml",
  "txt",
  "nfo",
  "manual",
  "html",
  "javascript",
  "plugin",
  "probe",
] as const
export type FieldSource = (typeof FIELD_SOURCES)[number]

/** 可独立开关的字段行为。 */
export const FIELD_FLAGS = ["searchable", "filterable", "guest", "visible"] as const
export type FieldFlag = (typeof FIELD_FLAGS)[number]

export const FIELD_PLACEMENTS = ["detail", "card", "both"] as const
export type FieldPlacement = (typeof FIELD_PLACEMENTS)[number]

export const FIELD_CLEAN_MODES = ["", "lower", "upper", "spaces"] as const
export type FieldCleanMode = (typeof FIELD_CLEAN_MODES)[number]

export const FIT_MODES = ["contain", "cover", "fill"] as const
export type FitMode = (typeof FIT_MODES)[number]

export interface LibraryFieldConfig {
  key: string
  label: string
  type: FieldType
  source: FieldSource
  pattern: string
  selector: string
  options: string
  fallbacks: string
  searchSelector: string
  script: string
  url: string
  searchable: boolean
  filterable: boolean
  guest: boolean
  visible: boolean
  /** 是否允许作为列表排序字段。 */
  sortable: boolean
  /** 展示位置：详情页 / 卡片 / 两者。 */
  placement: FieldPlacement
  /** 提取后的清洗方式：原样 / 小写 / 大写 / 合并空白。 */
  clean: FieldCleanMode
  /** .NET 插件来源的透传参数。 */
  pluginOptions: string
  /** 已有值变更时是否先进入人工复核，不直接覆盖。 */
  review: boolean
  /** 停用后不参与提取、展示、筛选和排序（已有值保留）。 */
  enabled: boolean
}

export interface LibraryPreferences {
  audio: string
  subtitle: string
  fit: FitMode
  card: string
  /** Legacy import/API compatibility only; automatic continuation is disabled. */
  autoNext: boolean
}

export interface LibraryProfile {
  revision: number
  offline: boolean
  fields: LibraryFieldConfig[]
  preferences: LibraryPreferences
}

/** 兼容后端旧数据 / 导入文件的宽松输入形态。 */
export interface LibraryProfileInput {
  revision?: number
  offline?: boolean
  fields?: Array<Partial<LibraryFieldConfig>>
  preferences?: Partial<LibraryPreferences>
}
