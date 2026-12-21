import { useRoute } from "vue-router"
import { defineComponent, ref, computed, onMounted, onUnmounted, watch } from "vue"
import {
  UiAlert,
  UiButton,
  UiCard,
  UiIcon,
  UiProgress,
  UiSelect,
  UiSelectOption,
  UiSwitch,
  UiTag,
  UiToggleGroup,
  UiToggleGroupItem,
  confirm,
  toast,
} from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { Delete, Refresh, RefreshRight, VideoPause } from "~/ui/icons"
import {
  TASK_TYPES,
  listTasks,
  taskAction,
  taskBulkAction,
  type TaskListState,
  type TaskTypeKey,
} from "~/api/tasks"
import {
  mediaCancelScrape,
  mediaListScanTasks,
  mediaListScrapeTasks,
  mediaScanLibrary,
  mediaScrapeLibrary,
  mediaStopScan,
  type MediaScanTask,
  type MediaScrapeStatus,
} from "~/api/media"
import type { TaskInfo } from "~/api/types"
import { formatTime, humanSize } from "~/utils/format"
import { t } from "~/i18n"

/**
 * 任务管理（M2）。
 *
 * 三个后端约定必须照顾到：
 * 1. `GET /task/{type}/{done}` 返回**裸数组**，不是 `{ content, total }`。
 * 2. `{type}` 只能是 snake_case 别名（`offline_download`），C# 枚举名会被拒。
 * 3. `state` 是数值枚举，文案在 `tasks.state.{n}`；2 成功、3 出错、5 取消，
 *    其余按「进行中」展示。
 *
 * 轮询只在「进行中」页签开启（1.5s），已完成页签不轮询，避免无意义请求。
 */
const POLL_MS = 1500

/** 成功 / 取消 / 失败 三类的具体 state 值（见 `TaskState` 枚举）。 */
const STATE_SUCCEEDED = 2
const STATE_CANCELED = 5
const STATE_ERROR = new Set([3])

function stateType(state: number): "success" | "info" | "warning" | "danger" {
  if (state === STATE_SUCCEEDED) return "success"
  if (state === STATE_CANCELED) return "info"
  if (STATE_ERROR.has(state)) return "danger"
  return "warning"
}

export default defineComponent({
  name: "TasksPage",
  setup() {
    const query = useRoute().query
    const type = ref<TaskTypeKey>(TASK_TYPES.find(k => k === query.type) ?? "offline_download")
    const listState = ref<TaskListState>(query.state === "3" || query.done === "1" ? "done" : "undone")
    const rows = ref<TaskInfo[]>([])
    const filter = ref(query.state === "3" || query.state === "1" ? Number(query.state) : null)
    const visibleRows = computed(() => filter.value === null
      ? rows.value : rows.value.filter(row => row.state === filter.value))
    const loading = ref(false)
    const error = ref("")
    const autoRefresh = ref(true)
    const busy = ref("")
    /** 媒体任务（扫描 / 刮削）：与 /api/task 的任务是两套后端，这里统一在任务页呈现。 */
    const mediaScans = ref<MediaScanTask[]>([])
    const mediaScrapes = ref<MediaScrapeStatus[]>([])
    const mediaLoading = ref(false)
    const mediaBusy = ref("")

    let timer: ReturnType<typeof setInterval> | null = null

    function stopPolling() {
      if (timer) clearInterval(timer)
      timer = null
    }

    async function load() {
      loading.value = true
      error.value = ""
      const resp = await listTasks(type.value, listState.value)
      loading.value = false
      if (resp.code !== 200) {
        error.value = resp.message
        stopPolling()
        return
      }
      rows.value = resp.data ?? []
      if (listState.value === "done" || !autoRefresh.value) stopPolling()
      else if (!timer) timer = setInterval(tick, POLL_MS)
    }

    /** 媒体扫描 / 刮削状态：跨库一次取回，与普通任务共用同一刷新节奏。 */
    async function loadMediaTasks() {
      mediaLoading.value = true
      const [scanResp, scrapeResp] = await Promise.all([
        mediaListScanTasks(),
        mediaListScrapeTasks(),
      ])
      mediaLoading.value = false
      if (scanResp.code === 200) mediaScans.value = scanResp.data ?? []
      if (scrapeResp.code === 200) mediaScrapes.value = scrapeResp.data ?? []
    }

    function tick() {
      void load()
      void loadMediaTasks()
    }

    function restartPolling() {
      stopPolling()
      if (listState.value === "undone" && autoRefresh.value) timer = setInterval(tick, POLL_MS)
    }

    watch([type, listState, autoRefresh], () => {
      void load()
      restartPolling()
    })

    onMounted(() => {
      void load()
      void loadMediaTasks()
    })
    onUnmounted(stopPolling)

    async function onSingle(row: TaskInfo, action: "cancel" | "delete" | "retry") {
      if (action === "delete") {
        if (
          !(await confirm({
            title: t("global.delete"),
            description: t("global.delete_confirm", { name: row.name }),
            danger: true,
          }))
        )
          return
      }
      busy.value = row.id
      const resp = await taskAction(type.value, action, row.id)
      busy.value = ""
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("indexes.action_success"))
      await load()
    }

    async function onBulk(action: "clear_succeeded" | "retry_failed") {
      if (action === "clear_succeeded") {
        if (
          !(await confirm({
            title: t("tasks.clear_succeeded"),
            description: t("tasks.clear_confirm"),
            danger: true,
          }))
        )
          return
      }
      busy.value = action
      const resp = await taskBulkAction(type.value, action)
      busy.value = ""
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("indexes.action_success"))
      await load()
    }

    /** 媒体任务行：把扫描与刮削两套状态合成一张表，操作列按类型路由到对应端点。 */
    type MediaTaskRow = {
      key: string
      kind: "scan" | "scrape"
      libraryId: number
      libraryName: string
      running: boolean
      stateText: string
      stateType: "warning" | "danger" | "success" | "info"
      detail: string
      percent: number
      started: string | null
      finished: string | null
      error?: string | null
      canRetry: boolean
    }

    const mediaRows = computed<MediaTaskRow[]>(() => {
      const scans: MediaTaskRow[] = mediaScans.value.map((scan) => ({
        key: `scan-${scan.library_id}`,
        kind: "scan",
        libraryId: scan.library_id,
        libraryName: scan.library_name,
        running: scan.is_running,
        stateText: scan.is_running
          ? t("media.tasks_running")
          : scan.error
            ? t("media.tasks_failed")
            : scan.state === "completed"
              ? t("media.tasks_completed")
              : scan.state || t("media.tasks_idle"),
        stateType: scan.is_running ? "warning" : scan.error ? "danger" : scan.state === "completed" ? "success" : "info",
        detail: scan.is_running
          ? scan.current_path || scan.path
          : t("media.tasks_stats", {
              found: scan.found,
              added: scan.added,
              updated: scan.updated,
              removed: scan.removed,
            }),
        percent: scan.found > 0 ? Math.min(100, Math.round((scan.added / scan.found) * 100)) : 0,
        started: scan.started_at ?? null,
        finished: scan.finished_at ?? null,
        error: scan.error,
        canRetry: true,
      }))

      const scrapes: MediaTaskRow[] = mediaScrapes.value.map((status) => ({
        key: `scrape-${status.library_id}`,
        kind: "scrape",
        libraryId: status.library_id,
        libraryName: status.library_name,
        running: status.running,
        stateText: status.running
          ? t("media.tasks_running")
          : status.error
            ? t("media.tasks_failed")
            : status.pending > 0
              ? t("media.tasks_idle")
              : t("media.tasks_completed"),
        stateType: status.running ? "warning" : status.error ? "danger" : status.pending > 0 ? "info" : "success",
        detail: t("media.tasks_scrape_stats", {
          pending: status.pending,
          matched: status.matched,
          unmatched: status.unmatched,
        }),
        percent:
          status.batch_size > 0
            ? Math.min(100, Math.round((status.batch_done / status.batch_size) * 100))
            : 0,
        started: null,
        finished: null,
        error: status.error,
        canRetry: status.pending > 0,
      }))

      return [...scans, ...scrapes]
    })

    async function onMediaAction(row: MediaTaskRow, action: "cancel" | "retry") {
      mediaBusy.value = row.key
      const resp =
        row.kind === "scan"
          ? action === "cancel"
            ? await mediaStopScan(row.libraryId)
            : await mediaScanLibrary(row.libraryId)
          : action === "cancel"
            ? await mediaCancelScrape(row.libraryId)
            : await mediaScrapeLibrary(row.libraryId)
      mediaBusy.value = ""
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("indexes.action_success"))
      await loadMediaTasks()
    }

    function percent(row: TaskInfo): number {
      if (!row.total_bytes) return row.state === STATE_SUCCEEDED ? 100 : 0
      return Math.min(100, Math.round((row.progress / row.total_bytes) * 100))
    }

    const typeLabel = (key: string) => {
      const mapped = t(`tasks.${key}`)
      return mapped === `tasks.${key}` ? key : mapped
    }

    const emptyText = computed(() =>
      listState.value === "done" ? t("tasks.empty_done") : t("tasks.empty_undone"),
    )

    return () => (
      <div class="ol-manage-page">
        {/* 媒体任务：扫描 / 刮削属于媒体域，状态来自 /api/media，操作入口统一收在这里。
            媒体门面的 `/media/tasks` 已改为重定向到本页，不再维护第二套界面。 */}
        <UiCard shadow="never" style={{ marginBottom: "var(--ol-space-4)" }}>
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("tasks.media_title")}</h2>
            <div class="ol-manage-actions">
              <span class="ol-field-help">{t("tasks.media_hint")}</span>
              <UiButton size="small" loading={mediaLoading.value} onClick={() => void loadMediaTasks()}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("global.refresh")}
              </UiButton>
            </div>
          </div>

          <VexTable
            data={mediaRows.value}
            size="small"
            style={{ width: "100%" }}
            emptyText={t("media.tasks_empty")}
          >
            <VexColumn label={t("tasks.media_library")} minWidth={160} showOverflowTooltip={true}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as MediaTaskRow
                  return <strong>{r.libraryName}</strong>
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.media_kind")} width={90}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as MediaTaskRow
                  return r.kind === "scan" ? t("media.tasks_scan") : t("media.tasks_scrape")
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.state")} width={130}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as MediaTaskRow
                  return (
                    <div class="ol-task-name">
                      <UiTag size="small" type={r.stateType}>
                        {r.stateText}
                      </UiTag>
                      {r.error ? (
                        <span class="ol-text-danger ol-field-help">{r.error}</span>
                      ) : null}
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.progress")} minWidth={220}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as MediaTaskRow
                  return (
                    <div class="ol-task-progress">
                      <UiProgress
                        percentage={r.percent}
                        strokeWidth={6}
                        status={r.stateType === "danger" ? "error" : undefined}
                        showText={false}
                      />
                      <span class="ol-field-help">{r.detail}</span>
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.time_elapsed")} width={170}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as MediaTaskRow
                  return (
                    <span class="ol-field-help">
                      {r.started ? `${formatTime(r.started)} → ${formatTime(r.finished)}` : "-"}
                    </span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.operation")} width={140} align="center">
              {{
                default: ({ row }) => {
                  const r = row as unknown as MediaTaskRow
                  return r.running ? (
                    <UiButton
                      size="small"
                      text={true}
                      loading={mediaBusy.value === r.key}
                      onClick={() => void onMediaAction(r, "cancel")}
                    >
                      <UiIcon>
                        <VideoPause />
                      </UiIcon>
                      {t("global.cancel")}
                    </UiButton>
                  ) : (
                    <UiButton
                      size="small"
                      text={true}
                      type="primary"
                      disabled={!r.canRetry}
                      loading={mediaBusy.value === r.key}
                      onClick={() => void onMediaAction(r, "retry")}
                    >
                      <UiIcon>
                        <RefreshRight />
                      </UiIcon>
                      {t("tasks.retry")}
                    </UiButton>
                  )
                },
              }}
            </VexColumn>
          </VexTable>
        </UiCard>

        <UiCard shadow="never">
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("manage.sidemenu.tasks")}</h2>
            <div class="ol-manage-actions">
              <UiSelect
                modelValue={type.value}
                size="xs"
                style={{ width: "220px" }}
                onUpdate:modelValue={(v: string | number | boolean) =>
                  { filter.value = null; type.value = String(v) as TaskTypeKey }
                }
              >
                {TASK_TYPES.map((key) => (
                  <UiSelectOption key={key} label={typeLabel(key)} value={key} />
                ))}
              </UiSelect>
              <UiToggleGroup
                size="sm"
                type="single"
                modelValue={listState.value}
                onUpdate:modelValue={(v: string | number | boolean | undefined) =>
                  { filter.value = null; listState.value = String(v) as TaskListState }
                }
              >
                <UiToggleGroupItem value="undone">{t("tasks.undone")}</UiToggleGroupItem>
                <UiToggleGroupItem value="done">{t("tasks.done")}</UiToggleGroupItem>
              </UiToggleGroup>
              <span class="ol-manage-inline">
                <UiSwitch
                  size="small"
                  modelValue={autoRefresh.value}
                  onUpdate:modelValue={(v: string | number | boolean) =>
                    (autoRefresh.value = Boolean(v))
                  }
                />
                <span class="ol-field-help">{t("tasks.auto_refresh")}</span>
              </span>
              <UiButton size="small" loading={loading.value} onClick={load}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("global.refresh")}
              </UiButton>
            </div>
          </div>

          {error.value && (
            <UiAlert type="error" showIcon={true} title={error.value} closable={false} />
          )}

          {filter.value !== null ? <UiButton onClick={() => filter.value = null}>{t("tasks.state." + filter.value)} ×</UiButton> : <div class="ol-manage-actions ol-manage-bulk">
            <UiButton
              size="small"
              loading={busy.value === "retry_failed"}
              onClick={() => onBulk("retry_failed")}
            >
              <UiIcon>
                <RefreshRight />
              </UiIcon>
              {t("tasks.retry_failed")}
            </UiButton>
            <UiButton
              size="small"
              type="danger"
              plain={true}
              loading={busy.value === "clear_succeeded"}
              onClick={() => onBulk("clear_succeeded")}
            >
              <UiIcon>
                <Delete />
              </UiIcon>
              {t("tasks.clear_succeeded")}
            </UiButton>
          </div>}

          <VexTable data={visibleRows.value} size="small" style={{ width: "100%" }} emptyText={emptyText.value}>
            <VexColumn label={t("tasks.attr.name")} minWidth={220} showOverflowTooltip={true}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as TaskInfo
                  return (
                    <div class="ol-task-name">
                      <span>{r.name}</span>
                      <span class="ol-mono ol-muted">{r.id}</span>
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.creator")} prop="creator" width={110} />
            <VexColumn label={t("tasks.attr.state")} width={120}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as TaskInfo
                  return (
                    <UiTag size="small" type={stateType(r.state)}>
                      {t(`tasks.state.${r.state}`)}
                    </UiTag>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.progress")} minWidth={200}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as TaskInfo
                  return (
                    <div class="ol-task-progress">
                      <UiProgress
                        percentage={percent(r)}
                        strokeWidth={6}
                        status={stateType(r.state) === "danger" ? "error" : undefined}
                        showText={false}
                      />
                      <span class="ol-mono ol-field-help">
                        {humanSize(r.progress)} / {humanSize(r.total_bytes)}
                      </span>
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.time_elapsed")} width={170}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as TaskInfo
                  return (
                    <span class="ol-field-help">
                      {formatTime(r.start_time)} → {formatTime(r.end_time)}
                    </span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.err")} minWidth={160} showOverflowTooltip={true}>
              {{
                default: ({ row }) => {
                  const r = row as unknown as TaskInfo
                  return r.error ? (
                    <span class="ol-text-danger">{r.error}</span>
                  ) : (
                    <span class="ol-muted">-</span>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("tasks.attr.operation")} width={200} align="center">
              {{
                default: ({ row }) => {
                  const r = row as unknown as TaskInfo
                  const done = listState.value === "done"
                  return (
                    <div class="ol-manage-row-ops">
                      {!done && (
                        <UiButton
                          size="small"
                          text={true}
                          loading={busy.value === r.id}
                          onClick={() => onSingle(r, "cancel")}
                        >
                          <UiIcon>
                            <VideoPause />
                          </UiIcon>
                          {t("global.cancel")}
                        </UiButton>
                      )}
                      {done && (
                        <UiButton
                          size="small"
                          text={true}
                          type="primary"
                          loading={busy.value === r.id}
                          onClick={() => onSingle(r, "retry")}
                        >
                          <UiIcon>
                            <RefreshRight />
                          </UiIcon>
                          {t("tasks.retry")}
                        </UiButton>
                      )}
                      <UiButton
                        size="small"
                        text={true}
                        type="danger"
                        onClick={() => onSingle(r, "delete")}
                      >
                        <UiIcon>
                          <Delete />
                        </UiIcon>
                        {t("global.delete")}
                      </UiButton>
                    </div>
                  )
                },
              }}
            </VexColumn>
          </VexTable>
        </UiCard>
      </div>
    )
  },
})
