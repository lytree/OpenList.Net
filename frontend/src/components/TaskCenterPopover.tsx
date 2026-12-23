import { defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import { UiButton, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon } from "~/ui"
import { List } from "~/ui/icons"
import {
  mediaListScanTasks,
  mediaListScrapeTasks,
  type MediaScanTask,
  type MediaScrapeStatus,
} from "~/api/media"
import { taskPending } from "~/api/tasks"
import { t } from "~/i18n"
import { useUserStore } from "~/stores/user"

const POLL_MS = 4000
const MAX_ROWS = 5

export interface TaskSummaryRow {
  key: string
  kind: "scan" | "scrape"
  title: string
  running: boolean
  failed: boolean
  detail: string
}

/** 把两套媒体任务状态收敛成顶栏摘要；只展示运行中或最近失败的任务。 */
export function summarizeMediaTasks(
  scans: MediaScanTask[],
  scrapes: MediaScrapeStatus[],
): { rows: TaskSummaryRow[]; running: number; failed: number } {
  const rows: TaskSummaryRow[] = []
  for (const scan of scans) {
    const running = scan.is_running || scan.state === "running"
    const failed = scan.state === "failed" || Boolean(scan.error)
    if (!running && !failed) continue
    rows.push({
      key: `scan:${scan.library_id}`,
      kind: "scan",
      title: scan.library_name,
      running,
      failed,
      detail: running
        ? scan.current_path ||
          t("media.tasks_stats", {
            found: scan.found,
            added: scan.added,
            updated: scan.updated,
            removed: scan.removed,
          })
        : scan.error || t("media.tasks_failed")
    })
  }
  for (const scrape of scrapes) {
    // failed 是本轮累计失败数，运行中也应显示；只有完全没有活动与失败时才隐藏。
    const failed = scrape.failed > 0
    if (!scrape.running && !failed) continue
    rows.push({
      key: `scrape:${scrape.library_id}`,
      kind: "scrape",
      title: scrape.library_name,
      running: scrape.running,
      failed: !scrape.running && failed,
      detail: scrape.running
        ? `${scrape.batch_done}/${scrape.batch_size}${failed ? ` · ${t("media.tasks_scrape_failed", { count: scrape.failed })}` : ""}`
        : scrape.error || t("media.tasks_scrape_failed", { count: scrape.failed }),
    })
  }
  rows.sort((a, b) => Number(b.running) - Number(a.running) || Number(b.failed) - Number(a.failed))
  return {
    rows: rows.slice(0, MAX_ROWS),
    running: rows.filter((row) => row.running).length,
    failed: rows.filter((row) => row.failed).length,
  }
}

export default defineComponent({
  name: "TaskCenterPopover",
  setup() {
    const router = useRouter()
    const user = useUserStore()
    const scans = ref<MediaScanTask[]>([])
    const scrapes = ref<MediaScrapeStatus[]>([])
    /** Tasks awaiting manual confirmation after restart reconciliation (all types). */
    const pendingConfirm = ref(0)
    const open = ref(false)
    const loaded = ref(false)
    const unavailable = ref(false)
    let timer: ReturnType<typeof setInterval> | null = null
    let inFlight = false
    let disposed = false

    function stopPolling() {
      if (timer !== null) clearInterval(timer)
      timer = null
    }

    function syncPolling() {
      stopPolling()
      if (disposed || document.hidden) return
      const summary = summarizeMediaTasks(scans.value, scrapes.value)
      if (open.value || summary.running > 0 || pendingConfirm.value > 0) {
        timer = setInterval(() => void load(), POLL_MS)
      }
    }

    async function load() {
      if (!user.isLogin || inFlight || disposed) return
      inFlight = true
      try {
        const [scanResp, scrapeResp, pendingResp] = await Promise.all([
          mediaListScanTasks(),
          mediaListScrapeTasks(),
          taskPending().catch(() => null),
        ])
        if (disposed) return
        pendingConfirm.value = pendingResp?.code === 200
          ? (pendingResp.data ?? []).reduce((n, group) => n + group.tasks.length, 0)
          : 0
        if (scanResp.code === 200 && scrapeResp.code === 200) {
          scans.value = scanResp.data ?? []
          scrapes.value = scrapeResp.data ?? []
          unavailable.value = false
        } else {
          unavailable.value = true
        }
        loaded.value = true
        syncPolling()
      } catch {
        // 顶栏摘要不能因为任务接口暂时不可用而打断媒体浏览。
        unavailable.value = true
        loaded.value = true
        syncPolling()
      } finally {
        inFlight = false
      }
    }

    function onVisible(value: boolean) {
      open.value = value
      if (value) void load()
      syncPolling()
    }

    function onVisibility() {
      if (document.hidden) stopPolling()
      else {
        void load()
        syncPolling()
      }
    }

    function openTasks() {
      open.value = false
      void router.push("/@manage/tasks")
    }

    function openPending() {
      open.value = false
      void router.push({ path: "/@manage/tasks", query: { pending: "1" } })
    }

    onMounted(() => {
      document.addEventListener("visibilitychange", onVisibility)
      void load()
    })
    onBeforeUnmount(() => {
      disposed = true
      document.removeEventListener("visibilitychange", onVisibility)
      stopPolling()
    })

    return () => {
      const summary = summarizeMediaTasks(scans.value, scrapes.value)
      const count = summary.running + pendingConfirm.value
      return (
        <UiDropdown
          trigger="click"
          placement="bottom-end"
          onVisibleChange={onVisible}
          onCommand={(command: string) => {
            if (command === "all") openTasks()
            else if (command === "pending") openPending()
          }}
          v-slots={{
            default: () => (
              <UiButton
                text={true}
                circle={true}
                class="olm-icon-btn olm-task-trigger"
                aria-label={t("media.tab_tasks")}
              >
                <UiIcon>
                  <List />
                </UiIcon>
                {count > 0 ? <span class="olm-task-badge">{count > 9 ? "9+" : count}</span> : null}
                {count === 0 && summary.failed > 0 ? <span class="olm-task-dot is-failed" /> : null}
              </UiButton>
            ),
            dropdown: () => (
              <UiDropdownMenu>
                <div class="olm-task-panel">
                  <div class="olm-task-head">
                    <strong>{t("media.tab_tasks")}</strong>
                    {count > 0 ? <span>{t("media.tasks_running_count", { count })}</span> : null}
                  </div>
                  {!loaded.value ? (
                    <div class="olm-task-empty">{t("global.loading")}</div>
                  ) : unavailable.value ? (
                    <div class="olm-task-empty">{t("media.tasks_unavailable")}</div>
                  ) : summary.rows.length === 0 ? (
                    <div class="olm-task-empty">{t("media.tasks_empty")}</div>
                  ) : (
                    summary.rows.map((row) => (
                      <div class="olm-task-row" key={row.key}>
                        <span
                          class={[
                            "olm-task-state",
                            row.running ? "is-running" : row.failed ? "is-failed" : "",
                          ]}
                        />
                        <div class="olm-task-copy">
                          <div class="olm-task-title">
                            <span class="olm-task-kind">
                              {row.kind === "scan" ? t("media.tasks_scan") : t("media.tasks_scrape")}
                            </span>
                            <span>{row.title}</span>
                          </div>
                          <div class="olm-task-detail" title={row.detail}>
                            {row.running ? row.detail : row.failed ? t("media.tasks_failed") : row.detail}
                          </div>
                        </div>
                      </div>
                    ))
                  )}
                </div>
                {pendingConfirm.value > 0 ? (
                  <UiDropdownItem command="pending">
                    {t("tasks.needs_confirmation")} · {pendingConfirm.value}
                  </UiDropdownItem>
                ) : null}
                <UiDropdownItem command="all" divided={true}>
                  {t("media.tasks_manage")}
                </UiDropdownItem>
              </UiDropdownMenu>
            ),
          }}
        />
      )
    }
  },
})
