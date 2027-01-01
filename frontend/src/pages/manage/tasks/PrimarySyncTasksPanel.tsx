import { computed, defineComponent, onMounted, onUnmounted, ref, watch } from "vue"
import { UiButton, UiCard, UiInput, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { listPrimarySyncTasks, syncKinds, syncStates, type PrimarySyncTaskRow, type PrimarySyncTaskQuery, type SyncKind, type SyncState } from "~/api/media/primarySyncTasks"
import { getToken } from "~/api/client"
import { formatTime } from "~/utils/format"
import { t } from "~/i18n"
const tr = (key: string, params?: Record<string, string | number>) => t("primarySyncTasks." + key, params)
const PAGE_SIZE = 20
const tone = (state: SyncState) => state === "success" || state === "verified_content" ? "success" as const
  : state === "conflict" || state === "unknown" || state === "unrecognized" ? "warning" as const : "info" as const
const rowOf = (row: unknown) => row as PrimarySyncTaskRow

export default defineComponent({
  name: "PrimarySyncTasksPanel",
  setup() {
    const work = ref(""), target = ref(""), kind = ref("all"), state = ref("all")
    const applied = ref<Omit<PrimarySyncTaskQuery, "page" | "pageSize">>({})
    const page = ref(1), total = ref(0), rows = ref<PrimarySyncTaskRow[]>([])
    const loading = ref(false), closed = ref(false), error = ref(""), inputError = ref("")
    const pages = computed(() => Math.max(1, Math.ceil(total.value / PAGE_SIZE)))
    let generation = 0
    async function load(next = page.value) {
      const own = ++generation, token = getToken()
      if (!token) { closed.value = true; rows.value = []; total.value = 0; loading.value = false; return }
      loading.value = true; error.value = ""; rows.value = []; total.value = 0
      try {
        const response = await listPrimarySyncTasks({ ...applied.value, page: next, pageSize: PAGE_SIZE })
        if (own !== generation || token !== getToken()) return
        closed.value = response.code === 403
        if (closed.value) return
        if (response.code !== 200 || !response.data) { error.value = tr("unavailable"); return }
        page.value = response.data.page; total.value = response.data.total; rows.value = response.data.rows
        if (page.value > pages.value) void load(pages.value)
      } catch {
        if (own === generation) { closed.value = false; error.value = tr("unavailable") }
      } finally {
        if (own === generation) loading.value = false
      }
    }
    function apply() {
      const id = work.value.trim(), tid = target.value.trim()
      inputError.value = ""
      if (id && (!/^\d+$/.test(id) || !Number.isSafeInteger(Number(id)) || Number(id) <= 0)
        || tid && !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(tid)) {
        inputError.value = tr("filter_invalid"); return
      }
      applied.value = { workId: id ? Number(id) : undefined, targetId: tid || undefined,
        kind: kind.value === "all" ? undefined : kind.value as SyncKind,
        state: state.value === "all" ? undefined : state.value as SyncState }
      void load(1)
    }
    function clear() { work.value = ""; target.value = ""; kind.value = "all"; state.value = "all"; apply() }
    onMounted(() => void load(1))
    watch(getToken, () => { generation++; rows.value = []; total.value = 0; page.value = 1; applied.value = {}; work.value = ""; target.value = ""; state.value = "all"; kind.value = "all"; loading.value = false; closed.value = true; error.value = ""; inputError.value = "" }, { flush: "sync" })
    onUnmounted(() => { generation++ })
    return () => (
      <UiCard shadow="never" style={{ marginBottom: "var(--ol-space-4)" }} data-testid="primary-sync-tasks">
        <div class="ol-manage-toolbar"><h2 class="ol-manage-h2">{tr("title")}</h2>
          <div class="ol-manage-actions"><span class="ol-field-help">{tr("read_only")}</span>
            <UiButton size="small" loading={loading.value} onClick={() => void load()}>{t("global.refresh")}</UiButton>
          </div>
        </div>
        {closed.value ? <p class="ol-field-help">{tr("closed")}</p> : <>
          <div class="ol-manage-toolbar" style={{ flexWrap: "wrap", gap: "var(--ol-space-2)" }}>
            <div class="ol-manage-actions" style={{ flexWrap: "wrap", gap: "var(--ol-space-2)" }}>
              <UiInput size="small" aria-label={tr("work_id")} placeholder={tr("work_id")} modelValue={work.value} onUpdate:modelValue={(v: string) => { work.value = v }} style={{ width: "9rem" }} />
              <UiInput size="small" aria-label={tr("target_id")} placeholder={tr("target_id")} modelValue={target.value} onUpdate:modelValue={(v: string) => { target.value = v }} style={{ width: "16rem", maxWidth: "100%" }} />
              <UiSelect size="xs" aria-label={tr("kind")} modelValue={kind.value} onUpdate:modelValue={(v: string) => { kind.value = v }} style={{ width: "9rem" }}>
                <UiSelectOption value="all" label={tr("all_kinds")} />
                {syncKinds.map(k => <UiSelectOption key={k} value={k} label={tr("kind_" + k)} />)}
              </UiSelect>
              <UiSelect size="xs" aria-label={tr("result")} modelValue={state.value} onUpdate:modelValue={(v: string) => { state.value = v }} style={{ width: "10rem" }}>
                <UiSelectOption value="all" label={tr("all_results")} />
                {syncStates.map(s => <UiSelectOption key={s} value={s} label={tr("state_" + s)} />)}
              </UiSelect>
              <UiButton size="small" disabled={loading.value} onClick={apply}>{tr("filter")}</UiButton>
              <UiButton size="small" disabled={loading.value} onClick={clear}>{tr("clear")}</UiButton>
            </div>
          </div>
          {inputError.value && <p role="alert" class="ol-text-danger ol-field-help">{inputError.value}</p>}
          {error.value ? <p role="alert" class="ol-text-danger ol-field-help">{error.value}</p> :
            <VexTable data={rows.value} size="small" showOverflow={false} style={{ width: "100%" }} emptyText={loading.value ? tr("loading") : tr("empty")}>
              <VexColumn label={tr("work")} minWidth={170}>{{ default: ({ row }) => <div class="ol-task-name"><strong>{rowOf(row).title || "#" + rowOf(row).itemId}</strong><span class="ol-field-help">#{rowOf(row).itemId}</span></div> }}</VexColumn>
              <VexColumn label={tr("target")} minWidth={220}>{{ default: ({ row }) => <div class="ol-task-name"><strong>{tr("kind_" + rowOf(row).kind)}</strong><span class="ol-field-help">{rowOf(row).targetId}</span>{!rowOf(row).targetEnabled && <UiTag size="small" type="info">{tr("disabled_target")}</UiTag>}</div> }}</VexColumn>
              <VexColumn label={tr("result")} width={150}>{{ default: ({ row }) => <UiTag size="small" type={tone(rowOf(row).state)}>{tr("state_" + rowOf(row).state)}</UiTag> }}</VexColumn>
              <VexColumn label={tr("revisions")} minWidth={250}>{{ default: ({ row }) => <div class="ol-task-name">
                <span>{tr("metadata_revision")} v{rowOf(row).metadataRevision} · {tr("receipt_revision")} v{rowOf(row).receiptRevision}</span>
                <span class="ol-field-help">{tr("authority_revision")} v{rowOf(row).authorityRevision} · {tr("policy_revision")} v{rowOf(row).policyRevision}</span>
                <span class="ol-field-help">{tr("target_revision")} v{rowOf(row).targetRevision} / {tr("current_revision")} v{rowOf(row).currentTargetRevision}</span>
                <span class="ol-field-help">{tr("version_presence", { expected: tr(rowOf(row).hasExpectedVersion ? "present" : "absent"), actual: tr(rowOf(row).hasActualVersion ? "present" : "absent") })}</span>
              </div> }}</VexColumn>
              <VexColumn label={tr("attempts")} prop="attempts" width={85} />
              <VexColumn label={tr("updated")} width={175}>{{ default: ({ row }) => formatTime(rowOf(row).updatedAt) }}</VexColumn>
            </VexTable>}
          <div class="ol-manage-toolbar">
            <span class="ol-field-help" role="status">{tr("pagination", { page: page.value, pages: pages.value, total: total.value })}</span>
            <div class="ol-manage-actions">
              <UiButton size="small" disabled={loading.value || !!error.value || page.value <= 1} onClick={() => void load(page.value - 1)}>{tr("previous")}</UiButton>
              <UiButton size="small" disabled={loading.value || !!error.value || page.value >= pages.value} onClick={() => void load(page.value + 1)}>{tr("next")}</UiButton>
            </div>
          </div>
        </>}
      </UiCard>
    )
  },
})