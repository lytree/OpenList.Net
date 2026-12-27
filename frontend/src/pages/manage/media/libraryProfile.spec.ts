import { describe, expect, test } from "vitest"
import {
  FIELD_CLEAN_MODES,
  FIELD_PLACEMENTS,
  FIELD_SOURCES,
  FIELD_TYPES,
  LIBRARY_TEMPLATE_IDS,
  buildTemplate,
  defaultPreferences,
  makeField,
  normalizeProfile,
  templateName,
} from "./libraryProfile"

describe("libraryProfile", () => {
  test("内置模板齐全且字段满足后端校验约束", () => {
    expect([...LIBRARY_TEMPLATE_IDS]).toEqual([
      "movie",
      "series",
      "anime",
      "course",
      "home",
      "video",
      "blank",
    ])
    for (const id of LIBRARY_TEMPLATE_IDS) {
      expect(templateName(id).length).toBeGreaterThan(0)
      const { fields, preferences } = buildTemplate(id)
      if (id === "blank") {
        expect(fields).toEqual([])
        expect(preferences).toEqual(defaultPreferences())
        continue
      }
      expect(fields.length).toBeGreaterThan(0)
      const keys = fields.map((field) => field.key)
      expect(new Set(keys).size).toBe(keys.length)
      for (const field of fields) {
        expect(field.key).toMatch(/^[a-z][a-z0-9_]{0,47}$/)
        expect(field.label.trim().length).toBeGreaterThan(0)
        expect(FIELD_TYPES).toContain(field.type)
        expect(FIELD_SOURCES).toContain(field.source)
        expect(FIELD_PLACEMENTS).toContain(field.placement)
        expect(FIELD_CLEAN_MODES).toContain(field.clean)
        if (field.type === "select" || field.type === "multi") {
          const choices = field.options.split(",").map((v) => v.trim()).filter(Boolean)
          expect(choices.length).toBeGreaterThan(0)
          expect(new Set(choices).size).toBe(choices.length)
        }
        const fallbacks = field.fallbacks.split(",").map((v) => v.trim()).filter(Boolean)
        expect(fallbacks).not.toContain(field.source)
        if (field.source === "manual") expect(fallbacks).toEqual([])
        for (const source of fallbacks) {
          expect(["filename", "folder", "parent", "path", "json", "xml", "txt", "nfo", "probe"]).toContain(source)
        }
      }
    }
  })

  test("模板每次生成独立对象", () => {
    const first = buildTemplate("movie")
    const second = buildTemplate("movie")
    first.fields[0]!.label = "changed"
    first.preferences.card = "{title}!"
    expect(second.fields[0]!.label).not.toBe("changed")
    expect(second.preferences.card).toBe("{title}")
  })

  test("normalizeProfile 补齐新增字段属性与偏好默认值", () => {
    const profile = normalizeProfile({
      revision: 3,
      offline: false,
      fields: [{ key: "tag", label: "Tag", type: "text", source: "folder" }],
    })
    expect(profile.revision).toBe(3)
    expect(profile.offline).toBe(false)
    expect(profile.fields[0]).toMatchObject({
      ...makeField(),
      key: "tag",
      label: "Tag",
      source: "folder",
    })
    expect(profile.preferences).toEqual(defaultPreferences())

    const custom = normalizeProfile({
      preferences: { audio: "ja", fit: "cover", card: "{title} ({year})" },
    })
    expect(custom.preferences.audio).toBe("ja")
    expect(custom.preferences.fit).toBe("cover")
    expect(custom.preferences.autoNext).toBe(false)
    expect(normalizeProfile({ preferences: { autoNext: true } }).preferences.autoNext).toBe(false)
    expect(custom.preferences.subtitle).toBe("")
  })
})
