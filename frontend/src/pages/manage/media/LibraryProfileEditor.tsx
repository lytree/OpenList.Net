import { defineComponent, onMounted, onUnmounted, ref } from "vue"
import { http } from "~/api/client"
import { t } from "~/i18n"
import { toast, UiButton } from "~/ui"

const flags = ["searchable", "filterable", "guest", "visible"] as const
const types = ["text", "number", "date", "boolean", "list"]
const sources = ["filename", "folder", "parent", "path", "json", "xml", "txt", "nfo", "manual", "html", "javascript", "plugin", "probe"]
function field(key = "", label = "", source = "filename", pattern = "") {
  return { key, label, source, pattern, script: "", url: "", type: "text", selector: "",
    searchable: true, filterable: true, guest: false, visible: true }
}
type Profile = { revision: number; offline: boolean; fields: ReturnType<typeof field>[] }
type Sample = { path: string; fields: { key: string; before?: string; after?: string; error?: string }[] }

export default defineComponent({
  props: { id: { type: Number, required: true }, name: String },
  emits: ["close"],
  setup(props, { emit }) {
    const base = "/media/libraries/" + props.id
    const profile = ref<Profile>()
    const sample = ref("")
    const preview = ref<Sample>()
    const busy = ref(false)
    const dialog = ref<HTMLDialogElement>()
    type Run = { id: number; state: string; processed: number; errors: number; error?: string }
    const runs = ref<Run[]>([])
    let timer = 0
    async function refresh() {
      const res = await http.get<Run[]>(base + "/extract/runs")
      if (res.code === 200) runs.value = res.data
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
    async function submit(test: boolean) {
      if (!profile.value || busy.value) return
      busy.value = true
      try {
        if (test) {
          preview.value = undefined
          const res = await http.post<Sample>(base + "/extract/preview", { ...profile.value, itemId: Number(sample.value) || null })
          if (res.code === 200 && res.data) preview.value = res.data
          else toast.error(res.message)
        } else {
          const res = await http.post<number>(base + "/profile", profile.value)
          if (res.code !== 200 || !res.data) return toast.error(res.message)
          profile.value.revision = res.data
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
        profile.value.fields.push(...data.fields)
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
              onChange={e => f[k] = (e.target as HTMLSelectElement).value}>
              {(k === "type" ? types : sources).map(v => <option value={v}>{v}</option>)}
            </select></label>)}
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
            <UiButton onClick={exportProfile}>{t("media.export_rules")}</UiButton>
            <label>{t("media.import_rules")} <input type="file" accept=".json" onChange={e => void importProfile((e.target as HTMLInputElement).files?.[0])} /></label>
          </footer>
          <footer>
            <input type="number" min="1" placeholder={t("media.sample")} value={sample.value} onInput={e => sample.value = (e.target as HTMLInputElement).value} />
            <UiButton disabled={busy.value} onClick={() => void submit(true)}>{t("media.preview_fields")}</UiButton>
            <UiButton type="primary" disabled={busy.value} onClick={() => void submit(false)}>{t("media.save_field")}</UiButton>
          </footer>
          <UiButton disabled={!p.revision} onClick={() => void control("run")}>{t("media.run_fields")}</UiButton>
          {runs.value.map(run => <footer key={run.id}>
            <span>#{run.id} · {run.state} · {run.processed} {run.error && " · " + run.error}</span>
            {(run.state === "running" ? ["pause", "cancel"] : run.state === "paused" ? ["resume", "cancel"] :
              ["completed", "cancelled"].includes(run.state) ? ["rollback"] : []).map(action =>
              <UiButton size="small" onClick={() => void control(action, run.id)}>{t("media.run_" + action)}</UiButton>)}
          </footer>)}
          {preview.value && <section><strong>{preview.value.path}</strong>
            {preview.value.fields.map(row => <p>{row.key} · {row.before || "—"} → {row.after || "—"} {row.error}</p>)}</section>}
        </>}
      </dialog>
    }
  },
})
