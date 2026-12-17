import { computed, defineComponent, onMounted, onUnmounted, ref } from "vue"
import { http } from "~/api/client"
import { t } from "~/i18n"
import { toast, UiButton } from "~/ui"

const flags = ["searchable", "filterable", "guest", "visible"] as const
const types = ["text", "number", "date", "boolean", "list", "select", "multi", "image", "link"]
const sources = ["filename", "folder", "parent", "path", "json", "xml", "txt", "nfo", "manual", "html", "javascript", "plugin", "probe"]
function field(key = "", label = "", source = "filename", pattern = "") {
  return { key, label, source, pattern, options: "", fallbacks: "", searchSelector: "", script: "", url: "", type: "text", selector: "",
    searchable: true, filterable: true, guest: false, visible: true }
}
type Profile = { revision: number; offline: boolean; fields: ReturnType<typeof field>[] }
type Sample = { path: string; fields: { key: string; before?: string; after?: string; source?: string; error?: string }[] }
type Issue = { id: number; runId: number; itemId: number; key: string; source: string; original?: string | null; candidate?: string | null; message: string; reviewed: boolean }

export default defineComponent({
  props: { id: { type: Number, required: true }, name: String },
  emits: ["close"],
  setup(props, { emit }) {
    const base = "/media/libraries/" + props.id
    const profile = ref<Profile>()
    type Revision = Omit<Profile, "revision"> & { version: number }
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
      const res = await http.get<Profile>(base + "/profile")
      if (res.code === 200 && res.data) profile.value = res.data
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
    async function importProfile(file?: File) {
      if (!profile.value || !file) return
      try {
        if (file.size > 1048576) throw Error()
        const data = JSON.parse(await file.text()) as Profile
        if (!Array.isArray(data.fields) || data.fields.length > 64 || data.fields.some(f => !f || typeof f.key !== "string" || !types.includes(f.type) || !sources.includes(f.source))) throw Error()
        profile.value.fields.push(...data.fields.map(f => ({ ...field(), ...f })))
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
            <select value="" onChange={e => {
              const el = e.target as HTMLSelectElement
              const template = el.value
              if (template === "home") p.fields.push(field("location", "Location", "folder"), field("event", "Event", "filename"))
              if (template === "video") p.fields.push(field("category", "Category", "folder"), field("notes", "Notes", "manual"))
              if (["movie", "series", "anime"].includes(template)) {
                p.fields.push({ ...field("studio", "Studio", "nfo"), selector: "studio" }, { ...field("genres", "Genres", "nfo"), type: "list", selector: "genre" })
                if (template !== "movie") p.fields.push(field("season", "Season", "folder", "([0-9]+)"))
              }
              el.value = ""
            }}>
              <option value="">{t("media.add_field")} · {t("media.profile")}</option>
              {["movie", "series", "anime", "home", "video"].map(v => <option value={v}>{v}</option>)}
            </select>
            {p.revision > 0 && <label>{t("media.import_values")} <input type="file" accept=".csv,.json" onChange={e => void importValues((e.target as HTMLInputElement).files?.[0])} /></label>}
          </footer>
          <label><input type="checkbox" checked={p.offline} onChange={() => p.offline = !p.offline} /> {t("media.offline")}</label>
          {p.fields.map((f, index) => <fieldset key={index}>
            <legend>{index + 1} · {f.label || f.key}</legend>
            {(["key", "label", "selector", "pattern"] as const).map(k => <input placeholder={k === "selector" && f.source === "probe" ? "codec / duration / fps / width / height" : k === "selector" && f.source === "html" ? "CSS Selector" : k === "selector" && f.source === "plugin" ? "Plugin ID" : t("media." + k)}
              value={f[k]} onInput={e => f[k] = (e.target as HTMLInputElement).value} />)}
            {(["type", "source"] as const).map(k => <label>{t("media.choose_" + k)} <select value={f[k]}
              onChange={e => {
                f[k] = (e.target as HTMLSelectElement).value
                if (f.source === "manual") f.fallbacks = ""
              }}>
              {(k === "type" ? types : sources).map(v => <option value={v}>{v}</option>)}
            </select></label>)}
            {["select", "multi"].includes(f.type) && <label>{t("media.field_options")} <input value={f.options}
              onInput={e => f.options = (e.target as HTMLInputElement).value} /></label>}
            {f.source !== "manual" && <label>{t("media.field_fallbacks")} <input value={f.fallbacks} placeholder="nfo,json,folder"
              onInput={e => f.fallbacks = (e.target as HTMLInputElement).value} /></label>}
            {f.source === "html" && <input placeholder={t("media.search_selector")} value={f.searchSelector}
              onInput={e => f.searchSelector = (e.target as HTMLInputElement).value} />}
            {f.source === "html" && <input type="url" placeholder="https://…/{title}" value={f.url} onInput={e => f.url = (e.target as HTMLInputElement).value} />}
            {f.source === "javascript" && <textarea style={{ width: "100%" }} rows={5} placeholder="function extract(input) { return { [input.key]: input.folder } }"
              value={f.script} onInput={e => f.script = (e.target as HTMLTextAreaElement).value} />}
            {flags.map(k => <label><input type="checkbox" checked={f[k]} onChange={() => f[k] = !f[k]} /> {t("media." + k)}</label>)}
            <UiButton size="small" onClick={() => p.fields.splice(index, 1)}>{t("media.field_remove")}</UiButton>
          </fieldset>)}
          <footer>
            <UiButton onClick={() => p.fields.push(field())}>+ {t("media.add_field")}</UiButton>
            <UiButton onClick={() => p.fields.push(field("teacher", "Teacher", "folder"), field("subject", "Subject", "parent"),
              { ...field("episode", "Episode", "filename", "^([0-9]+)"), type: "number" })}>{t("media.course_template")}</UiButton>
            {p.revision > 0 && <UiButton onClick={history}>{t("media.rule_history")}</UiButton>}
            {versions.value.map(v => <UiButton key={v.version} onClick={() => {
              if (!window.confirm(t("media.load_revision"))) return
              p.fields = v.fields.map(f => ({ ...f }))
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
