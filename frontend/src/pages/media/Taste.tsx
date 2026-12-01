import { computed, defineComponent, onMounted, ref, watch } from "vue"
import { useRouter } from "vue-router"
import { UiButton, UiIcon, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { ArrowLeft } from "~/ui/icons"
import {
  mediaTaste,
  mediaWatchHistory,
  mediaWatchStats,
  type MediaFacetCount,
  type TasteProfile,
  type WatchHistoryEntry,
  type WatchStats,
} from "~/api/media"
import { hoursOf, nameInitial, percentOf, topBuckets } from "~/utils/mediaCatalog"
import { t } from "~/i18n"

/**
 * 口味画像 —— `/media/taste`。
 *
 * 只回答「**我**爱看什么」：`GET /media/taste` 给收藏 / 看过 / 评分加权的偏好画像，
 * `GET /media/watch/*` 给真实播放会话（最近观看与逐日时长）。
 *
 * 库的客观统计（数量 / 体积 / 时长 / 年份与题材分布）不在这里 —— 那是一份库的体检报告，
 * 与个人无关，已独立成管理台的「统计」页（`/@manage/stats`）。
 *
 * 个人口味支持**时间窗口**（`days`）：那是"最近三个月我的口味"与"这些年我的口味"
 * 之间的差别，同一套指标、不同口径，所以是同一个接口的一个参数，不是两份数据。
 */

/** 条形图最多展示的桶数：再多就成噪音，且纵向空间不够。 */
const TOP_N = 12

/**
 * 时间范围选项（天）。`0` = 不限。
 *
 * 精度的实际含义是「最近 N 天内有过观看会话」；没有会话的旧数据退回状态行时间。
 * 精确到天的自定义输入意义不大，给几个常见档位反而更好选。
 */
const WINDOW_OPTIONS = [0, 7, 30, 90] as const

export default defineComponent({
  name: "MediaTaste",
  setup() {
    const router = useRouter()

    /** 口味窗口天数（0 = 不限）。 */
    const tasteDays = ref(0)
    const taste = ref<TasteProfile | null>(null)
    /** 观看历史与逐日时长来自**会话表**（真实播放事件），与上面的偏好统计不同源。 */
    const watchHistory = ref<WatchHistoryEntry[]>([])
    const watchStats = ref<WatchStats | null>(null)

    async function loadTaste() {
      const resp = await mediaTaste(tasteDays.value || undefined)
      taste.value = resp.code === 200 ? resp.data : null
    }

    /** 观看历史/时长与口味共用同一个时间范围（同一页上的两个下拉会让人以为它们是两套筛选）。 */
    async function loadWatch() {
      // 注意传的是数字而不是 `x || undefined`：0 在这里是「不限」，转成 undefined 会被后端按默认 30 天处理
      const days = tasteDays.value
      const [historyResp, statsResp] = await Promise.all([
        mediaWatchHistory(days, TOP_N),
        mediaWatchStats(days),
      ])
      watchHistory.value = historyResp.code === 200 ? (historyResp.data ?? []) : []
      watchStats.value = statsResp.code === 200 ? statsResp.data : null
    }

    onMounted(() => {
      void loadTaste()
      void loadWatch()
    })
    watch(tasteDays, () => {
      void loadTaste()
      void loadWatch()
    })

    /**
     * 窗口为空与"从没评过"要分开说：前者的正确动作是"换个范围"，
     * 后者才是"去收藏/评分"。用同一句文案会把用户指向错误的方向。
     */
    const emptyTasteHint = computed(() =>
      tasteDays.value > 0 ? t("media.taste_window_empty") : t("media.no_taste_data"),
    )

    /** 条形图的相对宽度以最大桶为 100%，否则小数据量的条形全都贴地看不见。 */
    const maxOf = (buckets: MediaFacetCount[]) => Math.max(1, ...buckets.map((b) => b.count))

    const tasteGenres = computed(() => topBuckets(
      (taste.value?.genres ?? []).map((genre) => ({ value: genre.genre, count: genre.weight })),
      TOP_N,
    ))
    const tastePersons = computed(() => (taste.value?.persons ?? []).slice(0, TOP_N))

    /**
     * 每日观看时长只画**有数据的日子**：30 天里 20 天没看，画 20 根零高柱子只是噪音。
     * 分钟数取整后至少给 1 —— 看了 20 秒显示成 0 分钟会让人觉得没记上。
     */
    const watchDays = computed(() =>
      (watchStats.value?.days ?? [])
        .filter((day) => day.seconds > 0)
        .slice(-TOP_N)
        .map((day) => ({
          label: day.date.slice(5),
          minutes: Math.max(1, Math.round(day.seconds / 60)),
        })),
    )
    const watchTotalMinutes = computed(() =>
      Math.round((watchStats.value?.total_seconds ?? 0) / 60),
    )
    const minutesOf = (seconds: number) => Math.max(1, Math.round(seconds / 60))

    const hasTaste = computed(
      () =>
        (taste.value?.favoriteCount ?? 0) > 0 ||
        (taste.value?.watchedCount ?? 0) > 0 ||
        (taste.value?.genres.length ?? 0) > 0,
    )

    function renderBar(value: string, count: number, max: number) {
      return (
        <div key={value} class="ol-media-bar-row">
          <span class="ol-media-bar-label" title={value}>
            {value}
          </span>
          <div class="ol-media-bar-track">
            <div class="ol-media-bar-fill" style={{ width: `${percentOf(count, max)}%` }} />
          </div>
          <span class="ol-media-bar-value">{count}</span>
        </div>
      )
    }

    return () => {
      return (
        <div class="ol-media">
          <div class="ol-media-toolbar">
            <div class="ol-media-title-row">
              <UiButton size="small" text={true} onClick={() => router.push({ name: "media-library" })}>
                <UiIcon style={{ marginRight: "4px" }}>
                  <ArrowLeft />
                </UiIcon>
                {t("media.back_to_library")}
              </UiButton>
              <span class="ol-media-page-title">{t("media.tab_taste")}</span>
            </div>
            <div class="ol-media-tools">
              <UiSelect
                modelValue={tasteDays.value}
                size="xs"
                style={{ width: "130px" }}
                placeholder={t("media.taste_window")}
                onUpdate:modelValue={(value: number) => (tasteDays.value = Number(value))}
              >
                {WINDOW_OPTIONS.map((days) => (
                  <UiSelectOption
                    key={days}
                    value={days}
                    label={days === 0
                      ? t("media.taste_window_all")
                      : t("media.taste_window_days", { days })}
                  />
                ))}
              </UiSelect>
            </div>
          </div>

          <div class="ol-media-two-col">
                <div class="ol-media-panel">
                  <div class="ol-media-section-title">{t("media.genre_weights")}</div>
                  {!hasTaste.value ? (
                    <div class="ol-dialog-hint">{emptyTasteHint.value}</div>
                  ) : (
                    <>
                      <div class="ol-media-taste-summary">
                        <UiTag size="small" type="warning">
                          {t("media.favorite_count")}: {taste.value?.favoriteCount ?? 0}
                        </UiTag>
                        <UiTag size="small" type="success">
                          {t("media.watched_count")}: {taste.value?.watchedCount ?? 0}
                        </UiTag>
                        <UiTag size="small" type="info">
                          {t("media.hours_value", {
                            hours: hoursOf(taste.value?.totalWatchSeconds ?? 0),
                          })}
                        </UiTag>
                      </div>
                      {tasteGenres.value.length === 0 ? (
                        <div class="ol-dialog-hint">{emptyTasteHint.value}</div>
                      ) : (
                        tasteGenres.value.map((bucket) =>
                          renderBar(bucket.value, bucket.count, maxOf(tasteGenres.value)),
                        )
                      )}
                      {tastePersons.value.length > 0 ? (
                        <>
                          <div class="ol-media-section-title" style={{ marginTop: "12px" }}>
                            {t("media.person_weights")}
                          </div>
                          <div class="ol-media-person-chips">
                            {tastePersons.value.map((person) => (
                              <span
                                key={person.personId}
                                class="ol-media-chip"
                                onClick={() =>
                                  router.push({ name: "media-person", params: { id: person.personId } })
                                }
                              >
                                <span class="ol-media-chip-avatar">{nameInitial(person.name)}</span>
                                {person.name}
                                <span class="ol-media-chip-count">{person.weight}</span>
                              </span>
                            ))}
                          </div>
                        </>
                      ) : null}
                    </>
                  )}
                </div>

                {/* 以下两块来自会话表（真实播放事件），不是状态行的聚合 —— 见 §43 */}
                <div class="ol-media-panel">
                  <div class="ol-media-section-title">{t("media.recent_watches")}</div>
                  {watchHistory.value.length === 0 ? (
                    <div class="ol-dialog-hint">{t("media.no_watch_history")}</div>
                  ) : (
                    <div class="ol-media-watch-list">
                      {watchHistory.value.map((entry) => (
                        <div
                          key={entry.item_id}
                          class="ol-media-watch-row"
                          onClick={() =>
                            router.push({ name: "media-item", params: { id: entry.item_id } })
                          }
                        >
                          <span class="ol-media-watch-title" title={entry.title}>
                            {entry.title}
                          </span>
                          <span class="ol-media-watch-meta">
                            {t("media.minutes_value", { minutes: minutesOf(entry.watched_seconds) })}
                          </span>
                          {entry.completed ? (
                            <span class="ol-media-queue-badge is-watched">
                              {t("media.watched_count")}
                            </span>
                          ) : null}
                        </div>
                      ))}
                    </div>
                  )}
                </div>

                <div class="ol-media-panel">
                  <div class="ol-media-section-title">
                    {t("media.daily_watch_time")}
                    {watchTotalMinutes.value > 0
                      ? ` · ${t("media.minutes_value", { minutes: watchTotalMinutes.value })}`
                      : ""}
                  </div>
                  {watchDays.value.length === 0 ? (
                    <div class="ol-dialog-hint">{t("media.no_watch_history")}</div>
                  ) : (
                    watchDays.value.map((day) =>
                      renderBar(
                        day.label,
                        day.minutes,
                        Math.max(1, ...watchDays.value.map((entry) => entry.minutes)),
                      ),
                    )
                  )}
                </div>
              </div>
        </div>
      )
    }
  },
})
