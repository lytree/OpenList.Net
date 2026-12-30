import LibraryRootDraftDialog from "./LibraryRootDraftDialog"
import SeriesFolderDialog from "./SeriesFolderDialog"
import { useRouter } from "vue-router"
import { defineComponent, computed, onMounted, onUnmounted, reactive, ref } from "vue"
import { UiAlert, UiButton, UiCard, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogClose, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiForm, UiFormField, UiIcon, UiInput, UiProgress, UiSelect, UiSelectOption, UiSwitch, UiTag, confirm, toast } from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { Close, Delete, Edit, Film, List, MagicStick, Plus, Refresh, VideoPause, VideoPlay } from "~/ui/icons"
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
    autoScan: true,
    isPrivate: false,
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
    const form = reactive<LibraryForm>(emptyForm())

    const logsVisible = ref(false)
    const logsFor = ref<MediaLibrary | null>(null)
    const logs = ref<MediaScanLog[]>([])
    const logsLoading = ref(false)

    let timer: number | undefined

    async function load() {
      loading.value = true
      error.value = ""
      const resp = await mediaListLibraries()
      loading.value = false
      if (resp.code !== 200) {
        error.value = resp.message
        return
      }
      rows.value = resp.data
    }

    const prevRunning = new Set<number>()

    async function loadTasks() {
      // 扫描与刮削各有一个「跨库聚合」接口，同一频率一起取：
      // 逐库请求的话，一个库两条，20 个库每 2.5s 就是 40 个请求。
      const [taskResp, scrapeResp] = await Promise.all([mediaListScanTasks(), mediaListScrapeTasks()])

      // 未登录拿不到刮削状态（403），此时保持空数组，列显示 "-"、按钮整列不渲染。
      if (scrapeResp.code === 200) scrapes.value = scrapeResp.data

      if (taskResp.code !== 200) return
      tasks.value = taskResp.data
      const nowRunning = new Set(taskResp.data.filter((t) => t.is_running).map((t) => t.library_id))
      // 有库从 running 走到结束（完成/失败/取消）：行内 last_scan_at 已过期，补一次列表刷新
      const finished = [...prevRunning].some((id) => !nowRunning.has(id))
      prevRunning.clear()
      nowRunning.forEach((id) => prevRunning.add(id))
      if (finished) void load()
    }

    onMounted(() => {
      void load()
      void loadTasks()
      // 扫描是后台任务：页面驻留期间低频轮询跨库任务卡，覆盖进度与结果刷新
      timer = window.setInterval(() => void loadTasks(), 2500)
    })
    onUnmounted(() => window.clearInterval(timer))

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

    function openCreate() {
      editing.value = null
      Object.assign(form, emptyForm())
      dialogVisible.value = true
    }

    function openEdit(row: MediaLibrary) {
      editing.value = row
      Object.assign(form, {
        name: row.name,
        path: row.path,
        type: row.type,
        autoScan: row.auto_scan,
        isPrivate: row.private === true,
        language: row.metadata_language ?? "",
        include: row.include_regexes ?? "",
        exclude: row.exclude_regexes ?? "",
        scrapeRules: (row.scrape_rules ?? []).map((r) => ({ ...r, enabled: r.enabled !== false })),
      })
      dialogVisible.value = true
    }

    function updateScrapeRule(index: number, patch: Partial<MixedScrapeRule>) {
      form.scrapeRules = form.scrapeRules.map((r, i) => (i === index ? { ...r, ...patch } : r))
    }

    async function onSave() {
      if (!form.name.trim()) {
        toast.warning(t("media.name_required"))
        return
      }
      if (!form.path.startsWith("/")) {
        toast.warning(t("media.path_required"))
        return
      }
      if (form.scrapeRules.some((r) => !r.pattern.trim())) {
        toast.warning(t("media.manage.scrape_rule_pattern_required"))
        return
      }
      const scrapeRules: MixedScrapeRule[] = form.scrapeRules.map((r) => ({
        ...(r.name?.trim() ? { name: r.name.trim() } : {}),
        enabled: r.enabled !== false,
        match: r.match,
        pattern: r.pattern.trim(),
        provider: r.provider,
        ...(r.provider === "tmdb" && r.media_type ? { media_type: r.media_type } : { media_type: null }),
      }))
      const payload = {
        name: form.name.trim(),
        type: form.type,
        auto_scan: form.autoScan,
        private: form.isPrivate,
        metadata_language: form.language.trim() || undefined,
        // 空串 = 清除名单；null/undefined 才是「不修改」，所以这里必须显式发送。
        include_regexes: form.include,
        exclude_regexes: form.exclude,
        // 空数组 = 清空规则（混合库回到不刮削状态），同样必须显式发送。
        scrape_rules: scrapeRules,
      }
      saving.value = true
      const resp = editing.value
        ? await mediaUpdateLibrary(editing.value.id, payload)
        : await mediaCreateLibrary({ ...payload, path: form.path.trim() })
      saving.value = false
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t(editing.value ? "media.saved" : "media.created"))
      dialogVisible.value = false
      await load()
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
      if (!status || status.pending === 0) {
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
      logsLoading.value = true
      const resp = await mediaListScanLogs(row.id, 20)
      logsLoading.value = false
      logs.value = resp.code === 200 ? resp.data : []
    }

    async function onDelete(row: MediaLibrary) {
      const ok = await confirm({
        title: t("media.delete"),
        description: t("media.confirm_delete", { name: row.name }),
        danger: true,
        confirmText: t("media.delete"),
        cancelText: t("media.cancel"),
      })
      if (!ok) return
      const resp = await mediaDeleteLibrary(row.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("media.deleted"))
      await Promise.all([load(), loadTasks()])
    }

    return () => (
      <div class="ol-manage-page">
        {rootLibrary.value && <LibraryRootDraftDialog id={rootLibrary.value.id} name={rootLibrary.value.name} onClose={() => rootLibrary.value = undefined} />}
        {seriesLibrary.value && <SeriesFolderDialog id={seriesLibrary.value.id} root={seriesLibrary.value.path}
          name={seriesLibrary.value.name} onChanged={load} onClose={() => seriesLibrary.value = undefined} />}
        <UiCard shadow="never">
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("media.manage.title")}</h2>
            <div class="ol-manage-actions">
              <UiButton size="small" onClick={() => router.push("/@manage/media-items")}>
                <UiIcon style={{ marginRight: "4px" }}>
                  <Film />
                </UiIcon>
                {t("media.items.title")}
              </UiButton>
              <UiButton size="small" onClick={() => router.push("/@manage/media-review")}>
                <UiIcon style={{ marginRight: "4px" }}>
                  <Edit />
                </UiIcon>
                {t("media.review.title")}
              </UiButton>
              <UiButton size="small" onClick={() => router.push("/@manage/media-cleanup")}>
                <UiIcon style={{ marginRight: "4px" }}>
                  <Delete />
                </UiIcon>
                {t("media.cleanup.title")}
              </UiButton>
              <UiButton
                size="small"
                loading={loading.value}
                onClick={() => Promise.all([load(), loadTasks()])}
              >
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("global.refresh")}
              </UiButton>
              {user.isLogin && (
                <UiButton size="small" type="primary" onClick={openCreate}>
                  <UiIcon>
                    <Plus />
                  </UiIcon>
                  {t("media.new_library")}
                </UiButton>
              )}
            </div>
          </div>

          <UiAlert
            type="info"
            showIcon={true}
            closable={false}
            class="ol-manage-tip"
            title={t("media.manage.hint")}
          />

          {error.value && <UiAlert type="error" showIcon={true} title={error.value} closable={false} />}
          {!error.value && !loading.value && rows.value.length === 0 && (
            <UiAlert type="warning" showIcon={true} closable={false} title={t("media.no_libraries")} />
          )}

          <VexTable data={rows.value} size="small" style={{ width: "100%" }}>
            <VexColumn label={t("media.field_name")} minWidth={130}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  return <strong>{r.name}</strong>
                },
              }}
            </VexColumn>
            {user.isLogin && <VexColumn label={t("manage.sidemenu.settings")} width={315}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  return (
                    <div class="ol-manage-row-ops">
                      <UiButton size="small" onClick={() => router.push({ name: "manage-media-policy", query: { library: r.id } })}>{t("media.profile")}</UiButton>
                      <UiButton size="small" onClick={() => rootLibrary.value = r}>{t("media.manage.root_title")}</UiButton>
                      <UiButton size="small" disabled={taskOf(r)?.state === "running"} onClick={() => seriesLibrary.value = r}>{t("media.manage.series_folders")}</UiButton>
                    </div>
                  )
                },
              }}
            </VexColumn>}
            <VexColumn label={t("media.field_path")} minWidth={170} showOverflowTooltip={true}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  return <span class="ol-mono">{r.path}</span>
                },
              }}
            </VexColumn>
            <VexColumn label={t("media.field_type")} width={80}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  return <UiTag size="small">{t(`media.type_${libraryTypeKey(r.type)}`)}</UiTag>
                },
              }}
            </VexColumn>
            {/* 可见性紧跟类型：它和「这是电影库还是剧集库」是同一层的描述，
                而不是扫描状态那种运行时信息。公开用绿、私有用警示色 —— 私有库的
                后果是「游客完全看不到」，扫一眼表格就能确认分区对不对。 */}
            <VexColumn label={t("media.manage.col_visibility")} width={90}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  return r.private ? (
                    <UiTag size="small" type="warning">
                      {t("media.manage.visibility_private")}
                    </UiTag>
                  ) : (
                    <UiTag size="small" type="success">
                      {t("media.manage.visibility_public")}
                    </UiTag>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("media.manage.col_state")} minWidth={180}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  const task = taskOf(r)
                  const state = normalizeScanState(task?.state)
                  return (
                    <div class="ol-media-manage-state">
                      <UiTag size="small" type={scanTagType(task?.state)}>
                        {t(`media.manage.state_${state}`)}
                      </UiTag>
                      {state === "running" && (
                        <span class="ol-field-help" title={task?.current_path ?? ""}>
                          {task?.found ?? 0} …
                        </span>
                      )}
                      {state !== "running" && task && (task.added || task.updated || task.removed) > 0 && (
                        <span class="ol-field-help">{formatScanCounts(task)}</span>
                      )}
                      {task?.state === "failed" && task.error && (
                        <span class="ol-field-help" title={task.error}>
                          {task.error}
                        </span>
                      )}
                      {task?.state === "failed" && user.isLogin && (
                        <div class="ol-manage-row-ops">
                          <UiButton
                            size="small"
                            text={true}
                            type="primary"
                            onClick={() => router.push("/@manage/storages")}
                          >
                            {t("media.manage.view_storage")}
                          </UiButton>
                          <UiButton size="small" text={true} onClick={() => onScan(r)}>
                            {t("media.manage.rescan")}
                          </UiButton>
                        </div>
                      )}
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("media.manage.col_metadata")} minWidth={150}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  const s = scrapeOf(r)
                  if (!s) return <span class="ol-muted">-</span>
                  // 运行中只显示进度：此时 matched/pending 每次轮询都在变，
                  // 三个标签一起跳反而看不清是在推进还是卡住了。
                  if (s.running) {
                    return (
                      <div class="ol-media-scrape-progress">
                        <UiProgress percentage={scrapeProgress(s)} strokeWidth={6} showText={false} />
                        <span class="ol-field-help">
                          {scrapeProgress(s)}% ·{" "}
                          {t("media.manage.scrape_left", {
                            count: Math.max(s.batch_size - s.batch_done, 0),
                          })}
                        </span>
                      </div>
                    )
                  }
                  // 列宽有限（操作列已固定在右侧，中间的列仍要塞进约 900px 的可用宽度），
                  // 所以**不同时**展示三个计数：
                  //   - 还有待刮削 → 只关心「还剩多少」和「多少条要人工处理」
                  //   - 已刮完     → 这时才用 matched 表达「这个库齐了」
                  const showMatched = s.pending === 0 && s.matched > 0
                  const isEmpty = s.pending === 0 && s.matched === 0 && s.unmatched === 0
                  return (
                    <div class="ol-media-manage-state">
                      {showMatched && (
                        <UiTag size="small" type="success">
                          {t("media.manage.scrape_matched", { count: s.matched })}
                        </UiTag>
                      )}
                      {!showMatched && s.pending > 0 && (
                        <UiTag size="small" type="warning">
                          {t("media.manage.scrape_pending", { count: s.pending })}
                        </UiTag>
                      )}
                      {s.unmatched > 0 && (
                        <span title={t("media.manage.scrape_unmatched_hint")}>
                          <UiTag size="small" type="danger">
                            {t("media.manage.scrape_unmatched", { count: s.unmatched })}
                          </UiTag>
                        </span>
                      )}
                      {isEmpty && <span class="ol-muted">0</span>}
                      {/* failed 是「上一轮任务里 provider 报错」的条数，与 unmatched 不是一回事：
                          后者是 provider 正常响应但没匹配到。熔断中止后这里是唯一线索。 */}
                      {s.failed > 0 && (
                        <span class="ol-field-help" title={s.error ?? ""}>
                          {t("media.manage.scrape_failed", { count: s.failed })}
                        </span>
                      )}
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("media.last_scan")} width={120}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  return r.last_scan_at ? (
                    <span class="ol-field-help">{formatTime(r.last_scan_at)}</span>
                  ) : (
                    <span class="ol-muted">-</span>
                  )
                },
              }}
            </VexColumn>
            {/* 手机端只固定编辑和删除，给库名留出可见空间。 */}
            <VexColumn label={t("manage.sidemenu.tasks")} width={140} align="center" fixed={isPhone.value ? false : "right"}>
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  if (!user.isLogin) return <span class="ol-muted">-</span>
                  const running = taskOf(r)?.state === "running"
                  return (
                    <div class="ol-manage-row-ops">
                      {running ? (
                        <span title={t("media.manage.stop_scan")}>
                          <UiButton size="small" text={true} type="warning" onClick={() => onStop(r)}>
                            <UiIcon>
                              <VideoPause />
                            </UiIcon>
                          </UiButton>
                        </span>
                      ) : (
                        <span title={t("media.scan")}>
                          <UiButton size="small" text={true} type="primary" onClick={() => onScan(r)}>
                            <UiIcon>
                              <VideoPlay />
                            </UiIcon>
                          </UiButton>
                        </span>
                      )}
                      {/* 刮削中复用同一个按钮位：显示「取消」而不是置灰的刮削按钮 ——
                          批量刮削要跑好几分钟，没有停止入口时用户只能干等。 */}
                      {scrapeOf(r)?.running === true ? (
                        <span title={t("media.manage.scrape_cancel")}>
                          <UiButton size="small" text={true} type="warning" onClick={() => void onCancelScrape(r)}>
                            <UiIcon>
                              <Close />
                            </UiIcon>
                          </UiButton>
                        </span>
                      ) : (
                        <span title={scrapeTitle(r)}>
                          <UiButton
                            class="ol-manage-scrape"
                            size="small"
                            text={true}
                            type="primary"
                            disabled={scrapeDisabled(r)}
                            onClick={() => void onScrape(r)}
                          >
                            <UiIcon>
                              <MagicStick />
                            </UiIcon>
                          </UiButton>
                        </span>
                      )}
                      <span title={t("media.manage.logs")}>
                        <UiButton size="small" text={true} onClick={() => openLogs(r)}>
                          <UiIcon>
                            <List />
                          </UiIcon>
                        </UiButton>
                      </span>
                    </div>
                  )
                },
              }}
            </VexColumn>
            <VexColumn label={t("global.operations")} width={134} align="center" fixed="right">
              {{
                default: ({ row }) => {
                  const r = row as MediaLibrary
                  if (!user.isLogin) return <span class="ol-muted">-</span>
                  return (
                    <div class="ol-manage-row-ops">
                      <span title={t("global.edit")}>
                        <UiButton size="small" text={true} type="primary" onClick={() => openEdit(r)}>
                          <UiIcon>
                            <Edit />
                          </UiIcon>
                        </UiButton>
                      </span>
                      <span title={t("media.delete")}>
                        <UiButton size="small" variant="destructive" plain={true} onClick={() => onDelete(r)}>
                          {t("media.delete")}
                        </UiButton>
                      </span>
                    </div>
                  )
                },
              }}
            </VexColumn>
          </VexTable>
        </UiCard>

        {/* 建/编对话框：编辑时后端不允许改 path（UpdateMediaLibraryReq 没有该字段），输入框置灰 */}
        <UiDialog
          open={dialogVisible.value}
          onOpenChange={(open: boolean) => (dialogVisible.value = open)}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "560px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {t(editing.value ? "media.manage.edit_title" : "media.manage.create_title")}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <UiForm labelWidth="160px">
                  <UiFormField label={t("media.field_name")} required={true}>
                    <UiInput
                      modelValue={form.name}
                      placeholder={t("media.field_name_placeholder")}
                      data-autofocus=""
                      onUpdate:modelValue={(v: string) => (form.name = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("media.field_path")}
                    required={!editing.value}
                    description={t(editing.value ? "media.manage.edit_path_locked" : "media.field_path_hint")}
                  >
                    <UiInput
                      modelValue={form.path}
                      disabled={!!editing.value}
                      placeholder="/media/movies"
                      onUpdate:modelValue={(v: string) => (form.path = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("media.field_type")}>
                    <UiSelect modelValue={form.type} onUpdate:modelValue={(v: number) => (form.type = v)}>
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
                                modelValue={rule.enabled !== false}
                                onUpdate:modelValue={(v: boolean | string | number) => updateScrapeRule(idx, { enabled: !!v })}
                              />
                              <UiInput
                                modelValue={rule.name ?? ""}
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
                                modelValue={rule.match}
                                style={{ width: "112px", flexShrink: "0" }}
                                onUpdate:modelValue={(v: string) => updateScrapeRule(idx, { match: v as MixedScrapeRule["match"] })}
                              >
                                <UiSelectOption label={t("media.manage.scrape_rule_match_prefix")} value="prefix" />
                                <UiSelectOption label={t("media.manage.scrape_rule_match_contains")} value="contains" />
                                <UiSelectOption label={t("media.manage.scrape_rule_match_regex")} value="regex" />
                              </UiSelect>
                              <UiInput
                                modelValue={rule.pattern}
                                placeholder={t("media.manage.scrape_rule_pattern")}
                                style={{ flex: "1", minWidth: "160px" }}
                                onUpdate:modelValue={(v: string) => updateScrapeRule(idx, { pattern: v })}
                              />
                              <UiSelect
                                modelValue={rule.provider}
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
                                modelValue={rule.media_type || ""}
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
                        modelValue={form.autoScan}
                        onUpdate:modelValue={(v: boolean | string | number) => (form.autoScan = !!v)}
                      />
                      <span class="ol-field-help">{t("media.manage.field_auto_scan_hint")}</span>
                    </div>
                  </UiFormField>
                  <UiFormField label={t("media.manage.field_private")}>
                    <div class="ol-field-col">
                      <UiSwitch
                        modelValue={form.isPrivate}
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
                      modelValue={form.language}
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
                      modelValue={form.include}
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
                      modelValue={form.exclude}
                      placeholder={"^/Sample/\n\\.trailer\\.mp4$"}
                      onUpdate:modelValue={(v: string) => (form.exclude = v)}
                    />
                  </UiFormField>
                </UiForm>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("media.cancel")}</UiButton>
                </UiDialogClose>
                <UiButton
                  variant="default"
                  loading={saving.value}
                  onClick={onSave}
                >
                  {t(editing.value ? "global.save" : "media.create")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>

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
                  <VexTable data={logs.value} size="small" style={{ width: "100%" }} v-loading={logsLoading.value}>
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
                          return <span class="ol-mono">{scanLogSummary(r)}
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
