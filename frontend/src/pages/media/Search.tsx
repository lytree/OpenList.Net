import { defineComponent, onMounted, ref, watch, type VNodeChild } from "vue"
import { RouterLink, useRoute, useRouter } from "vue-router"
import { UiButton, UiEmpty, UiIcon, UiInput } from "~/ui"
import { Document, Folder, Search } from "~/ui/icons"
import {
  mediaBatchStates,
  mediaPersonImageLink,
  mediaSearch,
  mediaUpdateState,
  type MediaItem,
  type MediaSearchResult,
} from "~/api/media"
import MediaGrid from "~/components/MediaGrid"
import { fsSearch, type SearchNode } from "~/api/fs"
import { useUserStore } from "~/stores/user"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"
import { fileLocation, searchNodeDirectory, searchNodePath } from "~/utils/mediaLinks"

/**
 * 全局搜索页（`/media/search`）。
 *
 * 与媒体库页的「关键词筛选」是两件事：
 * - 媒体库页是**单库 + 组合筛选**（题材 / 年份 / 评分），关键词只是其中一个条件；
 * - 这一页是**跨库找东西**：条目之外还把人物、片商、系列、标签一起列出来，
 *   点维度的结果直接跳到对应详情/标签页，不用先猜它在哪个库里。
 *   标签的入口已迁到管理台（标签治理不是公开浏览），所以标签区块只对登录用户显示。
 *
 * `q` 会写回 URL（`?q=`），刷新 / 分享链接都成立；Ctrl/⌘+K 由外壳（MediaLayout）唤起到这里。
 * 搜索端点匿名开放，结果按当前身份过滤 —— 游客看不到私有库贡献的条目与计数。
 */

const LIMIT = 12

export default defineComponent({
  name: "MediaSearchPage",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()
    const settings = useSettingsStore()

    const keyword = ref(String(route.query.q ?? ""))
    const result = ref<MediaSearchResult | null>(null)
    const fileResults = ref<SearchNode[]>([])
    const fileSearchFailed = ref(false)
    const mediaFailed = ref(false)
    const fileLoading = ref(false)
    let searchGeneration = 0
    const loading = ref(false)
    /** 是否已经搜过一次：区分「还没搜」与「搜了没结果」两种空态。 */
    const searched = ref(false)
    const favoriteIds = ref<Set<number>>(new Set())

    async function searchFiles(q: string, generation: number) {
      fileResults.value = []
      fileSearchFailed.value = false
      fileLoading.value = user.isLogin || settings.homeGuestAccess
      if (!fileLoading.value) return
      try {
        const resp = await fsSearch("/", q, "", 0, 1, LIMIT)
        if (generation !== searchGeneration) return
        if (resp.code === 200) fileResults.value = resp.data?.content ?? []
        else fileSearchFailed.value = true
      } catch {
        if (generation === searchGeneration) fileSearchFailed.value = true
      } finally {
        if (generation === searchGeneration) fileLoading.value = false
      }
    }

    async function search() {
      const q = keyword.value.trim()
      const generation = ++searchGeneration
      mediaFailed.value = false
      loading.value = fileLoading.value = false
      if (!q) {
        result.value = null
        fileResults.value = []
        searched.value = false
        favoriteIds.value = new Set()
        return
      }
      result.value = null
      favoriteIds.value = new Set()
      loading.value = true
      void searchFiles(q, generation)
      await searchMedia(q, generation)
    }

    async function searchMedia(q: string, generation: number) {
      mediaFailed.value = false
      loading.value = true
      try {
        const resp = await mediaSearch(q, LIMIT)
        if (generation !== searchGeneration) return
        searched.value = true
        if (resp.code !== 200) {
          mediaFailed.value = true
          result.value = null
          return
        }
        result.value = resp.data
        await loadFavoriteStates(resp.data?.items ?? [], generation)
      } catch {
        if (generation === searchGeneration) mediaFailed.value = true
      } finally {
        if (generation === searchGeneration) loading.value = false
      }
    }

    /** 收藏星标只在登录态有意义；只问当前命中条目的状态（一次批量请求）。 */
    async function loadFavoriteStates(items: MediaItem[], generation: number) {
      if (!user.isLogin || items.length === 0) return
      const resp = await mediaBatchStates(items.map((item) => item.id))
      if (generation !== searchGeneration || resp.code !== 200) return
      favoriteIds.value = new Set(
        (resp.data ?? []).filter((state) => state.favorite).map((state) => state.item_id),
      )
    }

    async function toggleFavorite(item: MediaItem) {
      const next = !favoriteIds.value.has(item.id)
      const set = new Set(favoriteIds.value)
      if (next) set.add(item.id)
      else set.delete(item.id)
      favoriteIds.value = set
      const resp = await mediaUpdateState(item.id, { favorite: next })
      if (resp.code !== 200) {
        const rollback = new Set(favoriteIds.value)
        if (next) rollback.delete(item.id)
        else rollback.add(item.id)
        favoriteIds.value = rollback
      }
    }

    // 关键词防抖；同时把 q 写回 URL（replace，避免每次输入都压一条历史记录）。
    let timer: ReturnType<typeof setTimeout> | null = null
    watch(keyword, () => {
      if (timer) clearTimeout(timer)
      timer = setTimeout(() => {
        void router.replace({ path: route.path, query: { q: keyword.value.trim() || undefined } })
        void search()
      }, 350)
    })

    onMounted(() => {
      if (keyword.value.trim()) void search()
    })

    const hasAny = () =>
      Boolean(
        result.value &&
          (result.value.items.length > 0 ||
            result.value.persons.length > 0 ||
            result.value.studios.length > 0 ||
            result.value.series.length > 0 ||
            result.value.tags.length > 0) ||
          fileResults.value.length > 0 ||
          fileSearchFailed.value,
      )

    function openItem(item: MediaItem) {
      void router.push({ name: "media-item", params: { id: item.id } })
    }

    /** 「查看全部条目」：带着关键词去媒体库页（那边有关键词输入框与分页）。 */
    function openAllItems() {
      void router.push({ name: "media-library", query: { keyword: keyword.value.trim() } })
    }

    /** 文件结果只预览前几条；完整递归结果与分页在资源库搜索页查看。 */
    function openAllFiles() {
      void router.push({
        name: "files",
        query: { q: keyword.value.trim(), scope: "all" },
      })
    }

    const chipLink = (kind: "studios" | "series", id: number) =>
      kind === "studios"
        ? { name: "media-studio", params: { id } }
        : { name: "media-series-detail", params: { id } }

    const section = (title: string, count: number, body: VNodeChild) => (
      <section class="ol-media-section">
        <div class="ol-media-section-head">
          <div class="ol-media-section-title">
            {title}
            <span class="ol-media-page-sub"> · {count}</span>
          </div>
        </div>
        {body}
      </section>
    )

    return () => {
      const data = result.value
      return (
        <div class="ol-media">
          <div class="ol-media-toolbar">
            <div class="ol-media-title-row">
              <span class="ol-media-page-title">{t("media.search")}</span>
              <span class="ol-media-page-sub">{t("media.search_hint")}</span>
            </div>
            <div class="ol-media-tools">
              <UiInput
                modelValue={keyword.value}
                size="small"
                clearable={true}
                placeholder={t("media.search_global_placeholder")}
                prefixIcon={Search}
                style={{ width: "320px" }}
                onUpdate:modelValue={(value: string) => (keyword.value = value)}
                onKeydown={(event: KeyboardEvent) => {
                  if (event.key === "Enter" && !event.isComposing) void search()
                }}
              />
            </div>
          </div>

          {mediaFailed.value && <button onClick={() => void searchMedia(String(route.query.q ?? keyword.value), searchGeneration)}>{t("media.retry_media")}</button>}
          {(loading.value || fileLoading.value) && <div role="status">{t("global.loading")}</div>}
          {(loading.value || fileLoading.value || mediaFailed.value) && !hasAny() ? null : !searched.value && !hasAny() ? (
            <UiEmpty description={t("media.search_prompt")} />
          ) : !hasAny() ? (
            <UiEmpty description={t("media.search_no_results", { q: keyword.value.trim() })} />
          ) : (
            <>
              {data && data.items.length > 0 ? (
                section(
                  t("media.search_group_items"),
                  data.items.length,
                  <>
                    <MediaGrid
                      items={data.items}
                      favoriteIds={[...favoriteIds.value]}
                      showFavorite={user.isLogin}
                      onOpen={openItem}
                      onFavorite={(item: MediaItem) => void toggleFavorite(item)}
                    />
                    {data.items.length >= LIMIT ? (
                      <div class="ol-search-more">
                        <UiButton size="small" text={true} onClick={openAllItems}>
                          {t("media.view_all")}
                        </UiButton>
                      </div>
                    ) : null}
                  </>,
                )
              ) : null}

              {data && data.persons.length > 0 ? (
                section(
                  t("media.persons"),
                  data.persons.length,
                  <div class="ol-search-chips">
                    {data.persons.map((person) => (
                      <RouterLink
                        key={person.id}
                        class="ol-search-chip is-person"
                        to={{ name: "media-person", params: { id: person.id } }}
                      >
                        {person.profile_path ? (
                          <img
                            class="ol-search-avatar"
                            src={mediaPersonImageLink(person.id)}
                            alt={person.name}
                            loading="lazy"
                          />
                        ) : (
                          <span class="ol-search-avatar is-letter">
                            {(person.name || "?").slice(0, 1)}
                          </span>
                        )}
                        <span class="ol-search-chip-name">{person.name}</span>
                        <span class="ol-search-chip-count">{person.item_count}</span>
                      </RouterLink>
                    ))}
                  </div>,
                )
              ) : null}

              {data && data.studios.length > 0 ? (
                section(
                  t("media.studios"),
                  data.studios.length,
                  <div class="ol-search-chips">
                    {data.studios.map((studio) => (
                      <RouterLink
                        key={studio.id}
                        class="ol-search-chip"
                        to={chipLink("studios", studio.id)}
                      >
                        <span class="ol-search-chip-name">{studio.name}</span>
                        <span class="ol-search-chip-count">{studio.item_count}</span>
                      </RouterLink>
                    ))}
                  </div>,
                )
              ) : null}

              {data && data.series.length > 0 ? (
                section(
                  t("media.series"),
                  data.series.length,
                  <div class="ol-search-chips">
                    {data.series.map((row) => (
                      <RouterLink
                        key={row.id}
                        class="ol-search-chip"
                        to={chipLink("series", row.id)}
                      >
                        <span class="ol-search-chip-name">{row.name}</span>
                        <span class="ol-search-chip-count">{row.item_count}</span>
                      </RouterLink>
                    ))}
                  </div>,
                )
              ) : null}

              {/* 标签的落点是管理台的标签治理页，游客点了只会被弹回登录页；
                  与其给一个进不去的入口，不如对游客整块隐藏（条目 / 人物 / 片商 / 系列照常）。 */}
              {user.isLogin && data && data.tags.length > 0 ? (
                section(
                  t("media.tags"),
                  data.tags.length,
                  <div class="ol-search-chips">
                    {data.tags.map((tag) => (
                      <RouterLink
                        key={tag.id}
                        class="ol-search-chip"
                        to={{ name: "manage-tags", query: { tag: String(tag.id) } }}
                      >
                        <span class="ol-search-chip-name">{tag.name}</span>
                        <span class="ol-search-chip-count">{tag.item_count}</span>
                      </RouterLink>
                    ))}
                  </div>,
                )
              ) : null}

              {fileResults.value.length > 0
                ? section(
                    t("media.search_group_files"),
                    fileResults.value.length,
                    <div class="ol-file-search-results">
                      {fileResults.value.map((node) => {
                        const path = searchNodePath(node)
                        return (
                          <RouterLink
                            key={path}
                            class="ol-file-search-row"
                            to={fileLocation(path)}
                            title={path}
                          >
                            <span class="ol-file-search-icon">
                              <UiIcon>
                                {node.is_dir ? <Folder /> : <Document />}
                              </UiIcon>
                            </span>
                            <span class="ol-file-search-main">
                              <span class="ol-file-search-name">{node.name}</span>
                              <span class="ol-file-search-dir">{searchNodeDirectory(node)}</span>
                            </span>
                            <span class="ol-file-search-size">
                              {node.is_dir ? t("media.search_folder") : humanSize(node.size)}
                            </span>
                          </RouterLink>
                        )
                      })}
                      {fileResults.value.length >= LIMIT ? (
                        <div class="ol-search-more">
                          <UiButton size="small" text={true} onClick={openAllFiles}>
                            {t("media.view_all_files")}
                          </UiButton>
                        </div>
                      ) : null}
                    </div>,
                  )
                : null}

              {fileSearchFailed.value ? (
                <button class="ol-file-search-note" onClick={() => void searchFiles(String(route.query.q ?? keyword.value), searchGeneration)}>{t("media.search_files_failed")} · {t("media.retry_files")}</button>
              ) : null}
            </>
          )}
        </div>
      )
    }
  },
})
