import { computed, defineComponent, onMounted, ref, watch } from "vue"
import { useRoute } from "vue-router"
import { UiEmpty, UiSelect, UiSelectOption } from "~/ui"
import {
  mediaListLibraries,
  mediaStats,
  type MediaFacetCount,
  type MediaLibrary,
  type MediaStats,
} from "~/api/media"
import { hoursOf, percentOf, topBuckets } from "~/utils/mediaCatalog"
import { humanSize } from "~/utils/format"
import { t } from "~/i18n"

/**
 * 库统计 —— `/media/stats`。
 *
 * 与 `/media/taste` 的区别：这一页只有**库的客观统计**（数量 / 体积 / 时长 /
 * 年份与题材分布 / 评分分布），按可见库过滤，所有用户看到的同一库数字相同；
 * 收藏数、看过数、口味加权属于个人画像，留在口味页。
 *
 * 之前这些数字只嵌在口味页顶部，想回答「这个库一共多大」得先登录再往下滚。
 * 独立成页后，统计既能从二级导航直达，也能直接带 `?library_id=` 深链。
 */

/** 条形图最多展示的桶数：再多就成噪音，纵向空间也不够。 */
const TOP_N = 12

export default defineComponent({
  name: "MediaStatsPage",
  setup() {
    const route = useRoute()
    const libraries = ref<MediaLibrary[]>([])
    // 支持 `?library_id=` 深链：从媒体库管理页跳过来时直接落在该库。
    const fromQuery = Number(route.query.library_id)
    const libraryId = ref(Number.isFinite(fromQuery) && fromQuery > 0 ? fromQuery : 0)
    const stats = ref<MediaStats | null>(null)
    const loading = ref(true)

    async function loadLibraries() {
      const resp = await mediaListLibraries()
      if (resp.code === 200) libraries.value = resp.data ?? []
    }

    async function loadStats() {
      loading.value = true
      try {
        const resp = await mediaStats(libraryId.value || undefined)
        stats.value = resp.code === 200 ? resp.data : null
      } finally {
        loading.value = false
      }
    }

    onMounted(() => {
      void loadLibraries()
      void loadStats()
    })
    watch(libraryId, () => void loadStats())

    const genres = computed(() => topBuckets(stats.value?.by_genre ?? [], TOP_N))
    const years = computed(() => topBuckets(stats.value?.by_year ?? [], TOP_N))
    const ratings = computed(() => stats.value?.ratings ?? [])
    const maxOf = (buckets: MediaFacetCount[]) => Math.max(1, ...buckets.map((b) => b.count))

    /** 已看比例：条目数为 0 时给 0，避免除零后出现 NaN 宽度。 */
    const watchedRatio = computed(() =>
      percentOf(stats.value?.watched_count ?? 0, stats.value?.item_count ?? 0),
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
      const overview = stats.value
      return (
        <div class="ol-media">
          <div class="ol-media-toolbar">
            <div class="ol-media-title-row">
              <span class="ol-media-page-title">{t("media.tab_stats")}</span>
              <span class="ol-media-page-sub">
                {t("media.item_count", { count: overview?.item_count ?? 0 })}
              </span>
            </div>
            <div class="ol-media-tools">
              <UiSelect
                modelValue={libraryId.value}
                size="xs"
                style={{ width: "160px" }}
                onUpdate:modelValue={(value: number) => (libraryId.value = Number(value))}
              >
                <UiSelectOption label={t("media.all_libraries")} value={0} />
                {libraries.value.map((library) => (
                  <UiSelectOption key={library.id} label={library.name} value={library.id} />
                ))}
              </UiSelect>
            </div>
          </div>

          {!overview && !loading.value ? (
            <UiEmpty description={t("media.no_items")} />
          ) : (
            <>
              <div class="ol-media-stat-cards">
                <div class="ol-media-stat-card">
                  <span class="ol-media-stat-value">{overview?.library_count ?? 0}</span>
                  <span class="ol-media-stat-label">{t("media.stat_libraries")}</span>
                </div>
                <div class="ol-media-stat-card">
                  <span class="ol-media-stat-value">{overview?.item_count ?? 0}</span>
                  <span class="ol-media-stat-label">{t("media.stat_items")}</span>
                </div>
                <div class="ol-media-stat-card">
                  <span class="ol-media-stat-value">{overview?.file_count ?? 0}</span>
                  <span class="ol-media-stat-label">{t("media.stat_files")}</span>
                </div>
                <div class="ol-media-stat-card">
                  <span class="ol-media-stat-value">{humanSize(overview?.total_bytes ?? 0)}</span>
                  <span class="ol-media-stat-label">{t("media.stat_size")}</span>
                </div>
                <div class="ol-media-stat-card">
                  <span class="ol-media-stat-value">
                    {t("media.hours_value", {
                      hours: hoursOf(overview?.total_duration_seconds ?? 0),
                    })}
                  </span>
                  <span class="ol-media-stat-label">{t("media.stat_duration")}</span>
                </div>
                <div class="ol-media-stat-card">
                  <span class="ol-media-stat-value">{watchedRatio.value}%</span>
                  <span class="ol-media-stat-label">{t("media.stat_watched_ratio")}</span>
                </div>
              </div>

              <div class="ol-media-two-col">
                <div class="ol-media-panel">
                  <div class="ol-media-section-title">{t("media.stat_by_genre")}</div>
                  {genres.value.length === 0 ? (
                    <div class="ol-dialog-hint">{t("media.no_items")}</div>
                  ) : (
                    genres.value.map((bucket) =>
                      renderBar(bucket.value, bucket.count, maxOf(genres.value)),
                    )
                  )}
                </div>
                <div class="ol-media-panel">
                  <div class="ol-media-section-title">{t("media.stat_by_year")}</div>
                  {years.value.length === 0 ? (
                    <div class="ol-dialog-hint">{t("media.no_items")}</div>
                  ) : (
                    years.value.map((bucket) =>
                      renderBar(bucket.value, bucket.count, maxOf(years.value)),
                    )
                  )}
                </div>
                <div class="ol-media-panel">
                  <div class="ol-media-section-title">{t("media.stat_ratings")}</div>
                  {ratings.value.length === 0 ? (
                    <div class="ol-dialog-hint">{t("media.no_ratings")}</div>
                  ) : (
                    <div class="ol-media-bar-list">
                      {ratings.value.map((bucket) => (
                        <div key={bucket.label} class="ol-media-bar-row">
                          <span class="ol-media-bar-label">★ {bucket.label}</span>
                          <div class="ol-media-bar-track">
                            <div
                              class="ol-media-bar-fill"
                              style={{
                                width: `${percentOf(
                                  bucket.count,
                                  Math.max(1, ...ratings.value.map((b) => b.count)),
                                )}%`,
                              }}
                            />
                          </div>
                          <span class="ol-media-bar-value">{bucket.count}</span>
                        </div>
                      ))}
                    </div>
                  )}
                </div>
              </div>
            </>
          )}
        </div>
      )
    }
  },
})
