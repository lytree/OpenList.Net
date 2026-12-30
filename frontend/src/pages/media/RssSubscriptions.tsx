import { computed, defineComponent, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import {
  UiButton,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiEmpty,
  UiInput,
  UiInputNumber,
  UiSelect,
  UiSelectOption,
  UiSwitch,
  UiTag,
  confirm,
  toast,
} from "~/ui"
import {
  mediaCheckRssSubscription,
  mediaConfirmRssCandidate,
  mediaCreateRssSubscription,
  mediaDeleteRssSubscription,
  mediaDownloadRssCandidate,
  mediaListLibraries,
  mediaListRssCandidates,
  mediaListRssSubscriptions,
  mediaRetryRssCandidate,
  mediaRssPreview,
  mediaUpdateRssSubscription,
  type MediaLibrary,
  type RssCandidateView,
  type RssCheckResult,
  type RssPreviewEntry,
  type RssPreviewResult,
  type RssSubscriptionRequest,
  type RssSubscriptionView,
} from "~/api/media"
import { fetchOfflineDownloadTools } from "~/api/fs"
import FilePager from "~/pages/home/Pager"
import { formatTime, humanSize } from "~/utils/format"
import { t } from "~/i18n"

/**
 * RSS 订阅入库 —— 管理台 `/@manage/media-rss`，媒体关注页只保留跳转入口。
 *
 * 流程：订阅配置（地址 / 关键词 / 下载与整理开关）→ 试读（只读）或检查并应用
 * （落候选、按需自动提交下载）→ 候选按状态推进（下载 → 文件稳定 → 自动整理 →
 * 扫描核对入库）；冲突、扫描失败或提交不明时在这里手动确认 / 重试。
 *
 * 默认模式只记录候选并在页面提示，不创建下载、不移动文件 —— 自动下载与自动整理
 * 都需要显式开启且配置完整。
 */

const PAGE_SIZE = 20

const TOOLS = [
  { value: "aria2", label: "aria2" },
  { value: "qbit", label: "qBittorrent" },
  { value: "transmission", label: "Transmission" },
  { value: "thunder", label: "迅雷云离线 (Thunder)" },
  { value: "simple_http", label: "SimpleHttp（内置）" },
]

const STATE_LABEL: Record<string, string> = {
  pending: "media.rss_state_pending",
  excluded: "media.rss_state_excluded",
  ingested: "media.rss_state_ingested",
  awaiting_confirmation: "media.rss_state_awaiting_confirmation",
  submitting: "media.rss_state_submitting",
  downloading: "media.rss_state_downloading",
  downloaded: "media.rss_state_downloaded",
  stored: "media.rss_state_stored",
  indexing: "media.rss_state_indexing",
  organizing: "media.rss_state_organizing",
  organized: "media.rss_state_organized",
  scanning: "media.rss_state_scanning",
  scan_failed: "media.rss_state_scan_failed",
  conflict: "media.rss_state_conflict",
  failed: "media.rss_state_failed",
  duplicate: "media.rss_state_duplicate",
}

const STATE_TYPE: Record<string, "info" | "primary" | "success" | "warning" | "danger"> = {
  pending: "info",
  excluded: "info",
  ingested: "success",
  awaiting_confirmation: "warning",
  submitting: "primary",
  downloading: "primary",
  downloaded: "primary",
  stored: "info",
  indexing: "primary",
  organizing: "primary",
  organized: "success",
  scanning: "primary",
  scan_failed: "danger",
  conflict: "warning",
  failed: "danger",
  duplicate: "info",
}

const ENTRY_LABEL: Record<string, string> = {
  hit: "media.rss_entry_hit",
  duplicate: "media.rss_entry_duplicate",
  ingested: "media.rss_entry_ingested",
  excluded: "media.rss_entry_excluded",
  awaiting_confirmation: "media.rss_entry_awaiting_confirmation",
}

const ENTRY_TYPE: Record<string, "info" | "primary" | "success" | "warning" | "danger"> = {
  hit: "success",
  duplicate: "info",
  ingested: "success",
  excluded: "info",
  awaiting_confirmation: "warning",
}

const REASON_KEY: Record<string, string> = {
  filtered_out: "media.rss_reason_filtered_out",
  no_link: "media.rss_reason_no_link",
  missing_identity: "media.rss_reason_missing_identity",
  unsupported_url: "media.rss_reason_unsupported_url",
  duplicate_entry: "media.rss_reason_duplicate_entry",
  in_flight_duplicate: "media.rss_reason_in_flight_duplicate",
  library_duplicate: "media.rss_reason_library_duplicate",
  ambiguous_match: "media.rss_reason_ambiguous_match",
  ambiguous_in_flight: "media.rss_reason_ambiguous_in_flight",
  download_not_configured: "media.rss_reason_download_not_configured",
  staging_unavailable: "media.rss_reason_staging_unavailable",
  root_conflict: "media.rss_reason_root_conflict",
  transfer_evidence_missing: "media.rss_reason_transfer_evidence_missing",
  submit_unknown: "media.rss_reason_submit_unknown",
  submit_failed: "media.rss_reason_submit_failed",
  download_failed: "media.rss_reason_download_failed",
  download_cancelled: "media.rss_reason_download_cancelled",
  task_missing: "media.rss_reason_task_missing",
  download_empty: "media.rss_reason_download_empty",
  not_indexed: "media.rss_reason_not_indexed",
  organize_plan_failed: "media.rss_reason_organize_plan_failed",
  organize_conflict: "media.rss_reason_organize_conflict",
  organize_confirm_failed: "media.rss_reason_organize_confirm_failed",
  organize_partial: "media.rss_reason_organize_partial",
  ingest_failed: "media.rss_reason_ingest_failed",
  no_library: "media.rss_reason_no_library",
  scan_failed: "media.rss_reason_scan_failed",
  ingest_verify_failed: "media.rss_reason_ingest_verify_failed",
}

const FILTERS = [
  { key: "all", label: "media.rss_filter_all", state: "" },
  { key: "awaiting", label: "media.rss_filter_awaiting", state: "awaiting_confirmation" },
  {
    key: "active",
    label: "media.rss_filter_active",
    state:
      "submitting,downloading,downloaded,indexing,organizing,organized,scanning,scan_failed,conflict",
  },
  { key: "failed", label: "media.rss_filter_failed", state: "failed" },
]

const reasonLabel = (reason?: string | null): string => {
  if (!reason) return ""
  const key = REASON_KEY[reason]
  return key ? t(key) : reason
}

const stateLabel = (state?: string | null): string => {
  if (!state) return ""
  const key = STATE_LABEL[state]
  return key ? t(key) : state
}

const stateType = (state?: string | null) =>
  (state && STATE_TYPE[state]) || ("info" as const)

const entryLabel = (status: string): string => {
  const key = ENTRY_LABEL[status]
  return key ? t(key) : status
}

const entryType = (status: string): "info" | "primary" | "success" | "warning" | "danger" =>
  ENTRY_TYPE[status] ?? "info"

const toolLabel = (value?: string | null): string => {
  if (!value) return ""
  return TOOLS.find((x) => x.value === value.toLowerCase())?.label ?? value
}

interface SubForm {
  name: string
  url: string
  enabled: boolean
  interval: number
  include: string
  exclude: string
  autoDownload: boolean
  tool: string
  staging: string
  autoOrganize: boolean
  libraryId: number
  preset: string
  pattern: string
}

const emptyForm = (): SubForm => ({
  name: "",
  url: "",
  enabled: true,
  interval: 60,
  include: "",
  exclude: "",
  autoDownload: false,
  tool: "",
  staging: "",
  autoOrganize: false,
  libraryId: 0,
  preset: "movie",
  pattern: "",
})

interface CheckPanel {
  subscriptionId: number
  name: string
  entries: RssPreviewEntry[]
  total: number
  hits: number
  duplicates: number
  ingested: number
  excluded: number
  awaiting: number
  submitted?: number
  applied: boolean
}

export default defineComponent({
  name: "MediaRssSubscriptions",
  setup() {
    const router = useRouter()

    const subs = ref<RssSubscriptionView[]>([])
    const libraries = ref<MediaLibrary[]>([])
    const tools = ref<string[]>([])
    const loading = ref(false)
    const busyId = ref<number | null>(null)

    /** 最近一次试读 / 检查结果（显示在订阅列表下方）。 */
    const panel = ref<CheckPanel | null>(null)

    /** 当前查看候选的订阅 id。 */
    const selectedId = ref<number | null>(null)
    const candidates = ref<RssCandidateView[]>([])
    const candidateTotal = ref(0)
    const candidatePage = ref(1)
    const candidateFilter = ref("all")
    const candidateLoading = ref(false)

    /** 编辑弹层。 */
    const dialogVisible = ref(false)
    const editingId = ref<number | null>(null)
    const saving = ref(false)
    const previewing = ref(false)
    const form = ref<SubForm>(emptyForm())
    const formPreview = ref<RssPreviewResult | null>(null)

    async function loadSubs() {
      loading.value = true
      try {
        const resp = await mediaListRssSubscriptions()
        if (resp.code !== 200) {
          toast.error(resp.message)
          subs.value = []
          return
        }
        subs.value = resp.data ?? []
        if (selectedId.value && !subs.value.some((s) => s.id === selectedId.value)) {
          selectedId.value = null
          candidates.value = []
          candidateTotal.value = 0
        }
      } finally {
        loading.value = false
      }
    }

    async function loadOptions() {
      const [libResp, toolResp] = await Promise.all([
        mediaListLibraries(),
        fetchOfflineDownloadTools(),
      ])
      libraries.value = libResp.code === 200 ? (libResp.data ?? []) : []
      tools.value = toolResp.code === 200 ? (toolResp.data ?? []) : []
    }

    onMounted(() => {
      void loadSubs()
      void loadOptions()
    })

    const selectedSub = computed(() => subs.value.find((s) => s.id === selectedId.value) ?? null)
    const candidatePages = computed(() => Math.max(1, Math.ceil(candidateTotal.value / PAGE_SIZE)))
    const activeFilterState = computed(
      () => FILTERS.find((f) => f.key === candidateFilter.value)?.state ?? "",
    )

    async function loadCandidates() {
      const id = selectedId.value
      if (!id) return
      candidateLoading.value = true
      try {
        const resp = await mediaListRssCandidates(
          id,
          candidatePage.value,
          PAGE_SIZE,
          activeFilterState.value || undefined,
        )
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        candidates.value = resp.data?.content ?? []
        candidateTotal.value = resp.data?.total ?? 0
      } finally {
        candidateLoading.value = false
      }
    }

    function openCandidates(sub: RssSubscriptionView) {
      selectedId.value = sub.id
      candidatePage.value = 1
      candidateFilter.value = "all"
      void loadCandidates()
    }

    function setFilter(key: string) {
      candidateFilter.value = key
      candidatePage.value = 1
      void loadCandidates()
    }

    /** 试读（apply=false）：只读，不写候选不下载。 */
    async function previewSub(sub: RssSubscriptionView) {
      busyId.value = sub.id
      try {
        const resp = await mediaRssPreview({
          url: sub.url,
          include_keywords: sub.include_keywords ?? undefined,
          exclude_keywords: sub.exclude_keywords ?? undefined,
          library_id: sub.library_id ?? undefined,
          subscription_id: sub.id,
        })
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        const data = resp.data!
        panel.value = {
          subscriptionId: sub.id,
          name: sub.name,
          entries: data.entries ?? [],
          total: data.total,
          hits: data.hits,
          duplicates: data.duplicates,
          ingested: data.ingested,
          excluded: data.excluded,
          awaiting: data.awaiting,
          applied: false,
        }
      } finally {
        busyId.value = null
      }
    }

    /** 应用检查：写候选、推进游标，开启自动下载时提交下载。 */
    async function checkSub(sub: RssSubscriptionView) {
      busyId.value = sub.id
      try {
        const resp = await mediaCheckRssSubscription(sub.id, true)
        if (resp.code !== 200) {
          toast.error(resp.message)
          await loadSubs()
          return
        }
        const data: RssCheckResult = resp.data!
        panel.value = {
          subscriptionId: sub.id,
          name: sub.name,
          entries: data.entries ?? [],
          total: data.total,
          hits: data.hits,
          duplicates: data.duplicates,
          ingested: data.ingested,
          excluded: data.excluded,
          awaiting: data.awaiting,
          submitted: data.downloads_submitted,
          applied: true,
        }
        toast.success(
          t("media.rss_check_done", { hits: data.hits, submitted: data.downloads_submitted }),
        )
        await loadSubs()
        if (selectedId.value === sub.id) await loadCandidates()
      } finally {
        busyId.value = null
      }
    }

    function toRequest(sub: RssSubscriptionView, enabled: boolean): RssSubscriptionRequest {
      return {
        name: sub.name,
        url: sub.url,
        enabled,
        check_interval_minutes: sub.check_interval_minutes,
        include_keywords: sub.include_keywords ?? undefined,
        exclude_keywords: sub.exclude_keywords ?? undefined,
        auto_download: sub.auto_download,
        download_tool: sub.download_tool ?? undefined,
        staging_directory: sub.staging_directory ?? undefined,
        auto_organize: sub.auto_organize,
        library_id: sub.library_id ?? undefined,
        preset: sub.preset,
        pattern: sub.pattern ?? undefined,
      }
    }

    async function toggleEnabled(sub: RssSubscriptionView) {
      busyId.value = sub.id
      try {
        const resp = await mediaUpdateRssSubscription(sub.id, toRequest(sub, !sub.enabled))
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        await loadSubs()
      } finally {
        busyId.value = null
      }
    }

    async function removeSub(sub: RssSubscriptionView) {
      const ok = await confirm({
        title: t("media.rss_delete"),
        description: t("media.rss_delete_confirm", { name: sub.name }),
        danger: true,
      })
      if (!ok) return
      const resp = await mediaDeleteRssSubscription(sub.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      if (panel.value?.subscriptionId === sub.id) panel.value = null
      await loadSubs()
    }

    async function candidateAction(kind: "confirm" | "download" | "retry", row: RssCandidateView) {
      busyId.value = row.id
      try {
        const resp =
          kind === "confirm"
            ? await mediaConfirmRssCandidate(row.id)
            : kind === "download"
              ? await mediaDownloadRssCandidate(row.id)
              : await mediaRetryRssCandidate(row.id)
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        toast.success(t("media.rss_action_done"))
        await loadSubs()
        await loadCandidates()
      } finally {
        busyId.value = null
      }
    }

    function openCreate() {
      editingId.value = null
      form.value = emptyForm()
      formPreview.value = null
      dialogVisible.value = true
    }

    function openEdit(sub: RssSubscriptionView) {
      editingId.value = sub.id
      form.value = {
        name: sub.name,
        url: sub.url,
        enabled: sub.enabled,
        interval: sub.check_interval_minutes,
        include: sub.include_keywords ?? "",
        exclude: sub.exclude_keywords ?? "",
        autoDownload: sub.auto_download,
        tool: sub.download_tool ?? "",
        staging: sub.staging_directory ?? "",
        autoOrganize: sub.auto_organize,
        libraryId: sub.library_id ?? 0,
        preset: sub.preset === "series" ? "series" : "movie",
        pattern: sub.pattern ?? "",
      }
      formPreview.value = null
      dialogVisible.value = true
    }

    function buildRequest(): RssSubscriptionRequest {
      const f = form.value
      return {
        name: f.name.trim() || undefined,
        url: f.url.trim(),
        enabled: f.enabled,
        check_interval_minutes: Number(f.interval) || 60,
        include_keywords: f.include.trim() || undefined,
        exclude_keywords: f.exclude.trim() || undefined,
        auto_download: f.autoDownload,
        download_tool: f.tool || undefined,
        staging_directory: f.staging.trim() || undefined,
        auto_organize: f.autoOrganize,
        library_id: f.libraryId || undefined,
        preset: f.preset,
        pattern: f.pattern.trim() || undefined,
      }
    }

    async function previewForm() {
      if (!form.value.url.trim()) {
        toast.warning(t("media.rss_url_required"))
        return
      }
      previewing.value = true
      try {
        const resp = await mediaRssPreview({
          url: form.value.url.trim(),
          include_keywords: form.value.include.trim() || undefined,
          exclude_keywords: form.value.exclude.trim() || undefined,
          library_id: form.value.libraryId || undefined,
          subscription_id: editingId.value ?? undefined,
        })
        if (resp.code !== 200) {
          formPreview.value = null
          toast.error(resp.message)
          return
        }
        formPreview.value = resp.data ?? null
      } finally {
        previewing.value = false
      }
    }

    async function save() {
      if (!form.value.url.trim()) {
        toast.warning(t("media.rss_url_required"))
        return
      }
      saving.value = true
      try {
        const req = buildRequest()
        const resp =
          editingId.value != null
            ? await mediaUpdateRssSubscription(editingId.value, req)
            : await mediaCreateRssSubscription(req)
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        dialogVisible.value = false
        toast.success(t("media.rss_saved"))
        await loadSubs()
        if (selectedId.value && selectedId.value === editingId.value) await loadCandidates()
      } finally {
        saving.value = false
      }
    }

    const canDownload = (sub: RssSubscriptionView | null) =>
      Boolean(sub?.download_tool && sub?.staging_directory)

    const canAct = (kind: "confirm" | "download" | "retry", row: RssCandidateView, sub: RssSubscriptionView | null) => {
      if (row.reason === "root_conflict" || row.reason === "transfer_evidence_missing" || row.reason === "submit_unknown") return kind === "retry"
      const state = row.state ?? ""
      if (kind === "confirm") return state === "awaiting_confirmation"
      if (kind === "download") {
        if (!canDownload(sub) || row.download_task_id) return false
        return state === "pending" || state === "failed" || state === "awaiting_confirmation"
      }
      return (
        state === "failed" ||
        state === "conflict" ||
        state === "scan_failed" ||
        state === "submitting"
      )
    }

    const toolOptions = computed(() => {
      const names = tools.value.length > 0 ? [...tools.value] : TOOLS.map((x) => x.value)
      const qbit = names.findIndex(name => /^(qbit|qbittorrent)$/i.test(name))
      if (qbit > 0) names.unshift(...names.splice(qbit, 1))
      return names.map((name) => ({
        value: name,
        label: TOOLS.find((x) => x.value === name.toLowerCase())?.label ?? name,
      }))
    })

    const renderEntry = (entry: RssPreviewEntry, index: number) => (
      <div class="ol-rss-entry" key={`${entry.guid ?? entry.link ?? entry.title}-${index}`}>
        <UiTag size="small" type={entryType(entry.status)}>
          {entryLabel(entry.status)}
        </UiTag>
        <div class="ol-rss-entry-main">
          <div class="ol-rss-entry-title" title={entry.title}>
            {entry.title}
          </div>
          <div class="ol-rss-entry-meta">
            {entry.media_title ? <span>{entry.media_title}</span> : null}
            {entry.season != null && entry.episode != null ? (
              <span>
                S{String(entry.season).padStart(2, "0")}E{String(entry.episode).padStart(2, "0")}
              </span>
            ) : null}
            {entry.version ? <span>{entry.version}</span> : null}
            {entry.reason ? <span class="ol-rss-reason">{reasonLabel(entry.reason)}</span> : null}
          </div>
        </div>
      </div>
    )

    return () => (
      <div class="ol-rss">
        <div class="ol-rss-toolbar">
          <div class="ol-media-title-row">
            <span class="ol-rss-heading">{t("media.rss_title")}</span>
            <span class="ol-media-page-sub">{t("media.item_count", { count: subs.value.length })}</span>
          </div>
          <div class="ol-rss-toolbar-actions">
            <UiButton size="small" loading={loading.value} onClick={() => void loadSubs()}>
              {t("media.rss_refresh")}
            </UiButton>
            <UiButton size="small" type="primary" onClick={openCreate}>
              {t("media.rss_add")}
            </UiButton>
          </div>
        </div>

        {subs.value.length === 0 && !loading.value ? (
          <UiEmpty description={t("media.rss_empty")} />
        ) : (
          <div class="ol-rss-list">
            {subs.value.map((sub) => (
              <div
                class={["ol-rss-sub", selectedId.value === sub.id && "is-selected"]}
                key={sub.id}
              >
                <div class="ol-rss-sub-head">
                  <div class="ol-rss-sub-title">
                    <span class="ol-rss-sub-name">{sub.name}</span>
                    <UiTag size="small" type={sub.enabled ? "success" : "info"}>
                      {sub.enabled ? t("media.rss_enabled") : t("media.rss_paused")}
                    </UiTag>
                    <UiTag size="small" type="info">
                      {t("media.rss_interval", { count: sub.check_interval_minutes })}
                    </UiTag>
                    {sub.auto_download ? (
                      <UiTag size="small" type="primary">
                        {t("media.rss_auto_download")}
                        {sub.download_tool ? ` · ${toolLabel(sub.download_tool)}` : ""}
                      </UiTag>
                    ) : null}
                    {sub.auto_organize ? (
                      <UiTag size="small" type="warning">
                        {t("media.rss_auto_organize")}
                        {sub.library_name ? ` · ${sub.library_name}` : ""}
                      </UiTag>
                    ) : null}
                  </div>
                  <div class="ol-rss-sub-actions">
                    <UiButton
                      size="small"
                      loading={busyId.value === sub.id}
                      onClick={() => void previewSub(sub)}
                    >
                      {t("media.rss_preview")}
                    </UiButton>
                    <UiButton
                      size="small"
                      type="primary"
                      loading={busyId.value === sub.id}
                      onClick={() => void checkSub(sub)}
                    >
                      {t("media.rss_check")}
                    </UiButton>
                    <UiButton size="small" onClick={() => openCandidates(sub)}>
                      {t("media.rss_candidates")} ({sub.candidate_count})
                    </UiButton>
                    <UiButton size="small" onClick={() => openEdit(sub)}>
                      {t("media.rss_edit")}
                    </UiButton>
                    <UiButton size="small" onClick={() => void toggleEnabled(sub)}>
                      {sub.enabled ? t("media.rss_toggle_pause") : t("media.rss_toggle_resume")}
                    </UiButton>
                    <UiButton size="small" text={true} onClick={() => void removeSub(sub)}>
                      {t("media.rss_delete")}
                    </UiButton>
                  </div>
                </div>

                <div class="ol-rss-sub-url" title={sub.masked_url}>
                  {sub.masked_url}
                </div>

                <div class="ol-rss-sub-meta">
                  <span>
                    {sub.last_checked_at
                      ? t("media.rss_last_checked", { time: formatTime(sub.last_checked_at) })
                      : t("media.rss_never_checked")}
                  </span>
                  {sub.next_check_at ? (
                    <span>{t("media.rss_next_check", { time: formatTime(sub.next_check_at) })}</span>
                  ) : null}
                  {sub.staging_directory ? (
                    <span>
                      {t("media.rss_field_staging")}: {sub.staging_directory}
                    </span>
                  ) : null}
                  {sub.last_error ? (
                    <span class="ol-rss-error">
                      {t("media.rss_check_failed", { error: sub.last_error })}
                    </span>
                  ) : null}
                </div>

                {sub.candidate_count > 0 ? (
                  <div class="ol-rss-sub-counts">
                    {sub.pending_count > 0 ? (
                      <UiTag size="small" type="info">
                        {stateLabel("pending")} {sub.pending_count}
                      </UiTag>
                    ) : null}
                    {sub.awaiting_count > 0 ? (
                      <UiTag size="small" type="warning">
                        {stateLabel("awaiting_confirmation")} {sub.awaiting_count}
                      </UiTag>
                    ) : null}
                    {sub.in_progress_count > 0 ? (
                      <UiTag size="small" type="primary">
                        {stateLabel("downloading")} {sub.in_progress_count}
                      </UiTag>
                    ) : null}
                    {sub.failed_count > 0 ? (
                      <UiTag size="small" type="danger">
                        {stateLabel("failed")} {sub.failed_count}
                      </UiTag>
                    ) : null}
                    {sub.ingested_count > 0 ? (
                      <UiTag size="small" type="success">
                        {stateLabel("ingested")} {sub.ingested_count}
                      </UiTag>
                    ) : null}
                    {sub.duplicate_count > 0 ? (
                      <UiTag size="small" type="info">
                        {stateLabel("duplicate")} {sub.duplicate_count}
                      </UiTag>
                    ) : null}
                    {sub.excluded_count > 0 ? (
                      <UiTag size="small" type="info">
                        {stateLabel("excluded")} {sub.excluded_count}
                      </UiTag>
                    ) : null}
                  </div>
                ) : null}
              </div>
            ))}
          </div>
        )}

        {panel.value ? (
          <div class="ol-rss-panel">
            <div class="ol-rss-panel-head">
              <span class="ol-rss-panel-title">
                {panel.value.applied
                  ? t("media.rss_check_title", {
                      total: panel.value.total,
                      submitted: panel.value.submitted ?? 0,
                    })
                  : t("media.rss_preview_title", { total: panel.value.total })}
                {" · "}
                {panel.value.name}
              </span>
              <div class="ol-rss-panel-tags">
                <UiTag size="small" type="success">
                  {entryLabel("hit")} {panel.value.hits}
                </UiTag>
                <UiTag size="small" type="info">
                  {entryLabel("duplicate")} {panel.value.duplicates}
                </UiTag>
                <UiTag size="small" type="success">
                  {entryLabel("ingested")} {panel.value.ingested}
                </UiTag>
                <UiTag size="small" type="info">
                  {entryLabel("excluded")} {panel.value.excluded}
                </UiTag>
                <UiTag size="small" type="warning">
                  {entryLabel("awaiting_confirmation")} {panel.value.awaiting}
                </UiTag>
                <UiButton size="small" text={true} onClick={() => (panel.value = null)}>
                  {t("media.rss_cancel")}
                </UiButton>
              </div>
            </div>
            {panel.value.applied ? null : (
              <div class="ol-rss-panel-hint">{t("media.rss_preview_hint")}</div>
            )}
            {panel.value.entries.length === 0 ? (
              <div class="ol-rss-panel-hint">{t("media.rss_preview_empty")}</div>
            ) : (
              <div class="ol-rss-entries">
                {panel.value.entries.map((entry, index) => renderEntry(entry, index))}
              </div>
            )}
          </div>
        ) : null}

        {selectedId.value != null ? (
          <div class="ol-rss-candidates">
            <div class="ol-rss-candidates-head">
              <span class="ol-rss-panel-title">
                {t("media.rss_candidates_title")}
                {selectedSub.value ? ` · ${selectedSub.value.name}` : ""}
              </span>
              <div class="ol-rss-candidate-filters">
                {FILTERS.map((filter) => (
                  <button
                    key={filter.key}
                    type="button"
                    class={[
                      "ol-media-chip-tag",
                      candidateFilter.value === filter.key && "is-on",
                    ]}
                    onClick={() => setFilter(filter.key)}
                  >
                    {t(filter.label)}
                  </button>
                ))}
              </div>
            </div>

            {candidates.value.length === 0 && !candidateLoading.value ? (
              <UiEmpty description={t("media.rss_candidates_empty")} />
            ) : (
              <div class="ol-rss-candidate-list">
                {candidates.value.map((row) => (
                  <div class="ol-rss-candidate" key={row.id}>
                    <div class="ol-rss-candidate-main">
                      <div class="ol-rss-candidate-title" title={row.title}>
                        {row.title}
                      </div>
                      <div class="ol-rss-candidate-meta">
                        <UiTag size="small" type={stateType(row.state)}>
                          {stateLabel(row.state)}
                        </UiTag>
                        {row.reason ? (
                          <span class="ol-rss-reason">{reasonLabel(row.reason)}</span>
                        ) : null}
                        {row.media_title ? <span>{row.media_title}</span> : null}
                        {row.season != null && row.episode != null ? (
                          <span>
                            S{String(row.season).padStart(2, "0")}E
                            {String(row.episode).padStart(2, "0")}
                          </span>
                        ) : null}
                        {row.version ? <span>{row.version}</span> : null}
                        {row.size ? <span>{humanSize(row.size)}</span> : null}
                        {row.download_task_id ? (
                          <span>
                            {t("media.rss_task")}: {row.download_task_id}
                          </span>
                        ) : null}
                        {row.organize_batch_id != null ? (
                          <span>
                            {t("media.rss_batch")}: #{row.organize_batch_id}
                          </span>
                        ) : null}
                      </div>
                      {row.error ? (
                        <div class="ol-rss-error" title={row.error}>
                          {row.error}
                        </div>
                      ) : null}
                    </div>
                    <div class="ol-rss-candidate-actions">
                      {canAct("confirm", row, selectedSub.value) ? (
                        <UiButton
                          size="small"
                          type="primary"
                          loading={busyId.value === row.id}
                          onClick={() => void candidateAction("confirm", row)}
                        >
                          {t("media.rss_confirm")}
                        </UiButton>
                      ) : null}
                      {canAct("download", row, selectedSub.value) ? (
                        <UiButton
                          size="small"
                          loading={busyId.value === row.id}
                          onClick={() => void candidateAction("download", row)}
                        >
                          {t("media.rss_download")}
                        </UiButton>
                      ) : null}
                      {canAct("retry", row, selectedSub.value) ? (
                        <UiButton
                          size="small"
                          loading={busyId.value === row.id}
                          onClick={() => void candidateAction("retry", row)}
                        >
                          {t(row.reason === "root_conflict" || row.reason === "transfer_evidence_missing" ? "media.rss_recheck_original" : "media.rss_retry")}
                        </UiButton>
                      ) : null}
                      {row.item_id != null ? (
                        <UiButton
                          size="small"
                          onClick={() =>
                            void router.push({ name: "media-item", params: { id: row.item_id } })
                          }
                        >
                          {t("media.rss_open_item")}
                        </UiButton>
                      ) : null}
                    </div>
                  </div>
                ))}
              </div>
            )}

            <FilePager
              page={candidatePage.value}
              pageSize={PAGE_SIZE}
              total={candidateTotal.value}
              pages={candidatePages.value}
              onUpdate:page={(p: number) => {
                candidatePage.value = p
                void loadCandidates()
              }}
            />
          </div>
        ) : null}

        <UiDialog
          open={dialogVisible.value}
          onOpenChange={(open: boolean) => (dialogVisible.value = open)}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "640px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {editingId.value != null
                    ? t("media.rss_dialog_edit")
                    : t("media.rss_dialog_create")}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-body">
                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_url")}</span>
                    <div class="ol-rss-url-row">
                      <UiInput
                        modelValue={form.value.url}
                        size="small"
                        placeholder="https://example.org/feed.xml"
                        onUpdate:modelValue={(v: string) => (form.value.url = v)}
                      />
                      <UiButton
                        size="small"
                        loading={previewing.value}
                        onClick={() => void previewForm()}
                      >
                        {t("media.rss_preview")}
                      </UiButton>
                    </div>
                  </div>

                  {formPreview.value ? (
                    <div class="ol-rss-panel is-inline">
                      <div class="ol-rss-panel-head">
                        <span class="ol-rss-panel-title">
                          {t("media.rss_preview_title", { total: formPreview.value.total })}
                        </span>
                        <div class="ol-rss-panel-tags">
                          <UiTag size="small" type="success">
                            {entryLabel("hit")} {formPreview.value.hits}
                          </UiTag>
                          <UiTag size="small" type="info">
                            {entryLabel("duplicate")} {formPreview.value.duplicates}
                          </UiTag>
                          <UiTag size="small" type="success">
                            {entryLabel("ingested")} {formPreview.value.ingested}
                          </UiTag>
                          <UiTag size="small" type="info">
                            {entryLabel("excluded")} {formPreview.value.excluded}
                          </UiTag>
                          <UiTag size="small" type="warning">
                            {entryLabel("awaiting_confirmation")} {formPreview.value.awaiting}
                          </UiTag>
                        </div>
                      </div>
                      <div class="ol-rss-panel-hint">{t("media.rss_preview_hint")}</div>
                      {formPreview.value.entries.length === 0 ? (
                        <div class="ol-rss-panel-hint">{t("media.rss_preview_empty")}</div>
                      ) : (
                        <div class="ol-rss-entries">
                          {formPreview.value.entries.map((entry, index) =>
                            renderEntry(entry, index),
                          )}
                        </div>
                      )}
                    </div>
                  ) : null}

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_name")}</span>
                    <UiInput
                      modelValue={form.value.name}
                      size="small"
                      onUpdate:modelValue={(v: string) => (form.value.name = v)}
                    />
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_interval")}</span>
                    <UiInputNumber
                      modelValue={form.value.interval}
                      min={5}
                      max={10080}
                      step={5}
                      precision={0}
                      size="small"
                      onUpdate:modelValue={(v: number | null | undefined) =>
                        (form.value.interval = v ?? 60)
                      }
                    />
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_include")}</span>
                    <UiInput
                      modelValue={form.value.include}
                      size="small"
                      onUpdate:modelValue={(v: string) => (form.value.include = v)}
                    />
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_exclude")}</span>
                    <UiInput
                      modelValue={form.value.exclude}
                      size="small"
                      onUpdate:modelValue={(v: string) => (form.value.exclude = v)}
                    />
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_auto_download")}</span>
                    <UiSwitch
                      modelValue={form.value.autoDownload}
                      onUpdate:modelValue={(v: boolean) => (form.value.autoDownload = Boolean(v))}
                    />
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_tool")}</span>
                    <UiSelect
                      modelValue={form.value.tool}
                      size="small"
                      style={{ width: "260px" }}
                      onUpdate:modelValue={(v: string) => (form.value.tool = String(v ?? ""))}
                    >
                      <UiSelectOption label={t("media.rss_no_tool")} value="" />
                      {toolOptions.value.map((opt) => (
                        <UiSelectOption key={opt.value} label={opt.label} value={opt.value} />
                      ))}
                    </UiSelect>
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_staging")}</span>
                    <UiInput
                      modelValue={form.value.staging}
                      size="small"
                      placeholder="/media/movies/.staging"
                      onUpdate:modelValue={(v: string) => (form.value.staging = v)}
                    />
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_auto_organize")}</span>
                    <UiSwitch
                      modelValue={form.value.autoOrganize}
                      onUpdate:modelValue={(v: boolean) => (form.value.autoOrganize = Boolean(v))}
                    />
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_library")}</span>
                    <UiSelect
                      modelValue={form.value.libraryId}
                      size="small"
                      style={{ width: "260px" }}
                      onUpdate:modelValue={(v: number) => (form.value.libraryId = Number(v ?? 0))}
                    >
                      <UiSelectOption label={t("media.rss_no_library")} value={0} />
                      {libraries.value.map((lib) => (
                        <UiSelectOption
                          key={lib.id}
                          label={`${lib.name}（${lib.path}）`}
                          value={lib.id}
                        />
                      ))}
                    </UiSelect>
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_preset")}</span>
                    <UiSelect
                      modelValue={form.value.preset}
                      size="small"
                      style={{ width: "200px" }}
                      onUpdate:modelValue={(v: string) =>
                        (form.value.preset = v === "series" ? "series" : "movie")
                      }
                    >
                      <UiSelectOption label={t("media.rss_preset_movie")} value="movie" />
                      <UiSelectOption label={t("media.rss_preset_series")} value="series" />
                    </UiSelect>
                  </div>

                  <div class="ol-dialog-field">
                    <span class="ol-dialog-label">{t("media.rss_field_pattern")}</span>
                    <UiInput
                      modelValue={form.value.pattern}
                      size="small"
                      onUpdate:modelValue={(v: string) => (form.value.pattern = v)}
                    />
                  </div>

                  <span class="ol-dialog-hint">{t("media.rss_hint")}</span>
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <div class="ol-dialog-footer">
                  <UiDialogClose asChild>
                    <UiButton onClick={() => (dialogVisible.value = false)}>
                      {t("media.rss_cancel")}
                    </UiButton>
                  </UiDialogClose>
                  <UiButton type="primary" loading={saving.value} onClick={() => void save()}>
                    {t("media.rss_save")}
                  </UiButton>
                </div>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      </div>
    )
  },
})
