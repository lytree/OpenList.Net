import { t } from "~/i18n"

import type { LibraryFieldConfig, LibraryPreferences, LibraryProfile, LibraryProfileInput } from "~/api/media/profileContracts"
export * from "~/api/media/profileContracts"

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
