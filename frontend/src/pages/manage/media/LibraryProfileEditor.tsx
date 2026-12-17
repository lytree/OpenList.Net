import { computed, defineComponent, onMounted, onUnmounted, ref } from "vue"
import { http } from "~/api/client"
import { t } from "~/i18n"
import { toast, UiButton } from "~/ui"
import {
  FIELD_CLEAN_MODES,
  FIELD_FLAGS,
  FIELD_PLACEMENTS,
  FIELD_SOURCES,
  FIELD_TYPES,
  FIT_MODES,
  LIBRARY_TEMPLATE_IDS,
  buildTemplate,
  defaultPreferences,
  makeField,
  normalizeProfile,
  templateName,
  type FieldCleanMode,
  type FieldPlacement,
  type FieldSource,
  type FieldType,
  type FitMode,
  type LibraryFieldConfig,
  type LibraryPreferences,
  type LibraryProfile,
  type LibraryProfileInput,
  type LibraryTemplateId,
} from "./libraryProfile"

type Sample = { path: string; fields: { key: string; before?: string; after?: string; source?: string; error?: string }[] }
type Issue = { id: number; runId: number; itemId: number; key: string; source: string; original?: string | null; candidate?: string | null; message: string; reviewed: boolean }
type Revision = { version: number; offline: boolean; fields: LibraryFieldConfig[] }

export default defineComponent({
  props: { id: { type: Number, required: true }, name: String },
  emits: ["close"],
  setup(props, { emit }) {
    const base = "/media/libraries/" + props.id
    const profile = ref<LibraryProfile>()
    const versions = ref<Revision[]>([])
    async function history() {
      const res = await http.get<Revision[]>(base + "/rules")
      if (res.code === 200) versions.value = res.data ?? []
      else toast.error(res.message)
    }
    const sample = ref("")
    const preview = ref<Sample[]>([])
    type Changes = { more: boolean; rows: { itemId: number; key: string; before?: string; after?: string }[] }
    const review = ref<{ id: number; offset: number; data: Changes }>()
    async function changes(id: number, offset: number) {
      const res = await http.get<Changes>("/media/extract/runs/" + id + "/changes?offset=" + offset)
      if (res.code === 200) review.value = { id, offset, data: res.data }
      else toast.error(res.message)
    }
    const busy = ref(false)
    const dialog = ref<HTMLDialogElement>()
    type Run = { id: number; state: string; processed: number; errors: number; error?: string }
    const runs = ref<Run[]>([])
    const issues = ref<{ runId: number; rows: Issue[] }>()
    const issueBusy = ref(0)
    /** 人工复核只允许在批次结束（completed / cancelled）后进行。 */
    const issueRunFinished = computed(() =>
      ["completed", "cancelled"].includes(runs.value.find(run => run.id === issues.value?.runId)?.state ?? ""),
    )
    let timer = 0
    async function refresh() {
      const res = await http.get<Run[]>(base + "/extract/runs")
      if (res.code === 200) runs.value = res.data
    }
    async function loadIssues(runId: number, offset = 0) {
      const res = await http.get<Issue[]>("/media/extract/runs/" + runId + "/issues?offset=" + offset)
      if (res.code === 200) issues.value = { runId, rows: res.data ?? [] }
      else toast.error(res.message)
    }
    async function reviewIssue(issue: Issue, decision: "accept" | "keep") {
      issueBusy.value = issue.id
      try {
        const res = await http.post("/media/extract/issues/" + issue.id + "/" + decision, {})
        if (res.code !== 200) return toast.error(res.message)
        await loadIssues(issue.runId)
        await refresh()
      } finally {
        issueBusy.value = 0
      }
    }
    async function control(action: string, id?: number) {
      if (action === "rollback" && !window.confirm(t("media.run_confirm"))) return
      const res = await http.post(id ? "/media/extract/runs/" + id + "/" + action : base + "/extract/run")
      if (res.code !== 200) toast.error(res.message)
      await refresh()
    }
    onUnmounted(() => window.clearInterval(timer))
    onMounted(async () => {
      void refresh()
      timer = window.setInterval(() => { if (runs.value.some(r => r.state === "running")) void refresh() }, 2500)
      dialog.value?.showModal()
      const res = await http.get<LibraryProfileInput>(base + "/profile")
      if (res.code === 200 && res.data) profile.value = normalizeProfile(res.data)
      else toast.error(res.message)
    })
    async function submit(test: boolean, batch = false) {
      if (!profile.value || busy.value) return
      busy.value = true
      try {
        if (test) {
          preview.value = []
          const res = await http.post<Sample[]>(base + "/extract/preview", { ...profile.value, itemId: batch ? null : Number(sample.value) || null, sampleCount: batch ? 10 : 1 })
          if (res.code === 200 && res.data) preview.value = res.data
          else toast.error(res.message)
        } else {
          const res = await http.post<number>(base + "/profile", profile.value)
          if (res.code !== 200 || !res.data) return toast.error(res.message)
          profile.value.revision = res.data
          versions.value = []
          toast.success(t("media.field_saved"))
        }
      } finally { busy.value = false }
    }
    function exportProfile() {
      const a = document.createElement("a")
      a.href = URL.createObjectURL(new Blob([JSON.stringify(profile.value, null, 2)], { type: "application/json" }))
      a.download = "library-" + props.id + ".json"
      a.click()
      setTimeout(() => URL.revokeObjectURL(a.href), 1000)
    }
    /** 应用内置模板：整库替换为模板的字段与偏好（空白模板即清空重配）。 */
    function applyTemplate(id: string) {
      if (!profile.value || !id) return
      if (profile.value.fields.length > 0 && !window.confirm(t("media.template_replace_confirm"))) return
      const template = buildTemplate(id as LibraryTemplateId)
      profile.value.fields = template.fields
      profile.value.preferences = template.preferences
      preview.value = []
    }
    async function importValues(file?: File) {
      if (!file) return
      try {
        if (file.size > 2097152) throw Error()
        const content = (await file.text()).trim()
        let rows: unknown
        if (file.name.toLowerCase().endsWith(".csv")) {
          const lines = content.split(/\r?\n/)
          const parse = (line: string) => line.split(/,(?=(?:[^"]*"[^"]*")*[^"]*$)/).map(cell => cell.trim().replace(/^"|"$/g, "").replace(/""/g, '"'))
          const headers = parse(lines.shift() ?? "")
          if (!headers.includes("item_id") || headers.length > 65 || new Set(headers).size !== headers.length) throw Error()
          rows = lines.map(line => {
            const values = parse(line)
            if (values.length !== headers.length) throw Error()
            return Object.fromEntries(headers.map((key, i) => [key, values[i]]))
          })
        } else rows = JSON.parse(content)
        if (!Array.isArray(rows) || !window.confirm(t("media.import_values") + " · " + rows.length + "?")) return
        const res = await http.post(base + "/fields/import", rows.map(row =>
          Object.fromEntries(Object.entries(row).map(([k, v]) => [k, String(v ?? "")]))))
        if (res.code === 200) toast.success(t("media.field_saved"))
        else toast.error(res.message)
      } catch { toast.error(t("media.field_error")) }
    }
    /** 校验导入文件里的字段与偏好，避免把非法枚举塞进草稿。 */
    function readImportedProfile(data: unknown): { fields: Partial<LibraryFieldConfig>[]; preferences?: LibraryPreferences; offline?: boolean } {
      if (!data || typeof data !== "object") throw Error()
      const raw = data as Record<string, unknown>
      const fields = raw.fields
      if (!Array.isArray(fields) || fields.length > 64 || fields.some(f => {
        if (!f || typeof f !== "object") return true
        const row = f as Record<string, unknown>
        return typeof row.key !== "string" ||
          !(FIELD_TYPES as readonly string[]).includes(String(row.type)) ||
          !(FIELD_SOURCES as readonly string[]).includes(String(row.source)) ||
          (row.placement !== undefined && !(FIELD_PLACEMENTS as readonly string[]).includes(String(row.placement))) ||
          (row.clean !== undefined && !(FIELD_CLEAN_MODES as readonly string[]).includes(String(row.clean)))
      })) throw Error()
      const prefs = raw.preferences
      if (prefs !== undefined) {
        if (!prefs || typeof prefs !== "object") throw Error()
        const pref = prefs as Record<string, unknown>
        if ((pref.audio !== undefined && (typeof pref.audio !== "string" || pref.audio.length > 32)) ||
          (pref.subtitle !== undefined && (typeof pref.subtitle !== "string" || pref.subtitle.length > 32)) ||
          (pref.card !== undefined && (typeof pref.card !== "string" || pref.card.length > 256)) ||
          (pref.fit !== undefined && !(FIT_MODES as readonly string[]).includes(String(pref.fit))) ||
          (pref.autoNext !== undefined && typeof pref.autoNext !== "boolean")) throw Error()
      }
      return {
        fields: fields as Partial<LibraryFieldConfig>[],
        preferences: prefs === undefined ? undefined : { ...defaultPreferences(), ...(prefs as Partial<LibraryPreferences>) },
        offline: typeof raw.offline === "boolean" ? raw.offline : undefined,
      }
    }
    async function importProfile(file?: File) {
      if (!profile.value || !file) return
      try {
        if (file.size > 1048576) throw Error()
        const data = readImportedProfile(JSON.parse(await file.text()))
        profile.value.fields.push(...data.fields.map(f => makeField(f)))
        if (data.preferences) profile.value.preferences = data.preferences
        if (data.offline !== undefined) profile.value.offline = data.offline
        preview.value = []
      } catch { toast.error(t("media.field_error")) }
    }
    return () => {
      const p = profile.value
      return <dialog ref={dialog} class="ol-profile-editor" onClose={() => emit("close")}>
        <header><strong>{props.name} · {t("media.profile")}</strong>
          <UiButton onClick={() => dialog.value?.close()}>{t("media.settings_close")}</UiButton></header>
        {p && <>
          <p>{t("media.profile_help")} {t("media.source_info")}</p>
          <footer>
            <label>{t("media.template_choose")} <select value="" onChange={e => {
              const el = e.target as HTMLSelectElement
              applyTemplate(el.value)
              el.value = ""
            }}>
              <option value="">—</option>
              {LIBRARY_TEMPLATE_IDS.map(id => <option key={id} value={id}>{templateName(id)}</option>)}
            </select></label>
            {p.revision > 0 && <label>{t("media.import_values")} <input type="file" accept=".csv,.json" onChange={e => void importValues((e.target as HTMLInputElement).files?.[0])} /></label>}
          </footer>
          <label><input type="checkbox" checked={p.offline} onChange={() => p.offline = !p.offline} /> {t("media.offline")}</label>

          {/* ---------- 播放 / 展示偏好 ---------- */}
          <fieldset>
            <legend>{t("media.preferences")}</legend>
            <label>{t("media.pref_audio")} <input value={p.preferences.audio} maxlength={32}
              placeholder={t("media.pref_audio_hint")}
              onInput={e => p.preferences.audio = (e.target as HTMLInputElement).value} /></label>
            <label>{t("media.pref_subtitle")} <input value={p.preferences.subtitle} maxlength={32}
              placeholder={t("media.pref_subtitle_hint")}
              onInput={e => p.preferences.subtitle = (e.target as HTMLInputElement).value} /></label>
            <label>{t("media.pref_fit")} <select value={p.preferences.fit}
              onChange={e => p.preferences.fit = (e.target as HTMLSelectElement).value as FitMode}>
              {FIT_MODES.map(mode => <option key={mode} value={mode}>{t("media.fit_" + mode)}</option>)}
            </select></label>
            <label>{t("media.pref_card")} <input value={p.preferences.card} maxlength={256}
              placeholder="{title}"
              onInput={e => p.preferences.card = (e.target as HTMLInputElement).value} /></label>
            <label><input type="checkbox" checked={p.preferences.autoNext}
              onChange={() => p.preferences.autoNext = !p.preferences.autoNext} /> {t("media.pref_auto_next")}</label>
            <p class="ol-field-help">{t("media.pref_card_hint")}</p>
          </fieldset>

          {p.fields.map((f, index) => <fieldset key={index}>
            <legend>{index + 1} · {f.label || f.key}{!f.enabled ? " · " + t("media.field_disabled") : ""}</legend>
            {(["key", "label", "selector", "pattern"] as const).map(k => <input placeholder={k === "selector" && f.source === "probe" ? "codec / duration / fps / width / height" : k === "selector" && f.source === "html" ? "CSS Selector" : k === "selector" && f.source === "plugin" ? "Plugin ID" : t("media." + k)}
              value={f[k]} onInput={e => f[k] = (e.target as HTMLInputElement).value} />)}
            <label>{t("media.choose_type")} <select value={f.type}
              onChange={e => f.type = (e.target as HTMLSelectElement).value as FieldType}>
              {FIELD_TYPES.map(v => <option key={v} value={v}>{v}</option>)}
            </select></label>
            <label>{t("media.choose_source")} <select value={f.source}
              onChange={e => {
                f.source = (e.target as HTMLSelectElement).value as FieldSource
                if (f.source === "manual") f.fallbacks = ""
              }}>
              {FIELD_SOURCES.map(v => <option key={v} value={v}>{v}</option>)}
            </select></label>
            {f.type === "person" && <p class="ol-field-help">{t("media.person_field_hint")}</p>}
            {["select", "multi"].includes(f.type) && <label>{t("media.field_options")} <input value={f.options}
              onInput={e => f.options = (e.target as HTMLInputElement).value} /></label>}
            {f.source !== "manual" && <label>{t("media.field_fallbacks")} <input value={f.fallbacks} placeholder="nfo,json,folder"
              onInput={e => f.fallbacks = (e.target as HTMLInputElement).value} /></label>}
            {f.source === "plugin" && <label>{t("media.plugin_options")} <input value={f.pluginOptions}
              placeholder={t("media.plugin_options_hint")}
              onInput={e => f.pluginOptions = (e.target as HTMLInputElement).value} /></label>}
            {f.source === "html" && <input placeholder={t("media.search_selector")} value={f.searchSelector}
              onInput={e => f.searchSelector = (e.target as HTMLInputElement).value} />}
            {f.source === "html" && <input type="url" placeholder="https://…/{title}" value={f.url} onInput={e => f.url = (e.target as HTMLInputElement).value} />}
            {f.source === "javascript" && <textarea style={{ width: "100%" }} rows={5} placeholder="function extract(input) { return { [input.key]: input.folder } }"
              value={f.script} onInput={e => f.script = (e.target as HTMLTextAreaElement).value} />}
            <label>{t("media.field_placement")} <select value={f.placement}
              onChange={e => f.placement = (e.target as HTMLSelectElement).value as FieldPlacement}>
              {FIELD_PLACEMENTS.map(v => <option key={v} value={v}>{t("media.placement_" + v)}</option>)}
            </select></label>
            <label>{t("media.field_clean")} <select value={f.clean}
              onChange={e => f.clean = (e.target as HTMLSelectElement).value as FieldCleanMode}>
              {FIELD_CLEAN_MODES.map(v => <option key={v} value={v}>{t("media.clean_" + (v || "none"))}</option>)}
            </select></label>
            {flagsRow(f)}
            <UiButton size="small" onClick={() => p.fields.splice(index, 1)}>{t("media.field_remove")}</UiButton>
          </fieldset>)}

          <footer>
            <UiButton onClick={() => p.fields.push(makeField())}>+ {t("media.add_field")}</UiButton>
            {p.revision > 0 && <UiButton onClick={history}>{t("media.rule_history")}</UiButton>}
            {versions.value.map(v => <UiButton key={v.version} onClick={() => {
              if (!window.confirm(t("media.load_revision"))) return
              p.fields = v.fields.map(f => makeField(f))
              p.offline = v.offline
              preview.value = []
            }}>v{v.version}</UiButton>)}
            <UiButton onClick={exportProfile}>{t("media.export_rules")}</UiButton>
            <label>{t("media.import_rules")} <input type="file" accept=".json" onChange={e => void importProfile((e.target as HTMLInputElement).files?.[0])} /></label>
          </footer>
          <footer>
            <input type="number" min="1" placeholder={t("media.sample")} value={sample.value} onInput={e => sample.value = (e.target as HTMLInputElement).value} />
            <UiButton disabled={busy.value} onClick={() => void submit(true)}>{t("media.preview_fields")}</UiButton>
            <UiButton disabled={busy.value} onClick={() => void submit(true, true)}>{t("media.batch_preview")}</UiButton>
            <UiButton type="primary" disabled={busy.value} onClick={() => void submit(false)}>{t("media.save_field")}</UiButton>
          </footer>
          <UiButton disabled={!p.revision} onClick={() => void control("run")}>{t("media.run_fields")}</UiButton>
          {runs.value.map(run => <footer key={run.id}>
            <span>#{run.id} · {run.state} · {run.processed} {run.error && " · " + run.error}</span>
            <UiButton size="small" onClick={() => void changes(run.id, 0)}>{t("media.review_changes")}</UiButton>
            <UiButton size="small" onClick={() => void loadIssues(run.id)}>{t("media.review_issues")}</UiButton>
            {(run.state === "running" ? ["pause", "cancel"] : run.state === "paused" ? ["resume", "cancel"] :
              ["completed", "cancelled"].includes(run.state) ? ["rollback"] : []).map(action =>
              <UiButton size="small" onClick={() => void control(action, run.id)}>{t("media.run_" + action)}</UiButton>)}
          </footer>)}
          {issues.value && <section>
            <strong>#{issues.value.runId} · {t("media.review_issues")}</strong>
            {!issues.value.rows.length && <p>{t("media.no_issues")}</p>}
            {issues.value.rows.map(issue => <div class="ol-profile-issue">
              <p>#{issue.itemId} · {issue.key} · {issue.original || "—"} → {issue.candidate || "—"} · {issue.source} · {issue.message}{issue.reviewed ? " · ✓" : ""}</p>
              {!issue.reviewed && issue.message === "review" && issueRunFinished.value && <footer>
                <UiButton size="small" disabled={issueBusy.value === issue.id} onClick={() => void reviewIssue(issue, "accept")}>{t("media.issue_accept")}</UiButton>
                <UiButton size="small" disabled={issueBusy.value === issue.id} onClick={() => void reviewIssue(issue, "keep")}>{t("media.issue_keep")}</UiButton>
              </footer>}
            </div>)}
          </section>}
          {review.value && <section>
            <strong>#{review.value.id} · {t("media.review_changes")}</strong>
            {review.value.data.rows.map(row => <p>#{row.itemId} · {row.key} · {row.before || "—"} → {row.after || "—"}</p>)}
            {!review.value.data.rows.length && <p>{t("media.no_items")}</p>}
            <UiButton disabled={!review.value.offset} onClick={() => review.value && void changes(review.value.id, review.value.offset - 50)}>←</UiButton>
            <UiButton disabled={!review.value.data.more} onClick={() => review.value && void changes(review.value.id, review.value.offset + 50)}>→</UiButton>
            <UiButton onClick={() => review.value = undefined}>{t("media.settings_close")}</UiButton>
          </section>}
          {preview.value.map(sample => <section><strong>{sample.path}</strong>
            {sample.fields.map(row => <p>{row.key} · {row.before || "—"} → {row.after || "—"} {row.source} {row.error}</p>)}</section>)}
        </>}
      </dialog>
    }
  },
})

/** 字段行为开关行：搜索 / 筛选 / 游客可见 / 展示 / 可排序 / 变更复核 / 启用。 */
function flagsRow(f: LibraryFieldConfig) {
  const row = f as unknown as Record<string, boolean>
  const toggles: { key: string; label: string }[] = [
    ...FIELD_FLAGS.map(flag => ({ key: flag as string, label: t("media." + flag) })),
    { key: "sortable", label: t("media.sortable") },
    { key: "review", label: t("media.field_review") },
    { key: "enabled", label: t("media.enabled") },
  ]
  return toggles.map(({ key, label }) =>
    <label key={key}><input type="checkbox" checked={row[key]}
      onChange={() => (row[key] = !row[key])} /> {label}</label>)
}
