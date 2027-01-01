import { getToken, http } from "~/api/client"
import { computed, defineComponent, onBeforeUnmount, onMounted, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiEmpty, UiIcon, UiInput, UiSelect, UiSelectOption } from "~/ui"
import { Lock, Search, VideoCamera } from "~/ui/icons"
import {
  mediaBatchStates,
  mediaFacets,
  mediaListItems,
  mediaListLibraries,
  mediaUpdateState,
  type MediaFacets,
  type MediaItem,
  type MediaItemQuery,
  type MediaLibrary,
  type UserMediaState,
} from "~/api/media"
import MediaGrid from "~/components/MediaGrid"
import LibraryReadOnlySources from "~/pages/media/LibraryReadOnlySources"
import LibraryStandaloneMetadata from "~/pages/media/LibraryStandaloneMetadata"
import { useScrollMemory } from "~/composables/useScrollMemory"
import { useUserStore } from "~/stores/user"
import { t } from "~/i18n"

/**
 * 媒体库浏览页（M4 第一片）。
 *
 * 数据面很薄：库列表 + 条目分页查询（筛选/排序/搜索）。
 * 库的管理（建/删/扫描）在管理台，这里只做**看**。
 *
 * **媒体首页（推荐聚合）是另一个界面**（`pages/media/Home.tsx`，`/media`）：
 * 继续观看 / 最近入库 / 最近收藏都在那边，这一页只负责「按库、题材、年份、评分找条目」。
 * 本页在 `/media/library`；栏目导航在外壳（`layouts/MediaLayout`）里，见
 * docs/unified-media-product-plan.md 第 48 节。
 *
 * **游客也能进这一页**（只读端点匿名开放）。凡是「按用户」的东西
 * （收藏星标、「播放列表/口味」入口）只在登录时渲染 —— 否则游客会连发几个 401，
 * 被全局 401 处理踢回登录页。
 *
 * 海报一律走 `/api/media/items/{id}/image` 专用端点 ——
 * 一页 30 张图逐条 fs/get 取签名不可接受，见 `api/media.ts` 里的注释。
 */

const PAGE_SIZE = 30

/** 排序键直接复用 API 查询类型，避免两处联合类型漂移（后端新增排序键时只改 api/media.ts）。 */
type MediaSort = NonNullable<MediaItemQuery["sort"]>

/**
 * 个人状态筛选（value 对应后端 `state` 参数；空串 = 不筛）。
 *
 * 媒体首页的「继续观看 / 最近收藏」段用「查看全部 →」带 `?state=in-progress|favorite`
 * 跳到这里，所以本页必须认这两个值 —— 否则点进来看到的是未筛选的全量列表。
 */
const STATES: { value: string; labelKey: string }[] = [
  { value: "", labelKey: "media.filter_all" },
  { value: "favorite", labelKey: "media.favorite" },
  { value: "in-progress", labelKey: "media.continue_watching" },
  { value: "later", labelKey: "media.tab_later" },
  { value: "fresh", labelKey: "media.tab_unseen" },
  { value: "played", labelKey: "media.mark_watched_done" },
  { value: "flagged", labelKey: "media.tab_flagged" },
]

const cardFields = [
  ["year", "media.filter_year"], ["code", "media.card_code"], ["rating", "media.rating"],
  ["progress", "media.state_progress"], ["status", "media.card_status"],
] as const

/** 评分下限选项；URL 中的非法值退回 0。 */
const RATINGS = [0, 6, 7, 8, 9] as const

/** URL query 可能是 string 或 string[]；筛选参数只接受第一个值。 */
function queryText(value: unknown): string {
  if (Array.isArray(value)) return String(value[0] ?? "")
  return value == null ? "" : String(value)
}

/** 逗号分隔的多选值：去空白/空项/重复项，避免把任意重复参数传给后端。 */
function parseStringList(value: unknown): string[] {
  return [...new Set(queryText(value).split(",").map((item) => item.trim()).filter(Boolean))]
}

/** 年份只接受正整数；评分只接受下拉框提供的阈值。 */
function parseYearList(value: unknown): number[] {
  return [
    ...new Set(
      parseStringList(value)
        .map(Number)
        .filter((year) => Number.isInteger(year) && year >= 1000 && year <= 9999),
    ),
  ]
}

/** 排序选项（value 对应后端 sort 参数）。 */
const SORTS: { value: MediaSort; labelKey: string; desc: boolean }[] = [
  { value: "created", labelKey: "media.sort_added", desc: true },
  // 按当前用户收藏时间倒序：与首页「最近收藏」同序（未收藏的不参与，筛选收藏时才有意义）
  { value: "favorited", labelKey: "media.sort_favorited", desc: true },
  { value: "rating", labelKey: "media.sort_rating", desc: true },
  { value: "year", labelKey: "media.sort_year", desc: true },
  { value: "title", labelKey: "media.sort_title", desc: false },
]

export default defineComponent({
  name: "MediaPage",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()

    /** 收藏这类「按用户」的能力只在登录后才有（游客没有个人状态）。 */
    const canPersonalize = computed(() => user.isLogin)

    const libraries = ref<MediaLibrary[]>([])
    // Only authorize the new independent panel from a library list loaded
    // in this exact account epoch; do not change the legacy list lifecycle.
    const standaloneAccountEpoch = ref(0)
    const standaloneLibraryEpoch = ref<number|null>(null)
    watch(getToken,()=>{standaloneAccountEpoch.value++;standaloneLibraryEpoch.value=null},{flush:"sync"})
    const libraryId = ref(0) // 0 = 全部库
    /** 关键词可来自 URL（全局搜索页的「查看全部」带着 `?keyword=` 跳进来）。 */
    const field = ref("")
    const fieldValue = ref("")
    const filters = ref<Record<string, string>>({})
    try {
      const saved = JSON.parse(queryText(route.query.filters) || "{}")
      filters.value = Object.fromEntries(Object.entries(saved).filter((pair): pair is [string, string] =>
        /^[a-z][a-z0-9_]{0,47}$/.test(pair[0]) && typeof pair[1] === "string" && !!pair[1].trim()).slice(0, 16))
    } catch { /* Ignore malformed shared URLs. */ }
    const legacyKey = queryText(route.query.field)
    const legacyValue = queryText(route.query.field_value)
    if (/^[a-z][a-z0-9_]{0,47}$/.test(legacyKey) && legacyValue && Object.keys(filters.value).length < 16)
      filters.value[legacyKey] = legacyValue
    function clearField(key: string) {
      delete filters.value[key]
      page.value = 1
      syncQuery()
      void loadItems()
    }
    const online = ref(false)
    const fromYear = ref<number>()
    type Draft = {yearFrom?:number; ratingMin?:number; state?:string; genre?:string}
    const draft = ref<Draft>()
    async function suggestFilter() {
      const query = window.prompt("仅发送本次输入到管理员配置的在线服务，请勿填写隐私、路径或密钥")
      if (!query?.trim()) return
      const response = await http.post<Draft>("/media/ai/suggest",{query})
      if (response.code !== 200 || !response.data) return window.alert("建议不可用，可继续手工筛选")
      draft.value = response.data
    }
    function confirmDraft() {
      const d = draft.value
      if (!d) return
      fromYear.value = d.yearFrom || undefined
      ratingMin.value = d.ratingMin || 0
      state.value = d.state || ""
      genres.value = d.genre ? [d.genre] : []
      years.value = []
      draft.value = undefined
    }
    const keyword = ref(queryText(route.query.keyword))
    /** 初始排序/状态可来自 URL（媒体首页「查看全部」预置筛选），非法值一律退回默认。 */
    const urlState = queryText(route.query.state)
    const state = ref(STATES.some((item) => item.value === urlState) ? urlState : "")
    const urlSort = queryText(route.query.sort)
    // 收藏筛选的默认排序是「按收藏时间」，与首页「最近收藏」同序；URL 显式给了 sort 则以 URL 为准
    const sort = ref<MediaSort>(
      SORTS.some((item) => item.value === urlSort)
        ? (urlSort as MediaSort)
        : state.value === "favorite"
          ? "favorited"
          : "created",
    )
    const urlDesc = queryText(route.query.desc)
    const defaultDesc = computed(() => SORTS.find(row => row.value === sort.value)?.desc ?? true)
    const descending = ref(urlDesc === "true" || (urlDesc !== "false" && defaultDesc.value))
    const page = ref(Math.max(1, Math.trunc(Number(queryText(route.query.page))) || 1))
    const firstPage = ref(page.value)
    const modes = ["grid", "compact", "list"]
    const savedMode = localStorage.getItem("media.library.view") || ""
    const view = ref(modes.includes(savedMode) ? savedMode : "grid")
    const itemPages = new Map<number, number>()
    const cardWidth = ref(Number(localStorage.getItem("media.card.width")) || 0)
    const hiddenFields = ref(localStorage.getItem("media.card.hidden")?.split(",").filter(Boolean) ?? [])
    function toggleField(key: string) {
      hiddenFields.value = hiddenFields.value.includes(key)
        ? hiddenFields.value.filter(field => field !== key) : [...hiddenFields.value, key]
      localStorage.setItem("media.card.hidden", hiddenFields.value.join(","))
    }
    const fieldSort = ref(queryText(route.query.fieldSort))
    const custom = ref<{ key: string; label: string; type: string; sortable: boolean; filterable: boolean }[]>([])
    watch(libraryId, async id => {
      custom.value = []
      if (!id) return
      const result = await http.get<typeof custom.value>("/media/libraries/" + id + "/filters")
      if (id === libraryId.value && result.code === 200) custom.value = result.data ?? []
    })
    const items = ref<MediaItem[]>([])
    const total = ref(0)
    const loading = ref(false)
    /** 筛选条数据源（题材/年份聚合，只取可见库）。 */
    const facets = ref<MediaFacets | null>(null)
    /** 当前筛选（多选，OR 语义）：空数组表示不筛。与后端 `genres` / `years` 参数对应。 */
    const genres = ref<string[]>(parseStringList(route.query.genres))
    const years = ref<number[]>(parseYearList(route.query.years))
    const urlRating = Number(queryText(route.query.rating_min))
    const ratingMin = ref(RATINGS.includes(urlRating as (typeof RATINGS)[number]) ? urlRating : 0)
    const filtersExpanded = ref(ratingMin.value > 0)
    /** 首次恢复 URL 中的库时，跳过一次切库清理与重复加载。 */
    let skipInitialLibraryWatch = false
    /** 收藏态缓存：网格卡片上直接点星切换，不用进详情页。 */
    const favorites = ref<Set<number>>(new Set())
    /** 已看秒数（用于「继续观看」卡片左下角的提示）。 */
    const durationMap = ref<Record<number, number>>({})
    const progressMap = ref<Record<number, number>>({})

    // 批量/选中刮削已迁到管理台 `/@manage/media-items`。客户访问界面只做浏览与播放：
    // 之前的「选择模式」勾选条、批次轮询进度都随之下线，接口与组件仍然保留在 api 层。

    /** URL 记住当前库与筛选，刷新/返回不掉状态（排序/状态也回写，便于分享当前视图）。 */
    const catalogQuery = () => ({
          library: libraryId.value ? String(libraryId.value) : undefined,
          state: state.value || undefined,
          sort: sort.value === "created" && state.value !== "favorite" ? undefined : sort.value,
          desc: descending.value === defaultDesc.value ? undefined : String(descending.value),
          fieldSort: fieldSort.value || undefined,
          field: undefined, field_value: undefined,
          filters: fromYear.value || Object.keys(filters.value).length ? JSON.stringify(filters.value) : undefined,
          keyword: keyword.value.trim() || undefined,
          genres: genres.value.length > 0 ? genres.value.join(",") : undefined,
          years: years.value.length > 0 ? years.value.join(",") : undefined,
          rating_min: ratingMin.value > 0 ? String(ratingMin.value) : undefined,
    })
    const syncQuery = (number = page.value) => router.replace({
      path: route.path,
      query: { ...route.query, ...catalogQuery(), page: number > 1 ? String(number) : undefined },
    })

    const presetKey = computed(() => "media.library.presets." + libraryId.value)
    const presetName = ref("")
    const presets = ref<{ name: string; search: string }[]>([])
    const storageError = ref(false)
    watch([presetKey, canPersonalize], () => {
      presets.value = []
      presetName.value = ""
      storageError.value = false
      if (!canPersonalize.value) return
      try {
        const rows = JSON.parse(localStorage.getItem(presetKey.value) || "[]")
        if (Array.isArray(rows)) presets.value = rows.filter(row =>
          typeof row?.name === "string" && typeof row.search === "string" &&
          (new URLSearchParams(row.search).get("library") || "0") === String(libraryId.value))
      } catch { storageError.value = true }
    }, { immediate: true })

    function storePresets(rows: typeof presets.value) {
      try {
        localStorage.setItem(presetKey.value, JSON.stringify(rows))
        presets.value = rows
        presetName.value = ""
        storageError.value = false
      } catch { storageError.value = true }
    }

    function savePreset() {
      const name = presetName.value.trim()
      if (!name || presets.value.some(row => row.name === name)) return
      const params = new URLSearchParams()
      for (const [key, value] of Object.entries(catalogQuery())) {
        if (value !== undefined) params.set(key, value)
      }
      storePresets([...presets.value, { name, search: params.toString() }])
    }

    async function loadLibraries() {
      const scope = standaloneAccountEpoch.value
      const resp = await mediaListLibraries()
      standaloneLibraryEpoch.value = resp.code===200&&getToken()&&scope===standaloneAccountEpoch.value?scope:null
      if (resp.code === 200) libraries.value = resp.data ?? []
      const fromUrl = Number(queryText(route.query.library) || 0)
      const nextLibrary = libraries.value.some((lib) => lib.id === fromUrl) ? fromUrl : 0
      if (nextLibrary !== libraryId.value) {
        skipInitialLibraryWatch = true
        libraryId.value = nextLibrary
      }
      void loadFacets()
      void loadItems()
    }

    /** 滚动位置记忆桶：筛选条件快照（不含页码/滚动偏移）。 */
    const scrollBucket = ref("")
    const loadingMore = ref(false)
    const sentinelEl = ref<HTMLElement | null>(null)
    let sentinelObserver: IntersectionObserver | null = null

    function buildQuery(pageNumber: number): MediaItemQuery {
      return {
        library_id: libraryId.value || undefined,
        page: pageNumber,
        year_from: fromYear.value,
        per_page: PAGE_SIZE,
        fieldSort: fieldSort.value.replace(/^-/, "") || undefined,
        fieldDescending: fieldSort.value.startsWith("-"),
        filters: fromYear.value || Object.keys(filters.value).length ? { ...filters.value } : undefined,
        keyword: keyword.value.trim() || undefined,
        sort: sort.value,
        desc: descending.value,
        genres: genres.value.length > 0 ? genres.value.join(",") : undefined,
        years: years.value.length > 0 ? years.value.join(",") : undefined,
        rating_min: ratingMin.value || undefined,
        state: state.value || undefined,
      }
    }

    let requestId = 0
    async function loadItems() {
      const current = ++requestId
      loading.value = true
      firstPage.value = page.value
      favorites.value = new Set()
      durationMap.value = {}
      progressMap.value = {}
      // 每次重置加载前记下筛选桶，返回本页时按同一桶恢复滚动位置
      scrollBucket.value = JSON.stringify({
        library: libraryId.value,
        state: state.value,
        sort: sort.value,
        desc: descending.value,
        fieldSort: fieldSort.value,
        field: field.value.trim(),
        keyword: keyword.value.trim(),
        genres: genres.value,
        years: years.value,
        rating: ratingMin.value,
        filters: filters.value,
      })
      try {
        const resp = await mediaListItems(buildQuery(page.value))
        if (current !== requestId) return
        itemPages.clear()
        if (resp.code === 200) {
          items.value = resp.data?.content ?? []
          for (const item of items.value) itemPages.set(item.id, page.value)
          total.value = resp.data?.total ?? 0
        } else {
          items.value = []
          total.value = 0
        }
        await loadFavoriteStates(current, items.value)
      } finally {
        if (current === requestId) loading.value = false
      }
    }

    const hasMore = computed(() => page.value * PAGE_SIZE < total.value)

    /** 懒加载下一页：把新页追加到当前网格末尾，不打断已渲染的卡片。 */
    async function loadMore(previous = false) {
      if (loading.value || loadingMore.value || (previous ? firstPage.value <= 1 : !hasMore.value)) return
      const current = requestId
      loadingMore.value = true
      try {
        const resp = await mediaListItems(buildQuery(previous ? firstPage.value - 1 : page.value + 1))
        if (current !== requestId) return
        if (resp.code !== 200 || !resp.data) return
        const seen = new Set(items.value.map((item) => item.id))
        const added = (resp.data.content ?? []).filter(item => !seen.has(item.id))
        for (const item of added) itemPages.set(item.id, previous ? firstPage.value - 1 : page.value + 1)
        if (previous) {
          firstPage.value--
          items.value = [...added, ...items.value]
        } else {
          page.value++
          items.value.push(...added)
          syncQuery()
        }
        total.value = resp.data.total ?? total.value
        await loadFavoriteStates(current, added)
      } finally {
        loadingMore.value = false
      }
    }

    // 底部哨兵进入视口附近就自动加载下一页；环境不支持 IntersectionObserver 时保底靠「加载更多」按钮。
    watch(sentinelEl, (element) => {
      sentinelObserver?.disconnect()
      sentinelObserver = null
      if (!element || typeof IntersectionObserver === "undefined") return
      sentinelObserver = new IntersectionObserver(
        (entries) => {
          if (entries.some((entry) => entry.isIntersecting)) void loadMore()
        },
        { rootMargin: "300px" },
      )
      sentinelObserver.observe(element)
    })
    onBeforeUnmount(() => sentinelObserver?.disconnect())

    useScrollMemory(
      () => scrollBucket.value,
      () => !loading.value && !loadingMore.value && items.value.length > 0,
    )

    /**
     * 收藏态不复用「首页聚合」里的 recently_favorited（那是媒体首页的数据，且只有十几条）。
     * 这里按**当前页**的条目问一次批量状态端点：一次请求，页面里每颗星都是真的。
     */
    async function loadFavoriteStates(current: number, rows: MediaItem[]) {
      if (!user.isLogin || !rows.length) return
      const ordinaryIds = rows.map(item => item.id)
      if (!ordinaryIds.length) return
      const resp = await mediaBatchStates(ordinaryIds)
      if (current !== requestId || resp.code !== 200) return
      for (const row of resp.data ?? []) {
        if (row.favorite) favorites.value.add(row.item_id)
        if (row.duration_seconds) durationMap.value[row.item_id] = row.duration_seconds
        if (row.progress_seconds > 0) progressMap.value[row.item_id] = row.progress_seconds
      }
    }

    function stateChanged(row: UserMediaState) {
      progressMap.value[row.item_id] = row.progress_seconds
      if ((state.value === "in-progress" && (!row.progress_seconds || row.watched)) ||
          (state.value === "later" && !row.watch_later) || (state.value === "flagged" && !row.flagged) ||
          (state.value === "fresh" && row.watched) || (state.value === "played" && !row.watched)) {
        page.value = 1
        syncQuery()
        void loadItems()
      }
    }

    /** facets 跟着库切换刷新：换了库，题材/年份的可选项本来就不同。 */
    async function loadFacets() {
      const resp = await mediaFacets(libraryId.value || undefined)
      if (resp.code === 200) facets.value = resp.data
    }

    onMounted(() => {
      if (user.isLogin) void http.get<boolean>("/media/ai/status").then(r => online.value = r.data === true)
      void loadLibraries()
    })

    watch([libraryId, sort], ([nextLibrary, nextSort], [previousLibrary, previousSort]) => {
      // 首次恢复 URL 中的库由 loadLibraries 统一加载；若这里继续执行会把 URL 筛选清掉。
      if (skipInitialLibraryWatch && nextLibrary !== previousLibrary && nextSort === previousSort) {
        skipInitialLibraryWatch = false
        return
      }
      skipInitialLibraryWatch = false
      if (nextSort !== previousSort) descending.value = defaultDesc.value
      page.value = 1
      // 换库时清掉库相关的筛选：上一个库才有的题材留在 URL 里会得到空结果。
      if (nextLibrary !== previousLibrary) {
        filters.value = {}
        fieldSort.value = ""
        field.value = fieldValue.value = ""
        genres.value = []
        years.value = []
      }
      syncQuery()
      void loadFacets()
      void loadItems()
    })
    // 关键词防抖：输入停顿后才真正发请求
    watch(keyword, (_, __, onCleanup) => {
      const keywordTimer = setTimeout(() => {
        page.value = 1
        syncQuery()
        void loadItems()
      }, 350)
      onCleanup(() => clearTimeout(keywordTimer))
    })
    watch([genres, years, ratingMin, fromYear], () => {
      page.value = 1
      syncQuery()
      void loadItems()
    })
    /**
     * 状态筛选与库无关（收藏/在追跨库），切换库时保留，不做清空。
     * 收藏筛选默认按收藏时间排序（与首页「最近收藏」同序）；离开收藏时退回默认入库排序。
     * 排序真的变了就交给 `sort` 的 watcher 统一处理，避免一次切换发两轮请求。
     */
    watch(state, () => {
      const wanted: MediaSort =
        state.value === "favorite"
          ? sort.value === "created" ? "favorited" : sort.value
          : sort.value === "favorited" ? "created" : sort.value
      if (wanted !== sort.value) {
        sort.value = wanted
        return
      }
      page.value = 1
      syncQuery()
      void loadItems()
    })
    // 页码不再单独驱动加载：初次用 URL 的 page 加载该页，之后翻页统一走 loadMore 追加。

    /** 题材/年份聚合为空时不渲染那两行（与现状一致）。 */
    const showFacets = computed(
      () => Boolean(facets.value && (facets.value.genres.length > 0 || facets.value.years.length > 0)),
    )
    const activeFilterCount = computed(
      () =>
        Object.keys(filters.value).length +
        genres.value.length +
        years.value.length +
        (ratingMin.value > 0 ? 1 : 0) +
        (state.value ? 1 : 0) +
        (keyword.value.trim() ? 1 : 0),
    )
    const selectedLibraryName = computed(
      () => libraries.value.find((lib) => lib.id === libraryId.value)?.name ?? t("media.all_libraries"),
    )

    function clearFilters() {
      filters.value = {}
      fieldSort.value = ""
      field.value = fieldValue.value = ""
      keyword.value = ""
      state.value = ""
      genres.value = []
      years.value = []
      fromYear.value = undefined
      ratingMin.value = 0
    }

    function removeGenre(value: string) {
      genres.value = genres.value.filter((row) => row !== value)
    }

    function removeYear(value: number) {
      years.value = years.value.filter((row) => row !== value)
    }

    async function openItem(item: MediaItem) {
      // 无限滚动后 URL 指向最后加载页，返回时应从实际点击的卡片所在页加载。
      const target = itemPages.get(item.id)
      if (target && target !== page.value) await syncQuery(target)
      void router.push({ name: "media-item", params: { id: item.id } })
    }

    /** 多选题材 / 年份：点一下加入，再点一下移出（OR 语义由后端处理）。 */
    function toggleGenre(value: string) {
      genres.value = genres.value.includes(value)
        ? genres.value.filter((row) => row !== value)
        : [...genres.value, value]
    }

    function toggleYear(value: number) {
      years.value = years.value.includes(value)
        ? years.value.filter((row) => row !== value)
        : [...years.value, value]
    }

    async function toggleFavorite(item: MediaItem) {
      // 乐观更新：星标是纯 UI 状态，失败了再弹回
      const next = !favorites.value.has(item.id)
      const set = new Set(favorites.value)
      if (next) set.add(item.id)
      else set.delete(item.id)
      favorites.value = set
      const resp = await mediaUpdateState(item.id, { favorite: next })
      if (resp.code !== 200) {
        const rollback = new Set(favorites.value)
        if (next) rollback.delete(item.id)
        else rollback.add(item.id)
        favorites.value = rollback
      } else if (state.value === "favorite" && !next) {
        page.value = 1
        syncQuery()
        void loadItems()
      }
    }

    return () => (
      <div class={["ol-media", "ol-catalog-" + view.value, cardWidth.value && "ol-sized-grid"]} style={{ "--card-width": cardWidth.value + "px" }}>
        <div class="ol-media-library-head">
          <div>
            <div class="ol-media-title-row">
              <h1 class="ol-media-page-title">{t("media.tab_libraries")}</h1>
              <span class="ol-media-result-count">
                {loading.value ? t("global.loading") : t("media.filter_results_count", { count: total.value })}
              </span>
            </div>
            <div class="ol-media-page-sub">{selectedLibraryName.value}</div>
          </div>
          {user.isLogin ? (
            <UiButton size="small" onClick={() => void router.push({ name: "media-libraries" })}>
              <UiIcon>
                <VideoCamera />
              </UiIcon>
              {t("media.manage_libraries")}
            </UiButton>
          ) : null}
        </div>

        {user.isLogin && libraries.value.some(lib=>lib.id===libraryId.value&&lib.private) && <LibraryReadOnlySources key={libraryId.value} libraryId={libraryId.value} />}
        {user.isLogin && standaloneLibraryEpoch.value===standaloneAccountEpoch.value && libraries.value.some(lib=>lib.id===libraryId.value&&lib.private===true) && <LibraryStandaloneMetadata key={libraryId.value} libraryId={libraryId.value} />}
        <div class="ol-media-toolbar ol-media-library-toolbar">
          <div class="ol-media-libs">
            <UiButton
              size="small"
              type={libraryId.value === 0 ? "primary" : "default"}
              onClick={() => (libraryId.value = 0)}
            >
              {t("media.all_libraries")}
            </UiButton>
            {libraries.value.map((lib) => (
              <UiButton
                key={lib.id}
                size="small"
                type={libraryId.value === lib.id ? "primary" : "default"}
                onClick={() => (libraryId.value = lib.id)}
              >
                {lib.name}
                {/* 私有库在筛选条上带一把锁：游客看不到它（后端已过滤），登录后得知道
                    这一格的内容不是公开的那部分 —— 否则「同一个站点，换个设备就少了几个库」
                    会被当成同步出问题。 */}
                {lib.private && (
                  <UiIcon style={{ marginLeft: "4px" }}>
                    <Lock />
                  </UiIcon>
                )}
              </UiButton>
            ))}
          </div>
          <div class="ol-media-tools">
            {custom.value.some(f => f.sortable) && <select aria-label={t("media.sortable")} value={fieldSort.value} onChange={e => {
              fieldSort.value = (e.target as HTMLSelectElement).value
              page.value = 1
              syncQuery()
              void loadItems()
            }}>
              <option value="">{t("media.sortable")}</option>
              {custom.value.filter(f => f.sortable).flatMap(f => [<option value={f.key}>{f.label} ↑</option>, <option value={"-" + f.key}>{f.label} ↓</option>])}
            </select>}
            {online.value && <button type="button" onClick={suggestFilter}>在线筛选建议</button>}
            {fromYear.value && <button type="button" onClick={() => fromYear.value = undefined}>{fromYear.value} 年起 ×</button>}
            {draft.value && <form onSubmit={e => { e.preventDefault(); confirmDraft() }}>
              <label>起始年份<input type="number" min="1800" max="2200" value={draft.value.yearFrom ?? ""} onInput={e => draft.value!.yearFrom = Number((e.target as HTMLInputElement).value)} /></label>
              <label>最低评分<input type="number" min="0" max="10" step="0.1" value={draft.value.ratingMin ?? ""} onInput={e => draft.value!.ratingMin = Number((e.target as HTMLInputElement).value)} /></label>
              <label>题材<input value={draft.value.genre ?? ""} onInput={e => draft.value!.genre = (e.target as HTMLInputElement).value} /></label>
              <select value={draft.value.state || ""} onChange={e => draft.value!.state = (e.target as HTMLSelectElement).value}>
                <option value="">全部</option><option value="fresh">未看</option><option value="played">已看</option>
              </select>
              <button type="submit">应用到本地</button><button type="button" onClick={() => draft.value = undefined}>取消</button>
            </form>}
            <UiInput
              class="ol-catalog-search"
              modelValue={keyword.value}
              size="small"
              clearable={true}
              placeholder={t("media.search_placeholder")}
              prefixIcon={Search}
              aria-label={t("media.search_placeholder")}
              onUpdate:modelValue={(value: string) => (keyword.value = value)}
            />
            <UiSelect
              modelValue={sort.value}
              size="xs"
              class="ol-catalog-sort"
              aria-label={t("media.filter_sort")}
              onUpdate:modelValue={(value: string) => {
                if (fieldSort.value && value === sort.value) {
                  fieldSort.value = ""
                  page.value = 1
                  syncQuery()
                  void loadItems()
                  return
                }
                fieldSort.value = ""
                sort.value = value as MediaSort
              }}
            >
              {SORTS.map((item) => (
                <UiSelectOption key={item.value} label={t(item.labelKey)} value={item.value} />
              ))}
            </UiSelect>
            {!fieldSort.value && <UiButton size="small" onClick={() => {
              descending.value = !descending.value
              page.value = 1
              syncQuery()
              void loadItems()
            }}>{descending.value ? "↓ " + t("media.sort_desc") : "↑ " + t("media.sort_asc")}</UiButton>}
            {(facets.value || custom.value.some(f => f.filterable)) && (
              <button type="button" class="ol-media-filter-more" aria-expanded={filtersExpanded.value}
                onClick={() => (filtersExpanded.value = !filtersExpanded.value)}>
                {filtersExpanded.value ? t("media.less_filters") : t("media.more_filters")}
                {activeFilterCount.value > 0 && <span class="ol-media-facet-badge">{activeFilterCount.value}</span>}
              </button>
            )}
            <select class="ol-catalog-view" aria-label={t("media.catalog_view")} value={view.value}
              onChange={event => {
                view.value = (event.target as HTMLSelectElement).value
                localStorage.setItem("media.library.view", view.value)
              }}>
              {modes.map(mode => <option key={mode} value={mode}>{t("media.view_" + mode)}</option>)}
            </select>
            <details class="ol-card-settings">
              <summary>{t("media.card_fields")}</summary>
              <div class="ol-custom-fields">
                {cardFields.map(([key, label]) => <label key={key}>
                  <input type="checkbox" checked={!hiddenFields.value.includes(key)} onChange={() => toggleField(key)} /> {t(label)}
                </label>)}
              </div>
              {view.value === "grid" && <label>{t("media.card_size")}
                <input aria-label={t("media.card_size")} title={t("media.card_size")} type="range" min="120" max="320" step="10" value={cardWidth.value || 200}
                  onInput={e => {
                    cardWidth.value = Number((e.target as HTMLInputElement).value)
                    localStorage.setItem("media.card.width", String(cardWidth.value))
                  }} />
              </label>}
            </details>
            {canPersonalize.value && <details class="ol-catalog-presets">
              <summary>{t("media.catalog_presets")} ({presets.value.length})</summary>
              <form onSubmit={e => { e.preventDefault(); savePreset() }}>
                <input maxlength={40} value={presetName.value} placeholder={t("media.preset_name")}
                  aria-label={t("media.preset_name")} onInput={e => { presetName.value = (e.target as HTMLInputElement).value }} />
                <button type="submit" disabled={!presetName.value.trim() || presets.value.some(row => row.name === presetName.value.trim())}>
                  {t("media.save_preset")}
                </button>
                {storageError.value && <span role="alert">{t("media.preset_error")}</span>}
                {presets.value.map(row => <span key={row.name}>
                  <a href={route.path + "?" + row.search}>{row.name}</a>
                  <button type="button" aria-label={t("media.remove_preset") + " " + row.name}
                    onClick={() => storePresets(presets.value.filter(entry => entry !== row))}>×</button>
                </span>)}
              </form>
            </details>}
          </div>
        </div>

        {/* 筛选条：状态行来自首页「查看全部」的入口，题材/年份行来自 /media/facets */}
        {activeFilterCount.value > 0 ? (
          <div class="ol-active-filters" aria-label={t("media.filter_active")}>
            {Object.entries(filters.value).map(([key, value]) => <UiButton key={key} size="small" onClick={() => clearField(key)}>
              {custom.value.find(f => f.key === key)?.label || key} · {value} ×
            </UiButton>)}
            {state.value ? (
              <button type="button" class="ol-active-filter" onClick={() => (state.value = "")}>
                {STATES.find((item) => item.value === state.value)?.labelKey
                  ? t(STATES.find((item) => item.value === state.value)!.labelKey)
                  : state.value}
                <span aria-hidden="true">×</span>
              </button>
            ) : null}
            {genres.value.map((genre) => (
              <button type="button" class="ol-active-filter" onClick={() => removeGenre(genre)}>
                {genre}<span aria-hidden="true">×</span>
              </button>
            ))}
            {years.value.map((year) => (
              <button type="button" class="ol-active-filter" onClick={() => removeYear(year)}>
                {year}<span aria-hidden="true">×</span>
              </button>
            ))}
            {ratingMin.value > 0 ? (
              <button type="button" class="ol-active-filter" onClick={() => (ratingMin.value = 0)}>
                ≥ {ratingMin.value}<span aria-hidden="true">×</span>
              </button>
            ) : null}
            {keyword.value.trim() ? (
              <button type="button" class="ol-active-filter" onClick={() => (keyword.value = "")}>
                {keyword.value.trim()}<span aria-hidden="true">×</span>
              </button>
            ) : null}
            <button type="button" class="ol-active-filter-clear" onClick={clearFilters}>
              {t("media.clear_filters")}
            </button>
          </div>
        ) : null}

        {canPersonalize.value || filtersExpanded.value ? (
          <div class="ol-media-facets">
            {canPersonalize.value ? (
              <div class="ol-media-facet-row ol-catalog-states">
                <span class="ol-media-facet-label">{t("media.filter_state")}</span>
                {STATES.map((item) => (
                  <button
                    key={item.value || "all"}
                    type="button"
                    aria-pressed={state.value === item.value}
                    class={state.value === item.value ? "ol-media-chip-tag is-on" : "ol-media-chip-tag"}
                    onClick={() => (state.value = item.value)}
                  >
                    {t(item.labelKey)}
                  </button>
                ))}
              </div>
            ) : null}
            {filtersExpanded.value && showFacets.value && facets.value ? (
              <>
                <div class="ol-media-facet-row">
                  <span class="ol-media-facet-label">
                    {t("media.filter_genre")}
                    {genres.value.length > 0 ? (
                      <span class="ol-media-facet-badge">{genres.value.length}</span>
                    ) : null}
                  </span>
                  <button
                    type="button"
                    aria-pressed={genres.value.length === 0}
                    class={genres.value.length === 0 ? "ol-media-chip-tag is-on" : "ol-media-chip-tag"}
                    onClick={() => (genres.value = [])}
                  >
                    {t("media.filter_all")}
                  </button>
                  {facets.value.genres.map((bucket) => (
                    <button
                      key={bucket.value}
                      type="button"
                      aria-pressed={genres.value.includes(bucket.value)}
                      class={
                        genres.value.includes(bucket.value)
                          ? "ol-media-chip-tag is-on"
                          : "ol-media-chip-tag"
                      }
                      onClick={() => toggleGenre(bucket.value)}
                    >
                      {bucket.value} <span class="ol-media-facet-count">{bucket.count}</span>
                    </button>
                  ))}
                </div>
                <div class="ol-media-facet-row">
                  <span class="ol-media-facet-label">
                    {t("media.filter_year")}
                    {years.value.length > 0 ? (
                      <span class="ol-media-facet-badge">{years.value.length}</span>
                    ) : null}
                  </span>
                  <button
                    type="button"
                    aria-pressed={years.value.length === 0}
                    class={years.value.length === 0 ? "ol-media-chip-tag is-on" : "ol-media-chip-tag"}
                    onClick={() => (years.value = [])}
                  >
                    {t("media.filter_all")}
                  </button>
                  {facets.value.years.map((bucket) => {
                    const value = Number(bucket.value)
                    return (
                      <button
                        key={bucket.value}
                        type="button"
                        aria-pressed={years.value.includes(value)}
                        class={
                          years.value.includes(value)
                            ? "ol-media-chip-tag is-on"
                            : "ol-media-chip-tag"
                        }
                        onClick={() => toggleYear(value)}
                      >
                        {bucket.value} <span class="ol-media-facet-count">{bucket.count}</span>
                      </button>
                    )
                  })}
                </div>
              </>
            ) : null}
            {filtersExpanded.value && custom.value.some(f => f.filterable) && <form class="ol-custom-fields" onSubmit={e => {
              e.preventDefault()
              if (!field.value || !fieldValue.value.trim()) return
              filters.value[field.value] = fieldValue.value.trim()
              field.value = fieldValue.value = ""
              page.value = 1
              syncQuery()
              void loadItems()
            }}>
              <select value={field.value} onChange={e => { field.value = (e.target as HTMLSelectElement).value; fieldValue.value = "" }}>
                <option value="">{t("media.field_filter")}</option>
                {custom.value.filter(f => f.filterable).map(f => <option value={f.key}>{f.label}</option>)}
              </select>
              {field.value && <input value={fieldValue.value} placeholder={["date", "number"].includes(custom.value.find(f => f.key === field.value)?.type || "") ? t("media.range_hint") : t("media.field_filter")} onInput={e => fieldValue.value = (e.target as HTMLInputElement).value} />}
              {field.value && <button type="submit" disabled={Object.keys(filters.value).length >= 16 && !Object.hasOwn(filters.value, field.value)}>{t("media.searchable")}</button>}
            </form>}
            {filtersExpanded.value ? (
              <div class="ol-media-facet-row is-more">
                <span class="ol-media-facet-label">{t("media.filter_rating")}</span>
                <UiSelect
                  modelValue={ratingMin.value}
                  size="xs"
                  style={{ width: "90px" }}
                  onUpdate:modelValue={(value: number) => (ratingMin.value = Number(value))}
                >
                  {RATINGS.map((value) => (
                    <UiSelectOption
                      key={value}
                      label={value === 0 ? t("media.filter_all") : `≥ ${value}`}
                      value={value}
                    />
                  ))}
                </UiSelect>
              </div>
            ) : null}
            {filtersExpanded.value && (
              <div class="ol-filter-footer">
                <UiButton size="small" disabled={!activeFilterCount.value} onClick={clearFilters}>{t("media.reset_filters")}</UiButton>
                <UiButton size="small" type="primary" onClick={() => (filtersExpanded.value = false)}>
                  {loading.value ? t("global.loading") : t("media.filter_results_count", { count: total.value })}
                </UiButton>
              </div>
            )}
          </div>
        ) : null}

        {libraries.value.length === 0 && !loading.value ? (
          <UiEmpty description={t("media.no_libraries")} />
        ) : (
          <>
            {loading.value && items.value.length === 0 ? (
              // 首屏骨架：固定 12 块，避免「空白 → 突然铺满」的跳动。
              <div class="ol-media-skeleton-grid" aria-hidden="true">
                {Array.from({ length: 12 }).map((_, index) => (
                  <div class="ol-media-skeleton-card" key={index}>
                    <div class="ol-media-skeleton-poster" />
                    <div class="ol-media-skeleton-line" />
                    <div class="ol-media-skeleton-line is-short" />
                  </div>
                ))}
              </div>
            ) : items.value.length === 0 ? (
              /* 空态：插画位 + 去管理台扫描（登录态）。游客只看到说明，不给一个点了会被弹走的按钮。 */
              <div class="ol-media-empty">
                <UiIcon class="ol-media-empty-icon">
                  <VideoCamera />
                </UiIcon>
                <div class="ol-media-empty-title">{t("media.no_items")}</div>
                <div class="ol-media-empty-hint">{t("media.library_scan_hint")}</div>
                {user.isLogin ? (
                  <UiButton
                    size="small"
                    type="primary"
                    onClick={() => void router.push({ name: "media-libraries" })}
                  >
                    {t("media.go_manage_scan")}
                  </UiButton>
                ) : null}
              </div>
            ) : (
              <>
                {firstPage.value > 1 && <UiButton size="small" loading={loadingMore.value}
                  onClick={() => void loadMore(true)}>{t("media.load_previous")}</UiButton>}
                <MediaGrid
                  focusKey={scrollBucket.value}
                  items={items.value}
                  hiddenFields={hiddenFields.value}
                  onChanged={stateChanged}
                  favoriteIds={canPersonalize.value ? [...favorites.value] : []}
                  durationSeconds={durationMap.value}
                  progressSeconds={progressMap.value}
                  showFavorite={canPersonalize.value}
                  onOpen={openItem}
                  onFavorite={(item: MediaItem) => void toggleFavorite(item)}
                />

                {hasMore.value ? (
                  <div
                    ref={sentinelEl}
                    class="ol-media-load-more"
                    style={{
                      display: "flex",
                      flexDirection: "column",
                      alignItems: "center",
                      gap: "6px",
                      padding: "16px 0",
                    }}
                  >
                    <UiButton size="small" loading={loadingMore.value} onClick={() => void loadMore()}>
                      {t("media.load_more")}
                    </UiButton>
                    <span class="ol-field-help">
                      {t("media.loaded_count", { loaded: items.value.length, total: total.value })}
                    </span>
                  </div>
                ) : <div class="ol-mist-catalog-complete">{t("media.loaded_count", { loaded: items.value.length, total: total.value })}</div>}
              </>
            )}
          </>
        )}

        {/* 批量刮削已迁到管理台（`/@manage/media-items`）：客户访问界面只保留浏览与播放。 */}
      </div>
    )
  },
})
