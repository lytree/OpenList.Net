import PrimaryMetadataPanel from "./PrimaryMetadataPanel"
import LibraryRootDraftDialog from "./LibraryRootDraftDialog"
import SeriesFolderDialog from "./SeriesFolderDialog"
import { useRouter } from "vue-router"
import { defineComponent, computed, nextTick, onMounted, onUnmounted, reactive, ref } from "vue"
import { UiAlert, UiButton, UiCard, UiDialog, UiDialogBackdrop, UiDialogBody,  UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiForm, UiFormField, UiIcon, UiInput, UiProgress, UiSelect, UiSelectOption, UiSwitch, UiTag, confirm, toast } from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { Close, Delete, Edit, Film, Folder, List, MagicStick, Plus, Refresh, Search, VideoPause, VideoPlay } from "~/ui/icons"
import {
  mediaCancelScrape,
  mediaCreateLibrary,
  mediaDeleteLibrary,
  mediaListLibraries,
  mediaListScanLogs,
  mediaListScanTasks,
  mediaListScrapeTasks,
  mediaScanLibrary,
  mediaScrapeLibrary,
  mediaStopScan,
  mediaUpdateLibrary,
  type MediaLibrary,
  type MixedScrapeRule,
  type MediaScanLog,
  type MediaScanTask,
  type MediaScrapeStatus,
} from "~/api/media"
import { useUserStore } from "~/stores/user"
import { useIsPhone } from "~/composables/useIsPhone"
import { formatTime } from "~/utils/format"
import {
  formatScanCounts,
  libraryTypeKey,
  normalizeScanState,
  scanLogSummary,
  scanTagType,
  scrapeOfLibrary,
  scrapeProgress,
  taskOfLibrary,
} from "~/utils/mediaManage"
import { t } from "~/i18n"
import { mediaListRootDrafts, type RootDrafts } from "~/api/media/roots"
import "./mediaManagement.scss"

/**
 * 媒体库管理台（M4 · manage）。
 *
 * 后端契约要点（都以 C# 为真源，别想当然）：
 * 1. 库 CRUD / 触发扫描 / 触发刮削均仅管理员可用；扫描进度 `GET /media/manage/library/libraries/{id}/scan`
 *    仅管理员可读（挂在库 id 粒度上）。行内状态徽标统一走跨库的 `GET /media/manage/tasks/scan`
 *    —— 一次取回全部库的运行进度 + 最近结果，避免逐行轮询。
 * 2. 重复触发同库扫描返回 409（Resp.code != 200），按普通失败提示即可，不需要特殊分支。
 *    刮削同理，但多一种码：400 + 「no pending items」表示没有待刮削条目（按钮此时已置灰，
 *    走到这里是并发竞态），409 表示已有一轮在跑。
 * 3. 删除库会连带删条目/文件/个人状态，确认文案必须说清楚。
 * 4. 整库刮削是 fire-and-forget：POST 立即返回，进度靠轮询 `GET /media/manage/tasks/scrape`。
 *    它只吃 Pending 条目、单轮上限 2000、每条间隔 250ms；Unmatched 不会被再次触碰
 *    （重试只能逐条走详情页），所以两个计数必须分开显示。
 */

interface LibraryForm {
  name: string
  path: string
  type: number
  autoScan: boolean
  isPrivate: boolean
  language: string
  /** 白名单 / 黑名单：一行一个正则（相对库根路径匹配视频文件）。 */
  include: string
  exclude: string
  /** 混合库自定义刮削规则（仅 type === Mixed 时展示与使用）。 */
  scrapeRules: MixedScrapeRule[]
}

function emptyForm(): LibraryForm {
  return {
    name: "",
    path: "",
    type: 2,
    autoScan: false,
    isPrivate: true,
    language: "",
    include: "",
    exclude: "",
    scrapeRules: [],
  }
}

function newScrapeRule(): MixedScrapeRule {
  return { enabled: true, match: "prefix", pattern: "", provider: "tmdb", media_type: "" }
}

export default defineComponent({
  name: "MediaLibrariesPage",
  setup() {
    const user = useUserStore()
    const isPhone = useIsPhone()
    const router = useRouter()

    const seriesLibrary = ref<MediaLibrary>()
    const rootLibrary = ref<MediaLibrary>()
    const rows = ref<MediaLibrary[]>([])
    const tasks = ref<MediaScanTask[]>([])
    const scrapes = ref<MediaScrapeStatus[]>([])
    const loading = ref(false)
    const error = ref("")

    const dialogVisible = ref(false)
    const editing = ref<MediaLibrary | null>(null)
    const saving = ref(false)
    const pendingReadback = ref<number>()
    const form = reactive<LibraryForm>(emptyForm())

    const logsVisible = ref(false)
    const logsFor = ref<MediaLibrary | null>(null)
    const logs = ref<MediaScanLog[]>([])
    const logsLoading = ref(false)

    const search = ref("")
    const detailActive = ref(false)
    const choosing = ref(false)
    const taskBusy = ref(false)
    const deleting = ref(false)
    const baseline = ref(JSON.stringify(emptyForm()))
    const roots = ref<RootDrafts>()
    const rootsLoading = ref(false)
    const rootsError = ref("")
    let rootController: AbortController | undefined
    let listSequence = 0
    let disposed = false
    let tasksBusy = false
    let lastFocus: HTMLElement | null = null
    const ui = (key: string) => t("media.manage.library_workbench_" + key)
    const signature = (model: LibraryForm) => JSON.stringify(model)
    const dirty = computed(() => detailActive.value && signature(form) !== baseline.value)
    const selected = computed(() => editing.value ? rows.value.find(r => r.id === editing.value?.id) : undefined)
    const conflict = computed(() => !!editing.value && (pendingReadback.value != null || !selected.value || signature(formFromRow(selected.value)) !== baseline.value))
    const filtered = computed(() => {
      const q = search.value.trim().toLocaleLowerCase()
      return q ? rows.value.filter(r => (r.name + " " + r.path).toLocaleLowerCase().includes(q)) : rows.value
    })

    function formFromRow(row: MediaLibrary): LibraryForm {
      return { name: row.name, path: row.path, type: row.type, autoScan: row.auto_scan,
        isPrivate: row.private === true, language: row.metadata_language ?? "", include: row.include_regexes ?? "",
        exclude: row.exclude_regexes ?? "", scrapeRules: (row.scrape_rules ?? []).map(r => ({ ...r, enabled: r.enabled !== false })) }
    }
    async function loadRootSummary(id?: number) {
      rootController?.abort(); roots.value = undefined; rootsError.value = ""; rootsLoading.value = false
      if (id == null || !user.isLogin) return
      const ctl = new AbortController(); rootController = ctl; rootsLoading.value = true
      try {
        const res = await mediaListRootDrafts(id, ctl.signal)
        if (ctl.signal.aborted || disposed || editing.value?.id !== id) return
        if (res.code === 200 && res.data?.libraryId === id) roots.value = res.data
        else rootsError.value = res.message || ui("roots_unknown")
      } catch { if (!ctl.signal.aborted && !disposed) rootsError.value = ui("roots_unknown") }
      finally { if (rootController === ctl) rootsLoading.value = false }
    }
    function assignDetail(row: MediaLibrary | null, reveal = true) {
      pendingReadback.value = undefined; editing.value = row; detailActive.value = true
      Object.assign(form, row ? formFromRow(row) : emptyForm())
      baseline.value = signature(form)
      if (reveal && isPhone.value) dialogVisible.value = true
      void loadRootSummary(row?.id)
    }
    function clearDetail() {
      rootController?.abort(); roots.value = undefined; rootsLoading.value = false
      pendingReadback.value = undefined; detailActive.value = false; editing.value = null; dialogVisible.value = false
    }
    async function allowDiscard() {
      if (saving.value || choosing.value || deleting.value || taskBusy.value || pendingReadback.value != null) return false
      if (!dirty.value) return true
      choosing.value = true
      try { return await confirm({ title: ui("discard_title"), description: ui("discard_hint"),
        confirmText: ui("discard"), cancelText: t("media.cancel") }) }
      finally { choosing.value = false }
    }
    function rememberFocus() { lastFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null }
    async function closeMobile() {
      if (!dialogVisible.value) return
      if (pendingReadback.value != null) { dialogVisible.value = false; await nextTick(); lastFocus?.focus(); return }
      if (!(await allowDiscard())) return
      if (editing.value && selected.value) assignDetail(selected.value, false)
      else clearDetail()
      dialogVisible.value = false; await nextTick(); lastFocus?.focus()
    }
    function resetDraft() {
      if (saving.value || pendingReadback.value != null) return
      if (editing.value) {
        if (selected.value) assignDetail(selected.value, false)
        else clearDetail()
      } else assignDetail(null, false)
    }

    let timer: number | undefined

    async function load() {
      const sequence = ++listSequence
      loading.value = true; error.value = ""
      try {
        const resp = await mediaListLibraries()
        if (disposed || sequence !== listSequence) return
        if (resp.code !== 200 || !Array.isArray(resp.data)) { error.value = resp.message || ui("load_failed"); return }
        rows.value = resp.data
        if (pendingReadback.value != null) {
          const saved = rows.value.find(r => r.id === pendingReadback.value)
          if (saved) { assignDetail(saved, false); dialogVisible.value = false }
          else error.value = ui("readback_failed")
        }
        if (!detailActive.value && !isPhone.value && rows.value.length) assignDetail(rows.value[0], false)
        else if (editing.value && !selected.value && !dirty.value && !saving.value) clearDetail()
      } catch { if (!disposed && sequence === listSequence) error.value = ui("load_failed") }
      finally { if (!disposed && sequence === listSequence) loading.value = false }
    }

    const prevRunning = new Set<number>()

    async function loadTasks() {
      if (tasksBusy || disposed) return
      tasksBusy = true
      try {
      // 扫描与刮削各有一个「跨库聚合」接口，同一频率一起取：
      // 逐库请求的话，一个库两条，20 个库每 2.5s 就是 40 个请求。
      const [taskResp, scrapeResp] = await Promise.all([mediaListScanTasks(), mediaListScrapeTasks()])

      // 未登录拿不到刮削状态（403），此时保持空数组，列显示 "-"、按钮整列不渲染。
      if (disposed) return
      if (scrapeResp.code === 200) scrapes.value = scrapeResp.data

      if (taskResp.code !== 200) return
      tasks.value = taskResp.data
      const nowRunning = new Set(taskResp.data.filter((t) => t.is_running).map((t) => t.library_id))
      // 有库从 running 走到结束（完成/失败/取消）：行内 last_scan_at 已过期，补一次列表刷新
      const finished = [...prevRunning].some((id) => !nowRunning.has(id))
      prevRunning.clear()
      nowRunning.forEach((id) => prevRunning.add(id))
      if (finished) void load()
      } catch { /* Keep last verified task snapshot; no new state is inferred. */ } finally { tasksBusy = false }
    }

    onMounted(() => {
      void load()
      void loadTasks()
      // 扫描是后台任务：页面驻留期间低频轮询跨库任务卡，覆盖进度与结果刷新
      timer = window.setInterval(() => void loadTasks(), 2500)
    })
    onUnmounted(() => { disposed = true; listSequence++; rootController?.abort(); window.clearInterval(timer) })

    function taskOf(row: MediaLibrary): MediaScanTask | null {
      return taskOfLibrary(tasks.value, row.id)
    }

    function scrapeOf(row: MediaLibrary): MediaScrapeStatus | null {
      return scrapeOfLibrary(scrapes.value, row.id)
    }

    /** 刮削按钮置灰条件：拿不到状态（无权限/首次加载）、正在跑、或没有待刮削条目。 */
    function scrapeDisabled(row: MediaLibrary): boolean {
      const status = scrapeOf(row)
      return !status || status.running || status.pending === 0 || status.scrape_disabled === true
    }

    /** 置灰时给出原因，否则按钮是灰的又没有说明，只能靠猜。 */
    function scrapeTitle(row: MediaLibrary): string {
      const status = scrapeOf(row)
      if (!status) return t("media.manage.scrape")
      if (status.running) return t("media.manage.scrape_running")
      if (status.scrape_disabled) return t("media.manage.scrape_disabled_mixed")
      if (status.pending === 0) return t("media.manage.scrape_nothing")
      return t("media.manage.scrape_hint", { count: status.pending })
    }

    async function openCreate() {
      if (!user.isLogin || !(await allowDiscard())) return
      rememberFocus(); assignDetail(null)
    }

    async function openEdit(row: MediaLibrary) {
      if (saving.value || choosing.value || deleting.value || taskBusy.value) return
      if (detailActive.value && editing.value?.id === row.id) {
        if (isPhone.value) { rememberFocus(); dialogVisible.value = true }
        return
      }
      if (!(await allowDiscard())) return
      rememberFocus(); assignDetail(row)
    }


    function updateScrapeRule(index: number, patch: Partial<MixedScrapeRule>) {
      form.scrapeRules = form.scrapeRules.map((r, i) => (i === index ? { ...r, ...patch } : r))
    }

    async function onSave() {
      if (saving.value || choosing.value || deleting.value || taskBusy.value || !detailActive.value || !user.isLogin) return
      if (!form.name.trim()) { toast.warning(t("media.name_required")); return }
      if (!form.path.startsWith("/")) { toast.warning(t("media.path_required")); return }
      if (form.scrapeRules.some(r => !r.pattern.trim())) { toast.warning(t("media.manage.scrape_rule_pattern_required")); return }
      const scrapeRules: MixedScrapeRule[] = form.scrapeRules.map(r => ({
        ...(r.name?.trim() ? { name: r.name.trim() } : {}), enabled: r.enabled !== false,
        match: r.match, pattern: r.pattern.trim(), provider: r.provider,
        ...(r.provider === "tmdb" && r.media_type ? { media_type: r.media_type } : { media_type: null }),
      }))
      const payload = { name: form.name.trim(), type: form.type, auto_scan: form.autoScan, private: form.isPrivate,
        metadata_language: form.language.trim(), include_regexes: form.include, exclude_regexes: form.exclude, scrape_rules: scrapeRules }
      const existing = editing.value
      saving.value = true
      try {
        if (existing) {
          // The existing API has no conditional revision parameter. Re-read
          // editable values before submitting; refuse an observed conflicting
          // edit. This is not a claim of server-side atomic optimistic locking.
          const fresh = await mediaListLibraries()
          if (disposed) return
          if (fresh.code !== 200 || !Array.isArray(fresh.data)) { toast.error(fresh.message || ui("load_failed")); return }
          rows.value = fresh.data
          const actual = fresh.data.find(r => r.id === existing.id)
          if (!actual || signature(formFromRow(actual)) !== baseline.value) { toast.warning(ui("conflict")); return }
        }
        if (existing) {
          const resp = await mediaUpdateLibrary(existing.id, payload)
          if (disposed) return
          if (resp.code !== 200) { toast.error(resp.message || ui("save_failed")); return }
          // UpdateAsync returns Resp.Ok() without a library DTO. Read the
          // authoritative saved row; a failed readback is not a failed write.
          pendingReadback.value = existing.id
          baseline.value = signature(form)
          toast.success(t("media.saved"))
          await load()
          if (pendingReadback.value != null) toast.warning(ui("readback_failed"))
        } else {
          const resp = await mediaCreateLibrary({ ...payload, path: form.path.trim() })
          if (disposed) return
          if (resp.code !== 200 || !resp.data) { toast.error(resp.message || ui("save_failed")); return }
          toast.success(t("media.created"))
          rows.value = [...rows.value.filter(r => r.id !== resp.data.id), resp.data]
          search.value = ""
          assignDetail(resp.data, false)
          dialogVisible.value = false
          await load()
        }
        if (isPhone.value) { await nextTick(); lastFocus?.focus() }
      } catch { if (!disposed) toast.error(ui("save_failed")) }
      finally { saving.value = false }
    }


    async function runTask(action: () => Promise<void>) {
      if (taskBusy.value || saving.value || deleting.value || dirty.value || conflict.value) return
      taskBusy.value = true
      try { await action() }
      catch { if (!disposed) toast.error(ui("load_failed")) }
      finally { taskBusy.value = false }
    }
    async function onScan(row: MediaLibrary) {
      const resp = await mediaScanLibrary(row.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("media.scan_started", { name: row.name }))
      await loadTasks()
    }

    async function onStop(row: MediaLibrary) {
      const resp = await mediaStopScan(row.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      await loadTasks()
    }

    async function onScrape(row: MediaLibrary) {
      const status = scrapeOf(row)
      // 按钮此时应当已置灰，这里兜一层：别人刚刮完的竞态下，不该弹出一个必然失败的确认框
      if (!status || status.running || status.scrape_disabled || status.pending === 0) {
        toast.warning(t("media.manage.scrape_nothing"))
        return
      }
      const ok = await confirm({
        title: t("media.manage.scrape"),
        description: t("media.manage.scrape_confirm", { name: row.name, count: status.pending }),
        confirmText: t("media.manage.scrape_start"),
        cancelText: t("media.cancel"),
      })
      if (!ok) return
      const resp = await mediaScrapeLibrary(row.id)
      if (resp.code === 409) {
        // 已有一轮在跑：不是失败，改成提示并刷新，让进度列接管
        toast.warning(t("media.manage.scrape_running"))
        await loadTasks()
        return
      }
      if (resp.code !== 200) {
        // provider 未配置时后端会带上要配哪个设置项（media_tmdb_api_key），
        // 原样透出比这里另造一句「刮削失败」有用得多
        toast.error(resp.message)
        return
      }
      toast.success(t("media.manage.scrape_started", { name: row.name }))
      await loadTasks()
    }

    /**
     * 中止正在跑的一轮整库刮削。
     *
     * 后端只是发出取消请求：轮询里每条之间隔 250ms，所以最迟约 250ms 后
     * `running` 才会变 false。这里立刻刷新一次让按钮切回「刮削」，进度列
     * 由 2.5s 的轮询接管，避免用户以为没生效而连点。
     */
    async function onCancelScrape(row: MediaLibrary) {
      const resp = await mediaCancelScrape(row.id)
      if (resp.code !== 200) {
        // 400＝这一轮刚好自己跑完了：不是错误，刷新即可
        toast.warning(resp.message)
        await loadTasks()
        return
      }
      toast.success(t("media.manage.scrape_cancelled", { name: row.name }))
      await loadTasks()
    }

    async function openLogs(row: MediaLibrary) {
      logsFor.value = row
      logsVisible.value = true
      logsLoading.value = true; logs.value = []
      try {
        const resp = await mediaListScanLogs(row.id, 20)
        if (disposed || logsFor.value?.id !== row.id) return
        if (resp.code === 200) logs.value = resp.data
        else toast.error(resp.message)
      } catch { if (!disposed) toast.error(ui("load_failed")) }
      finally { if (logsFor.value?.id === row.id) logsLoading.value = false }
    }

    async function onDelete(row: MediaLibrary) {
      if (saving.value || deleting.value || taskBusy.value || choosing.value) return
      if (editing.value?.id === row.id && !(await allowDiscard())) return
      deleting.value = true
      try {
        const ok = await confirm({
          title: t("media.delete"), description: t("media.confirm_delete", { name: row.name }),
          danger: true, confirmText: t("media.delete"), cancelText: t("media.cancel"),
        })
        if (!ok) return
        const resp = await mediaDeleteLibrary(row.id)
        if (resp.code !== 200) { toast.error(resp.message); return }
        toast.success(t("media.deleted"))
        rows.value = rows.value.filter(r => r.id !== row.id)
        if (editing.value?.id === row.id) clearDetail()
        await Promise.all([load(), loadTasks()])
      } catch { if (!disposed) toast.error(ui("save_failed")) }
      finally { deleting.value = false }
    }

    function formFields() { return (
<UiForm labelPosition="top" gap={12}>
                  <UiFormField label={t("media.field_name")} required={true}>
                    <UiInput
                      aria-label={t("media.field_name")} modelValue={form.name}
                      placeholder={t("media.field_name_placeholder")}

                      onUpdate:modelValue={(v: string) => (form.name = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("media.field_path")}
                    required={!editing.value}
                    description={t(editing.value ? "media.manage.edit_path_locked" : "media.field_path_hint")}
                  >
                    <UiInput
                      aria-label={t("media.field_path")} modelValue={form.path}
                      disabled={!!editing.value}
                      placeholder="/media/movies"
                      onUpdate:modelValue={(v: string) => (form.path = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("media.field_type")}>
                    <UiSelect aria-label={t("media.field_type")} modelValue={form.type} onUpdate:modelValue={(v: number) => (form.type = v)}>
                      <UiSelectOption label={t("media.type_movie")} value={0} />
                      <UiSelectOption label={t("media.type_tv")} value={1} />
                      <UiSelectOption label={t("media.type_mixed")} value={2} />
                      <UiSelectOption label={t("media.type_code")} value={3} />
                    </UiSelect>
                  </UiFormField>
                  {form.type === 2 && (
                    <UiFormField label={t("media.manage.field_scrape_rules")} description={t("media.manage.field_scrape_rules_hint")}>
                      <div class="ol-field-col" style={{ width: "100%", display: "flex", flexDirection: "column", gap: "8px" }}>
                        {form.scrapeRules.length === 0 && (
                          <span class="ol-field-help">{t("media.manage.scrape_rule_empty")}</span>
                        )}
                        {form.scrapeRules.map((rule, idx) => (
                          <div
                            key={idx}
                            style={{
                              border: "1px solid var(--ol-border, #dcdfe6)",
                              borderRadius: "6px",
                              padding: "8px",
                              display: "flex",
                              flexDirection: "column",
                              gap: "6px",
                            }}
                          >
                            <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
                              <UiSwitch
                                aria-label={t("media.manage.scrape_rule_name") + " " + (idx+1)} modelValue={rule.enabled !== false}
                                onUpdate:modelValue={(v: boolean | string | number) => updateScrapeRule(idx, { enabled: !!v })}
                              />
                              <UiInput
                                aria-label={t("media.manage.scrape_rule_name") + " " + (idx+1)} modelValue={rule.name ?? ""}
                                placeholder={t("media.manage.scrape_rule_name")}
                                style={{ flex: "1", minWidth: "0" }}
                                onUpdate:modelValue={(v: string) => updateScrapeRule(idx, { name: v })}
                              />
                              <UiButton
                                size="small"
                                variant="destructive"
                                plain={true}
                                onClick={() => (form.scrapeRules = form.scrapeRules.filter((_, i) => i !== idx))}
                              >
                                {t("media.delete")}
                              </UiButton>
                            </div>
                            <div style={{ display: "flex", alignItems: "center", gap: "6px", flexWrap: "wrap" }}>
                              <UiSelect
                                aria-label={t("media.manage.scrape_rule_match_prefix") + " " + (idx+1)} modelValue={rule.match}
                                style={{ width: "112px", flexShrink: "0" }}
                                onUpdate:modelValue={(v: string) => updateScrapeRule(idx, { match: v as MixedScrapeRule["match"] })}
                              >
                                <UiSelectOption label={t("media.manage.scrape_rule_match_prefix")} value="prefix" />
                                <UiSelectOption label={t("media.manage.scrape_rule_match_contains")} value="contains" />
                                <UiSelectOption label={t("media.manage.scrape_rule_match_regex")} value="regex" />
                              </UiSelect>
                              <UiInput
                                aria-label={t("media.manage.scrape_rule_pattern_required") + " " + (idx+1)} modelValue={rule.pattern}
                                placeholder={t("media.manage.scrape_rule_pattern")}
                                style={{ flex: "1", minWidth: "160px" }}
                                onUpdate:modelValue={(v: string) => updateScrapeRule(idx, { pattern: v })}
                              />
                              <UiSelect
                                aria-label={t("media.manage.scrape_rule_provider_tmdb") + " " + (idx+1)} modelValue={rule.provider}
                                style={{ width: "116px", flexShrink: "0" }}
                                onUpdate:modelValue={(v: string) => updateScrapeRule(idx, { provider: v as MixedScrapeRule["provider"] })}
                              >
                                <UiSelectOption label={t("media.manage.scrape_rule_provider_tmdb")} value="tmdb" />
                                <UiSelectOption label={t("media.manage.scrape_rule_provider_code")} value="code" />
                                <UiSelectOption label={t("media.manage.scrape_rule_provider_none")} value="none" />
                              </UiSelect>
                            </div>
                            {rule.provider === "tmdb" && (
                              <UiSelect
                                aria-label={t("media.manage.scrape_rule_media_auto") + " " + (idx+1)} modelValue={rule.media_type || ""}
                                onUpdate:modelValue={(v: string) => updateScrapeRule(idx, { media_type: v as MixedScrapeRule["media_type"] })}
                              >
                                <UiSelectOption label={t("media.manage.scrape_rule_media_auto")} value="" />
                                <UiSelectOption label={t("media.manage.scrape_rule_media_movie")} value="movie" />
                                <UiSelectOption label={t("media.manage.scrape_rule_media_tv")} value="tv" />
                              </UiSelect>
                            )}
                          </div>
                        ))}
                        <div>
                          <UiButton size="small" onClick={() => (form.scrapeRules = [...form.scrapeRules, newScrapeRule()])}>
                            <UiIcon>
                              <Plus />
                            </UiIcon>
                            {t("media.manage.scrape_rule_add")}
                          </UiButton>
                        </div>
                      </div>
                    </UiFormField>
                  )}
                  <UiFormField label={t("media.manage.field_auto_scan")}>
                    <div class="ol-field-col">
                      <UiSwitch
                        aria-label={t("media.manage.field_auto_scan")} modelValue={form.autoScan}
                        onUpdate:modelValue={(v: boolean | string | number) => (form.autoScan = !!v)}
                      />
                      <span class="ol-field-help">{t("media.manage.field_auto_scan_hint")}</span>
                    </div>
                  </UiFormField>
                  <UiFormField label={t("media.manage.field_private")}>
                    <div class="ol-field-col">
                      <UiSwitch
                        aria-label={t("media.manage.field_private")} modelValue={form.isPrivate}
                        onUpdate:modelValue={(v: boolean | string | number) => (form.isPrivate = !!v)}
                      />
                      <span class="ol-field-help">{t("media.manage.field_private_hint")}</span>
                    </div>
                  </UiFormField>
                  <UiFormField
                    label={t("media.manage.field_language")}
                    description={t("media.manage.field_language_hint")}
                  >
                    <UiInput
                      aria-label={t("media.manage.field_language")} modelValue={form.language}
                      placeholder="zh-CN"
                      onUpdate:modelValue={(v: string) => (form.language = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("media.manage.field_include")}
                    description={t("media.manage.field_include_hint")}
                  >
                    <UiInput
                      type="textarea"
                      rows={3}
                      aria-label={t("media.manage.field_include")} modelValue={form.include}
                      placeholder={"^/Movies/\n/剧集/.*\\.mkv$"}
                      onUpdate:modelValue={(v: string) => (form.include = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("media.manage.field_exclude")}
                    description={t("media.manage.field_exclude_hint")}
                  >
                    <UiInput
                      type="textarea"
                      rows={3}
                      aria-label={t("media.manage.field_exclude")} modelValue={form.exclude}
                      placeholder={"^/Sample/\n\\.trailer\\.mp4$"}
                      onUpdate:modelValue={(v: string) => (form.exclude = v)}
                    />
                  </UiFormField>
                </UiForm>
    ) }
    async function navigate(to: Parameters<typeof router.push>[0]) {
      if (await allowDiscard()) void router.push(to)
    }
    function openRoots(row: MediaLibrary) {
      if (dirty.value || conflict.value || saving.value) return
      rootLibrary.value = row
      if (isPhone.value) dialogVisible.value = false
    }
    function closeRoots() {
      const id = rootLibrary.value?.id
      rootLibrary.value = undefined
      if (editing.value?.id === id) {
        void loadRootSummary(id)
        if (isPhone.value) dialogVisible.value = true
      }
    }
    function openSeries(row: MediaLibrary) {
      if (dirty.value || conflict.value || saving.value) return
      seriesLibrary.value = row
      if (isPhone.value) dialogVisible.value = false
    }
    function closeSeries() {
      seriesLibrary.value = undefined
      if (isPhone.value && detailActive.value) dialogVisible.value = true
    }
    function compactStatus(row: MediaLibrary) {
      const task = taskOf(row)
      const state = normalizeScanState(task?.state)
      return <div class="ol-library-status" title={task?.error || task?.current_path || ""}>
        <UiTag size="small" type={scanTagType(task?.state)}>{t("media.manage.state_" + state)}</UiTag>
        {state === "running" && <span class="ol-field-help">{task?.found ?? 0}…</span>}
      </div>
    }
    function taskDetails(row: MediaLibrary) {
      const task = taskOf(row), s = scrapeOf(row), state = normalizeScanState(task?.state)
      const locked = dirty.value || conflict.value || saving.value || deleting.value || taskBusy.value || !user.isLogin
      return <section class="ol-library-section" aria-label={ui("tasks")}>
        <div class="ol-library-section-heading"><h3>{ui("tasks")}</h3>
          <span class="ol-field-help">{row.last_scan_at ? formatTime(row.last_scan_at) : "—"}</span></div>
        {compactStatus(row)}
        {state !== "running" && task && (task.added || task.updated || task.removed) > 0 &&
          <span class="ol-field-help">{formatScanCounts(task)}</span>}
        {task?.state === "failed" && task.error && <UiAlert type="error" title={task.error} closable={false} />}
        {s?.running ? <div class="ol-media-scrape-progress">
          <UiProgress percentage={scrapeProgress(s)} strokeWidth={6} showText={false} />
          <span class="ol-field-help">{scrapeProgress(s)}% · {t("media.manage.scrape_left", { count: Math.max(s.batch_size - s.batch_done, 0) })}</span>
        </div> : s && <div class="ol-library-status">
          <UiTag size="small" type="info">{t("media.manage.scrape_pending", { count: s.pending })}</UiTag>
          {s.unmatched > 0 && <UiTag size="small" type="danger">{t("media.manage.scrape_unmatched", { count: s.unmatched })}</UiTag>}
          {s.pending === 0 && s.matched > 0 && <UiTag size="small" type="success">{t("media.manage.scrape_matched", { count: s.matched })}</UiTag>}
          {s.failed > 0 && <span class="ol-field-help" title={s.error ?? ""}>{t("media.manage.scrape_failed", { count: s.failed })}</span>}
        </div>}
        <div class="ol-library-actions">
          <UiButton size="small" disabled={locked} {...{ title: state === "running" ? t("media.manage.stop_scan") : t("media.scan") }}
            aria-label={state === "running" ? t("media.manage.stop_scan") : t("media.scan")}
            onClick={() => void runTask(() => state === "running" ? onStop(row) : onScan(row))}>
            <UiIcon>{state === "running" ? <VideoPause /> : <VideoPlay />}</UiIcon>
          </UiButton>
          <UiButton size="small" disabled={locked || (!s?.running && scrapeDisabled(row))}
            {...{ title: s?.running ? t("media.manage.scrape_cancel") : scrapeTitle(row) }}
            aria-label={s?.running ? t("media.manage.scrape_cancel") : t("media.manage.scrape")}
            onClick={() => void runTask(() => s?.running ? onCancelScrape(row) : onScrape(row))}>
            <UiIcon>{s?.running ? <Close /> : <MagicStick />}</UiIcon>
          </UiButton>
          <UiButton size="small" {...{ title: t("media.manage.logs") }} aria-label={t("media.manage.logs")} onClick={() => void openLogs(row)}>
            <UiIcon><List /></UiIcon>{t("media.manage.logs")}
          </UiButton>
          {task?.state === "failed" && <UiButton size="small" onClick={() => void navigate("/@manage/storages")}>{t("media.manage.view_storage")}</UiButton>}
        </div>
        {dirty.value && <span class="ol-field-help">{ui("save_before_tasks")}</span>}
      </section>
    }
    function rootDetails(row: MediaLibrary) {
      const locked = dirty.value || conflict.value || saving.value || deleting.value || taskBusy.value || !user.isLogin
      return <section class="ol-library-section" aria-label={t("media.manage.root_title")}>
        <div class="ol-library-section-heading"><h3>{t("media.manage.root_title")}</h3>
          <UiButton size="small" disabled={locked} {...{ title: t("media.manage.root_title") }} onClick={() => openRoots(row)}>
            <UiIcon><Folder /></UiIcon>{ui("manage_roots")}
          </UiButton></div>
        <div class="ol-library-root"><UiIcon><Folder /></UiIcon><span class="ol-mono" title={row.path}>{row.path}</span>
          <UiTag size="small" type={roots.value?.primary.valid === false ? "danger" : "info"}>{t("media.manage.root_primary")}</UiTag></div>
        {rootsLoading.value ? <span role="status" class="ol-field-help">{ui("roots_loading")}</span>
          : roots.value ? <><span class="ol-field-help">{ui("additional_count")} {roots.value.drafts.length}</span>
            {roots.value.drafts.map(root => <div key={root.id} class="ol-library-root">
              <UiIcon><Folder /></UiIcon><span class="ol-mono" title={root.path}>{root.path}</span>
              <UiTag size="small" type={root.conflict ? "danger" : "info"}>{
                root.conflict ? t("media.manage.root_conflict") : root.reserved ? t("media.manage.root_reserved") : ui("unreserved")
              }</UiTag>
            </div>)}</> : rootsError.value ? <div role="alert" class="ol-library-inline-error">
            <span>{ui("roots_unknown")}</span><UiButton size="small" {...{ title: t("global.refresh") }} aria-label={t("global.refresh")} onClick={() => void loadRootSummary(row.id)}><UiIcon><Refresh /></UiIcon></UiButton>
          </div> : null}
        <div class="ol-library-actions">
          <UiButton size="small" disabled={locked} onClick={() => void navigate({ name: "manage-media-policy", query: { library: row.id } })}>{t("media.profile")}</UiButton>
          <UiButton size="small" disabled={locked || taskOf(row)?.state === "running"} onClick={() => openSeries(row)}>{t("media.manage.series_folders")}</UiButton>
        </div>
        {dirty.value && <span class="ol-field-help">{ui("save_before_tasks")}</span>}
      </section>
    }
    function detail() {
      const row = selected.value
      const creating = editing.value === null
      return <section class="ol-library-detail" aria-label={creating ? t("media.manage.create_title") : ui("configuration")}>
        <div class="ol-library-detail-scroll">
        <div class="ol-library-detail-heading">
          <div><h3>{creating ? t("media.manage.create_title") : row?.name ?? editing.value?.name}</h3>
            <p class="ol-field-help">{creating ? ui("create_hint") : ui("edit_hint")}</p></div>
          {dirty.value && <UiTag size="small" type="warning">{ui("unsaved")}</UiTag>}
        </div>
        {conflict.value && <UiAlert type="warning" title={ui(pendingReadback.value != null ? "readback_failed" : "conflict")} closable={false} />}
        {pendingReadback.value != null && <div class="ol-library-actions"><UiButton size="small" loading={loading.value} onClick={() => void load()}><UiIcon><Refresh /></UiIcon>{ui("readback_refresh")}</UiButton></div>}
        {row && rootDetails(row)}
        {row && <PrimaryMetadataPanel libraryId={row.id}/> }
        <section class="ol-library-section">
          <h3>{ui("configuration")}</h3>
          <fieldset class="ol-library-fields" disabled={saving.value || pendingReadback.value != null || !user.isLogin}>
            {formFields()}
          </fieldset>
        </section>
        {row && taskDetails(row)}
        </div>
        <div class="ol-library-footer">
          {row && <UiButton size="small" variant="destructive" plain={true} aria-label={t("media.delete")} {...{ title: t("media.delete") }}
            disabled={saving.value || pendingReadback.value != null || !user.isLogin} onClick={() => void onDelete(row)}><UiIcon><Delete /></UiIcon></UiButton>}
          <div class="ol-library-footer-spacer"/>
          {isPhone.value && <UiButton size="small" disabled={saving.value} onClick={() => void closeMobile()}>{t("media.cancel")}</UiButton>}
          <UiButton size="small" disabled={saving.value || pendingReadback.value != null || (!dirty.value && !conflict.value)} onClick={resetDraft}>{ui("reset")}</UiButton>
          <UiButton size="small" type="primary" loading={saving.value} disabled={saving.value || deleting.value || taskBusy.value || conflict.value || !user.isLogin || (!creating && !dirty.value)}
            onClick={() => void onSave()}>{creating ? t("media.create") : t("global.save")}</UiButton>
        </div>
      </section>
    }
    return () => (
      <div class="ol-manage-page ol-library-workbench">
        {rootLibrary.value && <LibraryRootDraftDialog key={rootLibrary.value.id} id={rootLibrary.value.id} name={rootLibrary.value.name} onClose={closeRoots}/>}
        {seriesLibrary.value && <SeriesFolderDialog key={seriesLibrary.value.id} id={seriesLibrary.value.id} root={seriesLibrary.value.path}
          name={seriesLibrary.value.name} onChanged={load} onClose={closeSeries}/>}
        <header class="ol-library-toolbar">
          <div><h2 class="ol-manage-h2">{t("media.manage.title")}</h2><p class="ol-field-help">{ui("subtitle")}</p></div>
          <div class="ol-library-actions ol-library-toolbar-actions">
            <div class="ol-library-search"><UiIcon><Search /></UiIcon><UiInput modelValue={search.value} aria-label={ui("search")}
              placeholder={ui("search")} onUpdate:modelValue={(v: string) => search.value = v}/></div>
            <UiButton size="small" {...{ title: t("media.workbench.title") }} aria-label={t("media.workbench.title")}
              onClick={() => void navigate({ name: "manage-media-import" })}>{ui("import")}</UiButton>
            <UiButton size="small" {...{ title: t("media.items.title") }} aria-label={t("media.items.title")}
              onClick={() => void navigate("/@manage/media-items")}><UiIcon><Film /></UiIcon></UiButton>
            <UiButton size="small" {...{ title: t("media.review.title") }} aria-label={t("media.review.title")}
              onClick={() => void navigate("/@manage/media-review")}><UiIcon><Edit /></UiIcon></UiButton>
            <UiButton size="small" {...{ title: t("media.cleanup.title") }} aria-label={t("media.cleanup.title")}
              onClick={() => void navigate("/@manage/media-cleanup")}><UiIcon><Delete /></UiIcon></UiButton>
            <UiButton size="small" {...{ title: t("global.refresh") }} aria-label={t("global.refresh")} loading={loading.value}
              onClick={() => void Promise.all([load(),loadTasks()])}><UiIcon><Refresh /></UiIcon></UiButton>
            {user.isLogin && <UiButton size="small" type="primary" disabled={saving.value || choosing.value || deleting.value || taskBusy.value} onClick={() => void openCreate()}>
              <UiIcon><Plus /></UiIcon>{t("media.new_library")}</UiButton>}
          </div>
        </header>
        <div class="ol-library-master-detail">
          <UiCard shadow="never" class="ol-library-list">
            <div class="ol-library-list-heading"><h3>{ui("list")}</h3>
              <span class="ol-field-help" role="status">{filtered.value.length} / {rows.value.length}</span></div>
            {error.value && <UiAlert type="error" title={error.value || ui("load_failed")} closable={false}/>}
            {loading.value && <p class="ol-field-help" role="status">{ui("loading")}</p>}
            {!error.value && !loading.value && !rows.value.length && <UiAlert type="info" title={t("media.no_libraries")} closable={false}/>}
            {!error.value && !loading.value && rows.value.length > 0 && !filtered.value.length &&
              <div class="ol-library-empty"><span>{ui("no_matches")}</span><UiButton size="small" onClick={() => search.value = ""}>{ui("clear_search")}</UiButton></div>}
            {filtered.value.length > 0 && <VexTable data={filtered.value} rowKey="id" size="small" style={{width:"100%"}} loading={loading.value}>
              <VexColumn label={t("media.field_name")} minWidth={130}>
                {{default: ({row}) => { const r=row as MediaLibrary
                  return <button type="button" class={["ol-library-select", editing.value?.id === r.id && detailActive.value ? "is-selected" : ""]}
                    aria-pressed={editing.value?.id === r.id && detailActive.value} title={r.path}
                    disabled={saving.value || choosing.value || deleting.value || taskBusy.value} onClick={() => void openEdit(r)}>{r.name}</button> }}}
              </VexColumn>
              {!isPhone.value && <VexColumn label={t("media.field_type")} width={84}>
                {{default: ({row}) => <UiTag size="small">{t("media.type_" + libraryTypeKey((row as MediaLibrary).type))}</UiTag>}}
              </VexColumn>}
              {!isPhone.value && <VexColumn label={t("media.manage.col_visibility")} width={86}>
                {{default: ({row}) => <UiTag size="small" type={(row as MediaLibrary).private ? "info" : "success"}>{
                  t((row as MediaLibrary).private ? "media.manage.visibility_private" : "media.manage.visibility_public")}</UiTag>}}
              </VexColumn>}
              <VexColumn label={t("media.manage.col_state")} minWidth={88}>
                {{default: ({row}) => compactStatus(row as MediaLibrary)}}
              </VexColumn>
            </VexTable>}
          </UiCard>
          {!isPhone.value && <UiCard shadow="never" class="ol-library-inspector">
            {detailActive.value ? detail() : <div class="ol-library-empty"><span>{ui("choose")}</span></div>}
          </UiCard>}
        </div>
        {isPhone.value && <UiDialog open={dialogVisible.value} onOpenChange={open => { if (!open) void closeMobile() }}>
          <UiDialogPortal><UiDialogBackdrop/><UiDialogPopup class="ol-library-mobile-popup" style={{"--ui-dialog-width":"420px"}}>
            <UiDialogHeader><UiDialogTitle>{editing.value ? ui("configuration") : t("media.manage.create_title")}</UiDialogTitle></UiDialogHeader>
            <UiDialogBody>{detailActive.value && detail()}</UiDialogBody>
          </UiDialogPopup></UiDialogPortal>
        </UiDialog>}


        {/* 扫描历史 */}
        <UiDialog
          open={logsVisible.value}
          onOpenChange={(open: boolean) => (logsVisible.value = open)}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "720px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {t("media.manage.logs_title", { name: logsFor.value?.name ?? "" })}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div>
                  {logs.value.length === 0 && !logsLoading.value && (
                    <UiAlert type="info" showIcon={true} closable={false} title={t("media.manage.no_logs")} />
                  )}
                  <VexTable data={logs.value} size="small" style={{ width: "100%" }} loading={logsLoading.value}>
                    <VexColumn label={t("media.manage.col_started")} width={150}>
                      {{
                        default: ({ row }) => {
                          const r = row as MediaScanLog
                          return <span class="ol-field-help">{formatTime(r.started_at)}</span>
                        },
                      }}
                    </VexColumn>
                    <VexColumn label={t("media.manage.col_finished")} width={150}>
                      {{
                        default: ({ row }) => {
                          const r = row as MediaScanLog
                          return r.finished_at ? (
                            <span class="ol-field-help">{formatTime(r.finished_at)}</span>
                          ) : (
                            <span class="ol-muted">…</span>
                          )
                        },
                      }}
                    </VexColumn>
                    <VexColumn label={t("media.manage.col_result")} width={120}>
                      {{
                        default: ({ row }) => {
                          const r = row as MediaScanLog
                          return <span class="ol-mono">{r.coverage === "candidate_only" && !r.error ? t("media.candidate_scan_summary", {review:r.reviewCount ?? 0}) : scanLogSummary(r)}
                            {!!r.missingCount && <div>{t("media.missing_summary", {
                              missing: r.missingCount, protected: r.protectedCount, review: r.reviewCount,
                            })}</div>}
                          </span>
                        },
                      }}
                    </VexColumn>
                    <VexColumn label={t("media.manage.col_error")} minWidth={180} showOverflowTooltip={true}>
                      {{
                        default: ({ row }) => {
                          const r = row as MediaScanLog
                          return r.error ? (
                            <span style={{ color: "var(--ol-danger)" }}>{r.error}</span>
                          ) : (
                            <span class="ol-muted">-</span>
                          )
                        },
                      }}
                    </VexColumn>
                  </VexTable>
                </div>
              </UiDialogBody>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      </div>
    )
  },
})
