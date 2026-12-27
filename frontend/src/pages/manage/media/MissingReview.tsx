import { defineComponent, ref, watch } from "vue"
import { readMedia, writeMedia, requestKey, type Issue, type Missing } from "~/api/media/workflow"
import { mediaScanLibrary, mediaScrapeItem, mediaRetryRssCandidate, mediaControlOperation } from "~/api/media"
import { confirm, toast, UiButton } from "~/ui"
import { t } from "~/i18n"

export default defineComponent({
  props: { library: { type: Number, required: true } },
  emits: ["changed"],
  setup(props, { emit }) {
    const filter = ref("review"), page = ref(1), rows = ref<Missing[]>([]), selected = ref<Missing[]>([])
    const total = ref(0), busy = ref(false), issues = ref<Issue[]>([]), kind = ref(""), reason = ref("")
    let generation = 0
    async function load() {
      const ticket = ++generation
      selected.value = []
      rows.value = []
      total.value = 0
      const result = await readMedia<{total:number; content:Missing[]}>(`cleanup/missing?libraryId=${props.library}&disposition=${filter.value}&page=${page.value}&perPage=20`)
      if (generation !== ticket) return
      if (result.code !== 200 || !result.data) return toast.error(result.message)
      rows.value = result.data.content
      total.value = result.data.total
    }
    async function submit(action: string) {
      const ticket = generation
      const targets = selected.value.map(({ targetType, targetId, revision }) => ({targetType, targetId, revision}))
      const body = { libraryId: props.library, action, targets }
      busy.value = true
      try {
        const plan = await writeMedia<{previewId:string; executable:number; rows:Missing[]}>("cleanup/missing/preview", body)
        if (ticket !== generation) return
        if (plan.code !== 200 || !plan.data) return toast.error(plan.message)
        const description = t("media.flow.review_count", { count: plan.data.executable, files: plan.data.rows.reduce((n,r) => n+r.fileCount,0) })
          + "\n" + plan.data.rows.map(r => r.path + " " + r.reasons.map(reason => t("media.retention." + reason)).join(", ")).join("\n")
        if (!await confirm({title: t("media.flow." + action), description, danger: action === "remove"}) || ticket !== generation) return
        const resp = await writeMedia<{removed:number; kept:number; skipped:number; rows:{targetId:number;reason?:string}[]}>(
          "cleanup/missing/confirm", { ...body, previewId: plan.data.previewId, requestId: requestKey() })
        if (!resp.data || resp.code !== 200) return toast.error(resp.message)
        toast.info(t("media.flow.result", { count: resp.data.removed + resp.data.kept, skipped: resp.data.skipped }) +
          resp.data.rows.filter(r => r.reason).map(r => " #" + r.targetId + " " + r.reason).join(", "))
        emit("changed")
        await load()
      } finally { busy.value = false }
    }
    const issuePage = ref(1), moreIssues = ref(false)
    let issueGeneration = 0
    async function problems(next = 1) {
      const generation = ++issueGeneration
      const id = props.library
      const resp = await readMedia<Issue[]>(`libraries/${id}/issues?page=${next}`)
      if (id !== props.library || generation !== issueGeneration) return
      if (resp.code !== 200) return toast.error(resp.message)
      const rows = resp.data ?? []
      issuePage.value = next
      moreIssues.value = rows.some(i => rows.filter(r => r.kind === i.kind).length >= 100)
      const merged = next === 1 ? rows : [...issues.value, ...rows]
      issues.value = [...new Map(merged.map(i => [i.kind + ":" + i.id, i])).values()]
    }
    async function retry(issue: Issue) {
      busy.value = true
      try {
        const resp = await (issue.kind === "episode" ? writeMedia(`episode-downloads/${issue.id}/retry`, { stage: issue.reason, requestId: requestKey() }) : issue.kind === "scan" ? mediaScanLibrary(props.library) : issue.kind === "rss"
          ? mediaRetryRssCandidate(issue.id) : issue.kind === "scrape" ? mediaScrapeItem(issue.id) : mediaControlOperation(issue.id, "retry"))
        if (resp.code !== 200) toast.error(resp.message)
        await problems()
      } finally { busy.value = false }
    }
    watch(() => props.library, () => { issues.value = []; moreIssues.value = false; kind.value = reason.value = ""; page.value = 1; void load() }, { immediate:true })
    return () => <section style={{overflowWrap:"anywhere"}}>
      <h3>{t("media.flow.review")} · {total.value}</h3>
      <select value={filter.value} onChange={e => { filter.value = (e.target as HTMLSelectElement).value; page.value = 1; void load() }}>
        {["Review","Protected","Eligible"].map(k => <option value={k.toLowerCase()}>{t("media.retention." + k)}</option>)}
      </select>
      {rows.value.map(row => <div><label><input type="checkbox" disabled={busy.value || !row.allowedActions.length}
        checked={selected.value.includes(row)} onChange={() => selected.value = selected.value.includes(row)
          ? selected.value.filter(r => r !== row) : [...selected.value,row]} />
        {row.path} · {row.fileCount} {row.reasons.map(r => t("media.retention." + r)).join(" · ")}</label></div>)}
      <UiButton disabled={page.value <= 1} onClick={() => {page.value--; void load()}}>‹</UiButton> {page.value}
      <UiButton disabled={page.value * 20 >= total.value} onClick={() => {page.value++; void load()}}>›</UiButton>
      {["keep","remove"].map(action => <UiButton disabled={busy.value || !selected.value.length} onClick={() => void submit(action)}>{t("media.flow." + action)}</UiButton>)}
      <details>
        <summary onClick={() => void problems()}>{t("media.flow.issues")}</summary>
        <select value={kind.value} onChange={e => kind.value = (e.target as HTMLSelectElement).value}>
          {["","scan","scrape","rss","operation","episode"].map(k => <option value={k}>{k || "*"}</option>)}
        </select>
        <select value={reason.value} onChange={e => reason.value = (e.target as HTMLSelectElement).value}>
          {["", ...new Set(issues.value.map(i => i.reason))].map(r => <option value={r}>{r || "*"}</option>)}
        </select>
        {issues.value.filter(i => (!reason.value || i.reason === reason.value) && (!kind.value || i.kind === kind.value)).map(i => <div>{i.kind} #{i.id} · {i.path} · {i.reason}
          {i.itemId && <a href={`/media/item/${i.itemId}`}> · #{i.itemId} {i.taskId}</a>}
          {i.reason !== "review_task" && <UiButton disabled={busy.value} onClick={() => void retry(i)}>{t("media.flow.retry")}</UiButton>}</div>)}
        {moreIssues.value && <UiButton onClick={() => void problems(issuePage.value + 1)}>+ 100</UiButton>}
      </details>
    </section>
  },
})
