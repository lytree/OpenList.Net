import { RouterLink } from "vue-router"
import { taskOverview, type TaskOverview } from "~/api/tasks"
import { systemInfo, type SystemInfo } from "~/api/system"
import { computed, defineComponent, onMounted, ref } from "vue"
import {
  UiAlert,
  UiButton,
  UiEmpty,
  UiIcon,
  UiSkeleton,
  UiTag,
  UiTooltip,
} from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { Coin, Odometer, Refresh, Search, VideoCamera } from "~/ui/icons"
import "~/styles/dashboard-extra.scss"
import { getIndexProgress, getScanProgress, listStorages } from "~/api/admin"
import {
  mediaListScrapeTasks,
  mediaStats,
  type MediaScrapeStatus,
  type MediaStats,
} from "~/api/media"
import type {
  IndexProgress,
  PageResp,
  Resp,
  ScanProgress,
  StorageWithDriver,
} from "~/api/types"
import {
  libraryHealth,
  libraryMatchRate,
  libraryState,
  libraryStateTagType,
  storageStats,
} from "~/utils/dashboard"
import { hoursOf, topBuckets } from "~/utils/mediaCatalog"
import { formatTime, humanSize } from "~/utils/format"
import { t } from "~/i18n"

/**
 * 管理台仪表盘 —— `/@manage/dashboard`。
 *
 * 不做自动轮询：仪表盘是「看一眼现状」的页面，进来拉一次 + 手动刷新就够了。
 *    真要盯进度，媒体库管理页与索引页本来就有轮询。
 */

/** 失败来源在界面上显示的名字（也用于拼 warning 文案）。 */
const SOURCES = ["storages", "stats", "scrape", "index", "scan", "tasks", "system"] as const
type SourceName = (typeof SOURCES)[number]

/** 分布图最多展示的桶数：再多就成噪音。 */
const TOP_N = 8

export default defineComponent({
  name: "DashboardPage",
  setup() {
    const storages = ref<StorageWithDriver[]>([])
    const stats = ref<MediaStats | null>(null)
    const scrape = ref<MediaScrapeStatus[]>([])
    const index = ref<IndexProgress | null>(null)
    const scan = ref<ScanProgress | null>(null)

    const loading = ref(false)
    /** 首次加载完成前不渲染面板，避免「先是一排 0 再跳成真实数字」。 */
    const firstLoad = ref(true)
    const loadedAt = ref("")
    const failed = ref<SourceName[]>([])

    const tasks = ref<TaskOverview | null>(null)
    const system = ref<SystemInfo | null>(null)

    async function load(only?: SourceName) {
      if (loading.value) return
      loading.value = true
      const failures = only ? failed.value.filter(n => n !== only) : []

      // 统一收口：业务失败（code != 200）与网络层异常都只记来源，不抛给调用方，
      // 否则 Promise.all 会在第一个失败处短路，剩下的面板永远拿不到数据。
      async function settle<T>(name: SourceName, run: () => Promise<Resp<T>>): Promise<T | null> {
        if (only && only !== name) return null
        try {
          const resp = await run()
          if (resp.code === 200 && resp.data != null) return (resp.data ?? null) as T | null
        } catch {
          /* 网络层失败：与业务失败同样处理 */
        }
        failures.push(name)
        return null
      }

      const [storagePage, statsData, scrapeRows, indexData, overview, info, scanData] =
        await Promise.all([
          settle<PageResp<StorageWithDriver>>("storages", () => listStorages()),
          settle<MediaStats>("stats", () => mediaStats()),
          settle<MediaScrapeStatus[]>("scrape", () => mediaListScrapeTasks()),
          settle<IndexProgress>("index", () => getIndexProgress()),
          settle("tasks", taskOverview),
          settle("system", systemInfo),
          settle<ScanProgress>("scan", () => getScanProgress()),
        ])

      // 列表类端点都返回 `{ content, total }` 信封，仪表盘只需要 content（total 与长度一致）
      if (!only || only === "tasks") tasks.value = overview
      if (!only || only === "system") system.value = info
      if (!only || only === "storages") storages.value = storagePage?.content ?? []
      if (!only || only === "stats") stats.value = statsData
      if (!only || only === "scrape") scrape.value = scrapeRows ?? []
      if (!only || only === "index") index.value = indexData
      if (!only || only === "scan") scan.value = scanData

      failed.value = failures
      loadedAt.value = new Date().toISOString()
      loading.value = false
      firstLoad.value = false
    }

    onMounted(() => void load())

    const storage = computed(() => storageStats(storages.value))
    const health = computed(() => libraryHealth(scrape.value))
    const genres = computed(() => topBuckets(stats.value?.by_genre ?? [], TOP_N))
    const maxDriver = computed(() => Math.max(1, ...storage.value.byDriver.map((b) => b.count)))
    const maxGenre = computed(() => Math.max(1, ...genres.value.map((b) => b.count)))

    /** 一行「索引 / 扫描 / 刮削」的状态展示，避免三块重复 JSX。 */
    function renderSysRow(label: string, running: boolean | null, note: string, error?: string) {
      return (
        <div class="ol-dash-sys-row">
          <span class="ol-dash-sys-label">{label}</span>
          {running === null ? (
            <UiTag size="small" type="info">
              {t("manage.dashboard.unknown")}
            </UiTag>
          ) : (
            <UiTag size="small" type={running ? "primary" : "success"}>
              {running ? t("manage.dashboard.running") : t("manage.dashboard.idle")}
            </UiTag>
          )}
          <span class="ol-dash-sys-note">{note}</span>
          {error ? (
            <UiTooltip content={error} placement="top">
              <span class="ol-dash-err">{t("manage.dashboard.has_error")}</span>
            </UiTooltip>
          ) : null}
        </div>
      )
    }

    return () => {
      const media = stats.value
      const unknown = t("manage.dashboard.unknown")
      const counts = tasks.value?.counts ?? []
      const pendingTotal = counts.reduce((n, c) => n + (c.pending ?? 0), 0)
      const cards: {
        key: string
        value: string | number
        label: string
        sub: string
        icon: unknown
      }[] = [
        {
          key: "storages",
          value: failed.value.includes("storages") ? unknown : storage.value.total,
          label: t("manage.dashboard.card_storages"),
          sub: failed.value.includes("storages") ? "" : t("manage.dashboard.sub_storages", {
            enabled: storage.value.enabled,
            disabled: storage.value.disabled,
          }),
          icon: Coin,
        },
        {
          key: "libraries",
          value: media?.item_count ?? unknown,
          label: t("manage.dashboard.works"),
          sub: media ? t("manage.dashboard.card_libraries") + " · " + media.library_count : "",
          icon: VideoCamera,
        },
        {
          key: "running",
          value: tasks.value ? counts.reduce((n, c) => n + c.running, 0) : unknown,
          label: t("manage.dashboard.active"),
          sub: t("manage.dashboard.scope"),
          icon: Refresh,
        },
        {
          key: "failed",
          value: tasks.value ? counts.reduce((n, c) => n + c.failed, 0) : unknown,
          label: t("manage.dashboard.issues"),
          sub: t("manage.dashboard.failed"),
          icon: Search,
        },
        {
          key: "capacity",
          value: media && media.total_bytes > 0 ? humanSize(media.total_bytes) : unknown,
          label: t("manage.dashboard.card_capacity"),
          sub: !media ? "" : t("manage.dashboard.sub_capacity", {
            hours: hoursOf(media?.total_duration_seconds ?? 0),
            files: media?.file_count ?? 0,
          }),
          icon: Odometer,
        },
        {
          key: "index",
          value: index.value?.obj_count.toLocaleString() ?? unknown,
          label: t("manage.dashboard.card_index"),
          sub:
            !index.value ? "" : !index.value.is_done
              ? t("manage.dashboard.sub_index_running")
              : t("manage.dashboard.sub_index", {
                  time: formatTime(index.value?.last_done_time),
                }),
          icon: Search,
        },
      ]

      return (
        <div class="ol-manage-page ol-dashboard">
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("manage.dashboard.title")}</h2>
            <div class="ol-manage-actions">
              {loadedAt.value ? (
                <span class="ol-dash-stamp">
                  {t("manage.dashboard.updated_at", { time: formatTime(loadedAt.value) })}
                </span>
              ) : null}
              <UiButton size="small" loading={loading.value} onClick={() => void load()}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("manage.dashboard.refresh")}
              </UiButton>
            </div>
          </div>

          {failed.value.length > 0 ? (
            <UiAlert
              class="ol-dash-alert"
              type="warning"
              showIcon={true}
              closable={false}
              title={t("manage.dashboard.partial_failed", {
                names: failed.value
                  .map((name) => t(`manage.dashboard.src_${name}`))
                  .join(" / "),
              })}
            />
          ) : null}

          {failed.value.map(name => (
            <UiButton disabled={loading.value} onClick={() => load(name)}>
              {t("manage.dashboard.refresh")} · {t("manage.dashboard.src_" + name)}
            </UiButton>
          ))}
          {firstLoad.value ? (
            <UiSkeleton rows={10} animated={true} />
          ) : (
            <>
              <div class="ol-dash-cards">
                {cards.map((card) => {
                  const Icon = card.icon as typeof Refresh
                  return (
                    <div class={["ol-dash-card", card.key === "failed" && Number(card.value) > 0 && "has-errors"]} key={card.key}>
                      <div class="ol-dash-card-head">
                        <span class="ol-dash-card-icon">
                          <UiIcon><Icon /></UiIcon>
                        </span>
                        <span class="ol-dash-card-label">{card.label}</span>
                      </div>
                      <span class="ol-dash-card-value">{card.value}</span>
                      <span class="ol-dash-card-sub">{card.sub}</span>
                      {(card.key === "failed" || card.key === "running") && counts.map(c => {
                        const failedTask = card.key === "failed"
                        const count = failedTask ? c.failed : c.running
                        return count > 0 && <RouterLink to={{ path: "/@manage/tasks", query: { type: c.type, state: failedTask ? "3" : "1" } }}>
                          {t("tasks." + c.type)} · {count}
                        </RouterLink>
                      })}
                      {card.key === "failed" && pendingTotal > 0 && (
                        <RouterLink to={{ path: "/@manage/tasks", query: { pending: "1" } }}>
                          {t("tasks.needs_confirmation")} · {pendingTotal}
                        </RouterLink>
                      )}
                    </div>
                  )
                })}
              </div>

              {tasks.value && <section class="ol-dash-panel">
                <div class="ol-dash-panel-head">
                  <h3 class="ol-dash-panel-title">{t("manage.dashboard.recent")}</h3>
                  <RouterLink class="ol-text-link" to="/@manage/tasks">{t("manage.sidemenu.tasks")}</RouterLink>
                </div>
                {tasks.value.recent.length === 0 && <span class="ol-dash-panel-note">{t("manage.dashboard.no_data")}</span>}
                {tasks.value.recent.map(row => <div class="ol-dash-task">
                  <RouterLink to={{ path: "/@manage/tasks", query: { type: row.type, done: [2, 3, 5].includes(row.state) ? "1" : "0" } }}>
                    {row.name} · {row.recovery === 2 ? t("tasks.needs_confirmation") : t("tasks.state." + row.state)}
                  </RouterLink>
                </div>)}
              </section>}
              {!failed.value.includes("scrape") && <section class="ol-dash-panel">
                <div class="ol-dash-panel-head">
                  <h3 class="ol-dash-panel-title">{t("manage.dashboard.library_health")}</h3>
                  <span class="ol-dash-panel-note">
                    {t("manage.dashboard.library_health_sub", {
                      matched: health.value.matched,
                      total: health.value.matched + health.value.pending + health.value.unmatched,
                      pending: health.value.pending,
                      unmatched: health.value.unmatched,
                    })}
                  </span>
                </div>
                {scrape.value.length === 0 ? (
                  <UiEmpty description={t("manage.dashboard.no_library")} imageSize={60} />
                ) : (
                  <>
                    <div class="ol-health-mobile">
                      {scrape.value.map(row => <details key={row.library_id}>
                        <summary>{row.library_name} · {libraryMatchRate(row)}%</summary>
                        {t("manage.dashboard.library_health_sub", { matched: row.matched, total: row.matched + row.pending + row.unmatched, pending: row.pending, unmatched: row.unmatched })}
                      </details>)}
                    </div>
                    <div class="ol-health-wide"><VexTable data={scrape.value} size="small" rowKey="library_id" border={false}>
                    <VexColumn label={t("manage.dashboard.col_library")} minWidth={160}>
                      {{
                        default: ({ row }) => {
                          const r = row as MediaScrapeStatus
                          return <span title={r.library_name}>{r.library_name}</span>
                        },
                      }}
                    </VexColumn>
                    <VexColumn label={t("manage.dashboard.col_rate")} width={150}>
                      {{
                        default: ({ row }) => {
                          const rate = libraryMatchRate(row as MediaScrapeStatus)
                          return (
                            <div class="ol-dash-meter">
                              <div class="ol-dash-meter-track">
                                <div
                                  class="ol-dash-meter-fill"
                                  style={{ width: `${rate}%` }}
                                  data-rate={rate}
                                />
                              </div>
                              <span class="ol-dash-meter-value">{rate}%</span>
                            </div>
                          )
                        },
                      }}
                    </VexColumn>
                    <VexColumn
                      prop="matched"
                      label={t("manage.dashboard.col_matched")}
                      width={90}
                    />
                    <VexColumn
                      prop="pending"
                      label={t("manage.dashboard.col_pending")}
                      width={90}
                    />
                    <VexColumn
                      prop="unmatched"
                      label={t("manage.dashboard.col_unmatched")}
                      width={100}
                    />
                    <VexColumn label={t("manage.dashboard.col_state")} minWidth={150}>
                      {{
                        default: ({ row }) => {
                          const r = row as MediaScrapeStatus
                          const state = libraryState(r)
                          const tag = (
                            <UiTag size="small" type={libraryStateTagType(state)}>
                              {t(`manage.dashboard.state_${state}`)}
                            </UiTag>
                          )
                          // 运行中补一条「本轮进度」；失败补错误原文的 tooltip。
                          // 其余状态不需要额外信息 —— 表格左侧的计数就是全部内容。
                          if (state === "running") {
                            return (
                              <span class="ol-dash-state">
                                {tag}
                                <span class="ol-dash-state-note">
                                  {r.batch_done}/{r.batch_size}
                                </span>
                              </span>
                            )
                          }
                          if (state === "failed") {
                            return (
                              <UiTooltip content={r.error || "-"} placement="top">
                                <span class="ol-dash-state">{tag}</span>
                              </UiTooltip>
                            )
                          }
                          return <span class="ol-dash-state">{tag}</span>
                        },
                      }}
                    </VexColumn>
                  </VexTable></div>
                  </>
                )}
              </section>}

              <div class="ol-dash-grid">
                {!failed.value.includes("storages") && <section class="ol-dash-panel">
                  <div class="ol-dash-panel-head">
                    <h3 class="ol-dash-panel-title">{t("manage.dashboard.driver_dist")}</h3>
                    <span class="ol-dash-panel-note">
                      {t("manage.dashboard.driver_dist_sub", { count: storage.value.enabled })}
                    </span>
                  </div>
                  {storage.value.byDriver.length === 0 ? (
                    <UiEmpty description={t("manage.dashboard.no_data")} imageSize={50} />
                  ) : (
                    <div class="ol-dash-bars">
                      {storage.value.byDriver.map((bucket) => (
                        <div class="ol-dash-bar-row" key={bucket.name}>
                          <span class="ol-dash-bar-label" title={bucket.name}>
                            {bucket.name}
                          </span>
                          <div class="ol-dash-meter-track">
                            <div
                              class="ol-dash-meter-fill"
                              style={{ width: `${(bucket.count / maxDriver.value) * 100}%` }}
                            />
                          </div>
                          <span class="ol-dash-bar-value">{bucket.count}</span>
                        </div>
                      ))}
                    </div>
                  )}
                </section>}

                {media && <section class="ol-dash-panel">
                  <div class="ol-dash-panel-head">
                    <h3 class="ol-dash-panel-title">{t("manage.dashboard.genre_dist")}</h3>
                    <span class="ol-dash-panel-note">
                      {t("manage.dashboard.genre_dist_sub", { count: media?.item_count ?? 0 })}
                    </span>
                  </div>
                  {genres.value.length === 0 ? (
                    <UiEmpty description={t("manage.dashboard.no_data")} imageSize={50} />
                  ) : (
                    <div class="ol-dash-bars">
                      {genres.value.map((bucket) => (
                        <div class="ol-dash-bar-row" key={bucket.value}>
                          <span class="ol-dash-bar-label" title={bucket.value}>
                            {bucket.value}
                          </span>
                          <div class="ol-dash-meter-track">
                            <div
                              class="ol-dash-meter-fill"
                              style={{ width: `${(bucket.count / maxGenre.value) * 100}%` }}
                            />
                          </div>
                          <span class="ol-dash-bar-value">{bucket.count}</span>
                        </div>
                      ))}
                    </div>
                  )}
                </section>}
              </div>

              <section class="ol-dash-panel">
                <div class="ol-dash-panel-head">
                  <h3 class="ol-dash-panel-title">{t("manage.dashboard.system")}</h3>
                </div>
                {system.value && <p>{system.value.version} · {system.value.os} · {system.value.runtime} · {system.value.database.type}</p>}
                {renderSysRow(
                  t("manage.dashboard.sys_index"),
                  index.value ? !index.value.is_done : null,
                  !index.value ? unknown : [
                    t("manage.dashboard.objects", { count: index.value?.obj_count ?? 0 }),
                    formatTime(index.value?.last_done_time),
                  ].join(" · "),
                  index.value?.error,
                )}
                {renderSysRow(
                  t("manage.dashboard.sys_scan"),
                  scan.value ? !scan.value.is_done : null,
                  !scan.value ? unknown : t("manage.dashboard.objects", { count: scan.value?.obj_count ?? 0 }),
                )}
                {renderSysRow(
                  t("manage.dashboard.sys_scrape"),
                  scrape.value.some((row) => row.running) ? true : health.value.libraries > 0 ? false : null,
                  health.value.libraries > 0
                    ? t("manage.dashboard.scrape_running_libs", {
                        count: health.value.running,
                        total: health.value.libraries,
                      })
                    : failed.value.includes("scrape") ? unknown : t("manage.dashboard.no_library"),
                )}
              </section>
            </>
          )}
        </div>
      )
    }
  },
})
