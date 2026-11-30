import { computed, defineComponent, onMounted, onUnmounted, ref } from "vue"
import { useRouter } from "vue-router"
import { UiButton, UiEmpty, UiIcon, UiProgress, UiTag, UiTooltip, toast } from "~/ui"
import { Refresh } from "~/ui/icons"
import {
  mediaCancelTask,
  mediaListScanTasks,
  mediaListScrapeTasks,
  mediaRetryTask,
  type MediaScanTask,
  type MediaScrapeStatus,
} from "~/api/media"
import { formatTime } from "~/utils/format"
import { t } from "~/i18n"

/**
 * 媒体任务中心 —— `/media/tasks`（需登录）。
 *
 * 媒体侧原来只有「点扫描 → 转圈」这一层反馈，进度去哪看？只能去管理台。这一页把
 * 两件**常驻后台任务**摊开：
 *
 * 1. **扫描**（`GET /media/tasks`）：每个库一行，跑着的显示当前路径与进度；
 * 2. **刮削**（`GET /media/scrape/tasks`）：每个库的待刮 / 已刮 / 失败计数。
 *
 * 只读之外，行内提供「取消 / 重试」：与 Peach 的任务中心一致，用户在这里就能
 * 停掉一轮跑错的扫描或重新刮削，而不必退回管理台。实际动作由后端按任务键
 * （`scan:{库 id}` / `scrape:{库 id}`）委派给扫描服务与刮削协调器，本页不维护第二套状态。
 *
 * 轮询 2.5 秒，与媒体库管理页同一节奏；页面不可见时不轮询（切到后台标签页不烧 CPU）。
 */

const POLL_MS = 2500

export default defineComponent({
  name: "MediaTasksPage",
  setup() {
    const router = useRouter()

    const scans = ref<MediaScanTask[]>([])
    const scrapes = ref<MediaScrapeStatus[]>([])
    const loading = ref(false)
    const updatedAt = ref("")

    async function load() {
      loading.value = true
      try {
        const [scanResp, scrapeResp] = await Promise.all([
          mediaListScanTasks(),
          mediaListScrapeTasks(),
        ])
        if (scanResp.code === 200) scans.value = scanResp.data ?? []
        if (scrapeResp.code === 200) scrapes.value = scrapeResp.data ?? []
        updatedAt.value = formatTime(new Date().toISOString())
      } finally {
        loading.value = false
      }
    }

    let timer: ReturnType<typeof setInterval> | null = null

    function stopPolling() {
      if (timer) clearInterval(timer)
      timer = null
    }

    function startPolling() {
      stopPolling()
      timer = setInterval(() => {
        if (document.visibilityState === "visible") void load()
      }, POLL_MS)
    }

    onMounted(() => {
      void load()
      startPolling()
    })
    onUnmounted(stopPolling)

    const anyRunning = computed(
      () => scans.value.some((scan) => scan.is_running) || scrapes.value.some((s) => s.running),
    )

    /** 扫描进度百分比：总数未知时给「不确定」形态（striped + 不定值）。 */
    function scanPercent(scan: MediaScanTask): number {
      if (!scan.found || scan.found <= 0) return 0
      return Math.min(100, Math.round((scan.added / scan.found) * 100))
    }

    function scanStateTag(scan: MediaScanTask) {
      if (scan.is_running) return { type: "warning" as const, text: t("media.tasks_running") }
      if (scan.error) return { type: "danger" as const, text: t("media.tasks_failed") }
      if (scan.state === "completed")
        return { type: "success" as const, text: t("media.tasks_completed") }
      return { type: "info" as const, text: scan.state || t("media.tasks_idle") }
    }

    /** 正在执行行内操作的键（同一时刻只允许一个按钮转圈，避免连点重复提交）。 */
    const actingKey = ref("")

    async function runTask(key: string, action: "cancel" | "retry") {
      actingKey.value = key
      try {
        const resp =
          action === "cancel" ? await mediaCancelTask(key) : await mediaRetryTask(key)
        if (resp.code !== 200) {
          toast.error(resp.message || t("media.tasks_action_failed"))
          return
        }
        toast.success(
          action === "cancel" ? t("media.tasks_cancelled") : t("media.tasks_retried"),
        )
        await load()
      } finally {
        actingKey.value = ""
      }
    }

    return () => (
      <div class="ol-media">
        <div class="ol-media-toolbar">
          <div class="ol-media-title-row">
            <span class="ol-media-page-title">{t("media.tab_tasks")}</span>
            <span class="ol-media-page-sub">
              {t("media.tasks_updated", { time: updatedAt.value })}
            </span>
          </div>
          <div class="ol-media-tools">
            <UiTag size="small" type={anyRunning.value ? "warning" : "info"}>
              {anyRunning.value ? t("media.tasks_busy") : t("media.tasks_idle")}
            </UiTag>
            <UiButton size="small" text={true} loading={loading.value} onClick={() => void load()}>
              <UiIcon style={{ marginRight: "4px" }}>
                <Refresh />
              </UiIcon>
              {t("global.refresh")}
            </UiButton>
            <UiButton size="small" text={true} onClick={() => router.push("/@manage/media")}>
              {t("media.tasks_manage")}
            </UiButton>
          </div>
        </div>

        <section class="ol-media-section">
          <div class="ol-media-section-head">
            <div class="ol-media-section-title">{t("media.tasks_scan")}</div>
          </div>
          {scans.value.length === 0 ? (
            <UiEmpty description={t("media.tasks_empty")} />
          ) : (
            <div class="olm-task-list">
              {scans.value.map((scan) => {
                const tag = scanStateTag(scan)
                return (
                  <div key={`scan-${scan.library_id}`} class="olm-task-row">
                    <div class="olm-task-main">
                      <div class="olm-task-title">
                        {scan.library_name}
                        <UiTag size="small" type={tag.type}>
                          {tag.text}
                        </UiTag>
                      </div>
                      <div class="olm-task-sub">
                        {scan.is_running
                          ? scan.current_path || scan.path
                          : t("media.tasks_stats", {
                              found: scan.found,
                              added: scan.added,
                              updated: scan.updated,
                              removed: scan.removed,
                            })}
                      </div>
                      {scan.is_running ? (
                        <UiProgress
                          percentage={scanPercent(scan)}
                          strokeWidth={4}
                          showText={false}
                          status="warning"
                        />
                      ) : null}
                    </div>
                    <div class="olm-task-times">
                      <div>{formatTime(scan.started_at)}</div>
                      <div class="olm-task-muted">{formatTime(scan.finished_at)}</div>
                    </div>
                    <div class="olm-task-actions">
                      {scan.is_running ? (
                        <UiButton
                          size="small"
                          text={true}
                          loading={actingKey.value === `scan:${scan.library_id}`}
                          onClick={() => void runTask(`scan:${scan.library_id}`, "cancel")}
                        >
                          {t("media.tasks_cancel")}
                        </UiButton>
                      ) : (
                        <UiButton
                          size="small"
                          text={true}
                          loading={actingKey.value === `scan:${scan.library_id}`}
                          onClick={() => void runTask(`scan:${scan.library_id}`, "retry")}
                        >
                          {t("media.tasks_retry")}
                        </UiButton>
                      )}
                    </div>
                  </div>
                )
              })}
            </div>
          )}
        </section>

        <section class="ol-media-section">
          <div class="ol-media-section-head">
            <div class="ol-media-section-title">{t("media.tasks_scrape")}</div>
          </div>
          {scrapes.value.length === 0 ? (
            <UiEmpty description={t("media.tasks_empty")} />
          ) : (
            <div class="olm-task-list">
              {scrapes.value.map((status) => (
                <div key={`scrape-${status.library_id}`} class="olm-task-row">
                  <div class="olm-task-main">
                    <div class="olm-task-title">
                      {status.library_name}
                      {status.running ? (
                        <UiTag size="small" type="warning">
                          {t("media.tasks_running")}
                        </UiTag>
                      ) : null}
                    </div>
                    <div class="olm-task-sub">
                      {t("media.tasks_scrape_stats", {
                        pending: status.pending,
                        matched: status.matched,
                        unmatched: status.unmatched,
                      })}
                    </div>
                    {status.running && status.batch_size > 0 ? (
                      <UiProgress
                        percentage={Math.min(
                          100,
                          Math.round((status.batch_done / status.batch_size) * 100),
                        )}
                        strokeWidth={4}
                        status={status.failed > 0 ? "error" : "default"}
                      />
                    ) : null}
                  </div>
                  {status.error ? (
                    <UiTooltip content={status.error} placement="left">
                      <span class="olm-task-error">{t("media.tasks_failed_count", { count: status.failed })}</span>
                    </UiTooltip>
                  ) : (
                    <div class="olm-task-times">
                      <div class="olm-task-muted">
                        {t("media.tasks_failed_count", { count: status.failed })}
                      </div>
                    </div>
                  )}
                  <div class="olm-task-actions">
                    {status.running ? (
                      <UiButton
                        size="small"
                        text={true}
                        loading={actingKey.value === `scrape:${status.library_id}`}
                        onClick={() => void runTask(`scrape:${status.library_id}`, "cancel")}
                      >
                        {t("media.tasks_cancel")}
                      </UiButton>
                    ) : status.pending > 0 ? (
                      <UiButton
                        size="small"
                        text={true}
                        loading={actingKey.value === `scrape:${status.library_id}`}
                        onClick={() => void runTask(`scrape:${status.library_id}`, "retry")}
                      >
                        {t("media.tasks_retry")}
                      </UiButton>
                    ) : null}
                  </div>
                </div>
              ))}
            </div>
          )}
        </section>
      </div>
    )
  },
})
