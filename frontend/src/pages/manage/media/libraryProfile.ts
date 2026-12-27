import { t } from "~/i18n"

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

/** 新建字段的默认配置：新字段默认启用、展示在详情页、可排序。 */
export function makeField(overrides: Partial<LibraryFieldConfig> = {}): LibraryFieldConfig {
  return {
    key: "",
    label: "",
    type: "text",
    source: "filename",
    pattern: "",
    selector: "",
    options: "",
    fallbacks: "",
    searchSelector: "",
    script: "",
    url: "",
    searchable: true,
    filterable: true,
    guest: false,
    visible: true,
    sortable: true,
    placement: "detail",
    clean: "",
    pluginOptions: "",
    review: false,
    enabled: true,
    ...overrides,
  }
}

export function defaultPreferences(): LibraryPreferences {
  return { audio: "", subtitle: "", fit: "contain", card: "{title}", autoNext: false }
}

/** 兼容后端旧数据 / 导入文件的宽松输入形态。 */
export interface LibraryProfileInput {
  revision?: number
  offline?: boolean
  fields?: Array<Partial<LibraryFieldConfig>>
  preferences?: Partial<LibraryPreferences>
}

/** 兼容后端旧数据 / 导入文件：补齐新增字段属性与默认偏好。 */
export function normalizeProfile(data: LibraryProfileInput): LibraryProfile {
  return {
    revision: Number(data.revision) || 0,
    offline: data.offline ?? true,
    fields: Array.isArray(data.fields) ? data.fields.map((field) => makeField(field)) : [],
    preferences: { ...defaultPreferences(), ...(data.preferences ?? {}), autoNext: false },
  }
}

export const LIBRARY_TEMPLATE_IDS = [
  "movie",
  "series",
  "anime",
  "course",
  "home",
  "video",
  "blank",
] as const
export type LibraryTemplateId = (typeof LIBRARY_TEMPLATE_IDS)[number]

type TemplateField = Omit<Partial<LibraryFieldConfig>, "label"> & {
  key: string
  labelKey: string
}

interface LibraryTemplateDef {
  id: LibraryTemplateId
  nameKey: string
  preferences: Partial<LibraryPreferences>
  fields: TemplateField[]
}

/**
 * 内置媒体库模板。
 *
 * 每个模板给出的是「一套可直接保存生效的字段 + 播放/卡片偏好」，
 * 不再像早先那样只往现有字段里追加两三个字段；空白模板用于清空重配。
 * 字段规则均满足后端 Validate 约束（key 格式、类型、摆放/清洗枚举、备用来源不重复）。
 */
const TEMPLATE_DEFS: LibraryTemplateDef[] = [
  {
    id: "movie",
    nameKey: "media.template_movie",
    preferences: { autoNext: false },
    fields: [
      { key: "director", labelKey: "media.tpl_director", source: "nfo", selector: "director" },
      { key: "studio", labelKey: "media.tpl_studio", source: "nfo", selector: "studio", placement: "both" },
      { key: "genres", labelKey: "media.tpl_genres", source: "nfo", selector: "genre", type: "list", placement: "both" },
      { key: "runtime", labelKey: "media.tpl_runtime", source: "probe", selector: "duration", type: "number", searchable: false },
    ],
  },
  {
    id: "series",
    nameKey: "media.template_series",
    preferences: {},
    fields: [
      { key: "studio", labelKey: "media.tpl_studio", source: "nfo", selector: "studio", placement: "both" },
      { key: "genres", labelKey: "media.tpl_genres", source: "nfo", selector: "genre", type: "list", placement: "both" },
      { key: "season", labelKey: "media.tpl_season", source: "folder", pattern: "([0-9]+)", type: "number" },
      { key: "episode", labelKey: "media.tpl_episode", source: "filename", pattern: "(?i)E(?<episode>\\d+)", type: "number" },
      { key: "rating", labelKey: "media.tpl_rating", source: "nfo", selector: "rating", type: "number" },
    ],
  },
  {
    id: "anime",
    nameKey: "media.template_anime",
    preferences: {},
    fields: [
      { key: "studio", labelKey: "media.tpl_studio", source: "nfo", selector: "studio", placement: "both" },
      { key: "genres", labelKey: "media.tpl_genres", source: "nfo", selector: "genre", type: "list", placement: "both" },
      { key: "season", labelKey: "media.tpl_season", source: "folder", pattern: "([0-9]+)", type: "number" },
      { key: "episode", labelKey: "media.tpl_episode", source: "filename", pattern: "(?i)(?:E|第)(?<episode>\\d+)", type: "number" },
    ],
  },
  {
    id: "course",
    nameKey: "media.template_course",
    preferences: {},
    fields: [
      { key: "teacher", labelKey: "media.tpl_teacher", source: "folder", placement: "both" },
      { key: "subject", labelKey: "media.tpl_subject", source: "parent", fallbacks: "folder", placement: "both" },
      { key: "episode", labelKey: "media.tpl_episode", source: "filename", pattern: "^([0-9]+)", type: "number", fallbacks: "folder" },
      { key: "duration", labelKey: "media.tpl_duration", source: "probe", selector: "duration", type: "number", searchable: false },
    ],
  },
  {
    id: "home",
    nameKey: "media.template_home",
    preferences: { fit: "cover" },
    fields: [
      { key: "location", labelKey: "media.tpl_location", source: "folder", placement: "both" },
      { key: "event", labelKey: "media.tpl_event", source: "filename" },
      { key: "people", labelKey: "media.tpl_people", source: "manual" },
      { key: "notes", labelKey: "media.tpl_notes", source: "manual" },
    ],
  },
  {
    id: "video",
    nameKey: "media.template_video",
    preferences: {},
    fields: [
      { key: "category", labelKey: "media.tpl_category", source: "folder", placement: "both" },
      { key: "notes", labelKey: "media.tpl_notes", source: "manual" },
      { key: "resolution", labelKey: "media.tpl_resolution", source: "probe", selector: "", searchable: false },
      { key: "duration", labelKey: "media.tpl_duration", source: "probe", selector: "duration", type: "number", searchable: false },
    ],
  },
  {
    id: "blank",
    nameKey: "media.template_blank",
    preferences: {},
    fields: [],
  },
]

/** 模板在界面上的显示名（随当前语言）。 */
export function templateName(id: LibraryTemplateId): string {
  return t(TEMPLATE_DEFS.find((def) => def.id === id)?.nameKey ?? id)
}

/** 按模板生成一套完整配置（翻译好字段名的新对象，应用时不会共享引用）。 */
export function buildTemplate(id: LibraryTemplateId): {
  fields: LibraryFieldConfig[]
  preferences: LibraryPreferences
} {
  const def = TEMPLATE_DEFS.find((entry) => entry.id === id)
  if (!def) return { fields: [], preferences: defaultPreferences() }
  const fields = def.fields.map((field) => {
    const { labelKey, ...rest } = field
    return makeField({ ...rest, label: t(labelKey) })
  })
  return { fields, preferences: { ...defaultPreferences(), ...def.preferences } }
}
