import { hasMediaArtwork } from "~/utils/mediaArtwork"
import { computed, defineComponent, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import { UiButton, UiEmpty, UiIcon } from "~/ui"
import {
  ArrowRight,
  Clock,
  Collection,
  Film,
  FolderOpened,
  Search,
  Setting,
  User,
  VideoPlay,
} from "~/ui/icons"
import {
  mediaBatchStates,
  mediaHome,
  mediaImageLink,
  mediaListItemFiles,
  mediaListItemFileStates,
  mediaListWatchLater,
  mediaUpdateState,
  type MediaItem,
} from "~/api/media"
import MediaGrid from "~/components/MediaGrid"
import { moveInArray } from "~/utils/mediaCatalog"
import { resumeIndex, resumeSeconds } from "~/utils/mediaResume"
import { useUserStore } from "~/stores/user"
import { useSettingsStore } from "~/stores/settings"
import { t } from "~/i18n"

/**
 * 媒体首页（聚合推荐）—— 站点的默认落地页。
 *
 * 路由 `/media`（媒体库在 `/media/library`）。与「媒体库」（`pages/media/index.tsx`）
 * 是**两个界面**：这一页回答「看什么」（继续观看 / 想看 / 最近入库 / 最近收藏），
 * 那一页回答「找什么」（按库、题材、年份、评分筛选）。
 *
 * 排列顺序参照 Peach：**接着看**永远在最上面（它是唯一带「未完成」语义的列表），
 * 然后是「想看」（自己攒的清单），最后才是「最近入库 / 最近收藏」这类发现型内容。
 *
 * 游客也能进（`GET /media/home` 匿名开放），但「继续观看 / 想看 / 最近收藏」是按用户的
 * 数据，对游客天然是空数组 —— sections 空就不渲染，不需要特判登录态。
 */

/** 每个 section 取多少条：横滑条 12 条够用，网格比库浏览页的 30 少一档。 */
const LIMIT = 18

export default defineComponent({
  name: "MediaHomePage",
  setup() {
    const router = useRouter()
    const user = useUserStore()
    const settings = useSettingsStore()

    const continueWatching = ref<MediaItem[]>([])
    const recentlyAdded = ref<MediaItem[]>([])
    const recentlyFavorited = ref<MediaItem[]>([])
    const watchLater = ref<MediaItem[]>([])
    const loading = ref(true)
    const loadFailed = ref(false)
    /** 收藏态缓存：各 section 共用一份，任一入口切换后同步。 */
    const favoriteIds = ref<Set<number>>(new Set())
    /** 已看秒数：继续观看的卡片与 hero 进度条共用。 */
    const progressMap = ref<Record<number, number>>({})
    /** hero 条目的时长（来自文件表）；拿不到就只显示已看时长，不画百分比。 */
    const heroDuration = ref(0)

    /**
     * 收藏态要单独问一次 `/media/items/states`：
     * `/media/home` 只给「最近收藏」这一个列表，标题里没提到收藏的条目（继续观看、
     * 最近入库）就算已被收藏也会顶着一颗空心星 —— 点一下等于重复收藏。
     */
    async function loadFavoriteStates(ids: number[]) {
      if (!user.isLogin || ids.length === 0) return
      const resp = await mediaBatchStates(ids)
      if (resp.code !== 200) return
      const set = new Set<number>()
      const progress: Record<number, number> = {}
      for (const state of resp.data ?? []) {
        if (state.favorite) set.add(state.item_id)
        if (state.progress_seconds > 0) progress[state.item_id] = state.progress_seconds
      }
      favoriteIds.value = set
      progressMap.value = progress
    }

    async function load() {
      loading.value = true
      loadFailed.value = false
      try {
        const resp = await mediaHome(LIMIT)
        if (resp.code !== 200) {
          loadFailed.value = true
          return
        }
        continueWatching.value = resp.data?.continue_watching ?? []
        recentlyAdded.value = resp.data?.recently_added ?? []
        recentlyFavorited.value = resp.data?.recently_favorited ?? []

        // 「想看」是独立端点（`/media/watch-later`），游客没有这个概念，直接跳过，
        // 免得先发一个 401 再被全局处理器弹去登录页。
        if (user.isLogin) {
          const later = await mediaListWatchLater(1, LIMIT)
          if (later.code === 200) watchLater.value = later.data?.content ?? []
        }

        const ids = new Set<number>()
        for (const list of [
          continueWatching.value,
          recentlyAdded.value,
          recentlyFavorited.value,
          watchLater.value,
        ]) {
          for (const item of list) ids.add(item.id)
        }
        await loadFavoriteStates([...ids])

        // 多集作品必须使用同一文件的位置与时长，避免拿第一集的片长计算其他集的进度。
        heroDuration.value = 0
        const id = heroItem.value?.id
        if (user.isLogin && id && progressMap.value[id]) {
          try {
            const [files, states] = await Promise.all([mediaListItemFiles(id), mediaListItemFileStates(id)])
            if (heroItem.value?.id === id && files.code === 200 && files.data?.length && states.code === 200) {
              const byFile = Object.fromEntries((states.data ?? []).map(row => [row.file_id, row]))
              const index = resumeIndex(files.data, byFile)
              const file = files.data[index]!
              progressMap.value[id] = resumeSeconds(file.id, index === 0, byFile, progressMap.value[id])
              heroDuration.value = byFile[file.id]?.duration_seconds || file.duration_seconds || 0
            }
          } catch {
            // 拿不到时长就退化成「已看 N 分钟」，不影响首屏其它内容
            heroDuration.value = 0
          }
        }
      } catch {
        // 辅助请求异常时保留已加载的栏目。
        loadFailed.value = !hasContent.value
      } finally {
        loading.value = false
      }
    }

    onMounted(() => void load())

    function openItem(item: MediaItem) {
      void router.push({ name: "media-item", params: { id: item.id } })
    }

    async function toggleFavorite(item: MediaItem) {
      // 乐观更新：星标是纯 UI 状态，失败了再弹回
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
      } else {
        const others = recentlyFavorited.value.filter(row => row.id !== item.id)
        recentlyFavorited.value = next ? [item, ...others].slice(0, LIMIT) : others
      }
    }

    const favoriteIdList = computed(() => [...favoriteIds.value])
    const hasContent = computed(
      () =>
        continueWatching.value.length > 0 ||
        recentlyAdded.value.length > 0 ||
        recentlyFavorited.value.length > 0 ||
        watchLater.value.length > 0,
    )

    /**
     * 首屏 hero：优先「继续观看」的第一条（带未完成语义），否则取最近入库。
     * 只有当条目真的有 backdrop 时才铺背景图；没有就用纯色 + 渐变兜底，
     * 不去猜一张一定会 404 的图片地址。
     */
    const heroItem = computed(
      () => continueWatching.value[0] ?? recentlyAdded.value[0] ?? null,
    )
    const heroBackdrop = computed(() => {
      const hero = heroItem.value
      return hero && hasMediaArtwork(hero, "backdrop")
        ? `url(${mediaImageLink(hero.id, "backdrop")})`
        : ""
    })

    /** hero 的继续观看进度：有进度才画条，没有就只显示标题与详情入口。 */
    const heroProgressSeconds = computed(() =>
      heroItem.value ? (progressMap.value[heroItem.value.id] ?? 0) : 0,
    )
    const heroPercent = computed(() =>
      heroDuration.value > 0
        ? Math.min(100, Math.round((heroProgressSeconds.value / heroDuration.value) * 100))
        : 0,
    )
    /** 题材列（后端把 JSON 数组当字符串透传，解析失败就当没有）。 */
    const heroGenres = computed(() => {
      const raw = heroItem.value?.genres
      if (!raw) return [] as string[]
      try {
        const parsed = JSON.parse(raw)
        return Array.isArray(parsed) ? parsed.map(String).slice(0, 3) : []
      } catch {
        return []
      }
    })

    /** 收藏是按用户的状态，游客只读，不渲染星标。 */
    const canFavorite = user.isLogin

    /** 空库不是死胡同：把仍可使用的发现、个人与文件入口直接摆在首页。 */
    const quickDestinations = computed(() => [
      {
        key: "library",
        title: t("media.tab_library"),
        description: t("media.home_shortcut_library"),
        icon: Film,
        route: { name: "media-library" },
      },
      {
        key: "search",
        title: t("media.search"),
        description: t("media.home_shortcut_search"),
        icon: Search,
        route: { name: "media-search" },
      },
      ...(user.isLogin
        ? [
            {
              key: "history",
              title: t("media.tab_history"),
              description: t("media.home_shortcut_history"),
              icon: Clock,
              route: { name: "media-history" },
            },
            {
              key: "playlists",
              title: t("media.tab_playlists"),
              description: t("media.home_shortcut_playlists"),
              icon: Collection,
              route: { name: "media-playlists" },
            },
          ]
        : []),
      {
        key: "people",
        title: t("media.persons"),
        description: t("media.home_shortcut_people"),
        icon: User,
        route: { name: "media-persons" },
      },
    ])

    /**
     * 「查看全部」的三种去向：按用户的两条去自己的页面（历史 / 想看），
     * 发现型的两条去媒体库并预置筛选（该页只认 `state` / `sort` 查询参数）。
     */
    function openLibrary(query: Record<string, string>) {
      void router.push({ name: "media-library", query })
    }

    const defaults = ["continue_watching", "tab_later", "home_recent", "home_favorites"]
    const savedOrder = localStorage.getItem("media.home.order")?.split(",") ?? []
    const sections = ref([...new Set([...savedOrder.filter(key => defaults.includes(key)), ...defaults])])
    function moveSection(index: number, step: number) {
      const order = moveInArray(sections.value, index, index + step)
      sections.value = order
      localStorage.setItem("media.home.order", order.join(","))
    }
    const hidden = ref([...new Set((localStorage.getItem("media.home.hidden")?.split(",") ?? []).filter(key => defaults.includes(key)))])
    function toggleSection(key: string) {
      hidden.value = hidden.value.includes(key) ? hidden.value.filter(k => k !== key) : [...hidden.value, key]
      localStorage.setItem("media.home.hidden", hidden.value.join(","))
    }

    function renderSection(
      key: string,
      items: MediaItem[],
      layout: "grid" | "strip",
      onMore?: () => void,
    ) {
      if (items.length === 0 || hidden.value.includes(key)) return null
      const title = t("media." + key)
      return (
        <section key={key} class={["ol-media-section", key === "continue_watching" && "is-continue"]}>
          <div class="ol-media-section-head">
            <div class="ol-media-section-title">
              {title}
              <span class="ol-media-section-count">{items.length}</span>
            </div>
            {onMore ? (
              <UiButton size="small" text={true} onClick={onMore}>
                {t("media.view_all")}
              </UiButton>
            ) : null}
          </div>
          <MediaGrid
            items={items}
            layout={layout}
            favoriteIds={favoriteIdList.value}
            progressSeconds={progressMap.value}
            showFavorite={canFavorite}
            onOpen={openItem}
            onFavorite={(item: MediaItem) => void toggleFavorite(item)}
            onChanged={() => void load()}
          />
        </section>
      )
    }

    function renderReel(caption = t("media.home_reel_caption")) {
      return (
        <div class="ol-home-reel" aria-hidden="true">
          <div class="ol-home-reel-halo" />
          <div class="ol-home-reel-card is-back"><UiIcon><Film /></UiIcon></div>
          <div class="ol-home-reel-card is-front">
            <span class="ol-home-reel-index">01</span>
            <UiIcon><VideoPlay /></UiIcon>
            <span class="ol-home-reel-caption">{caption}</span>
          </div>
          <span class="ol-home-reel-dot is-one" />
          <span class="ol-home-reel-dot is-two" />
        </div>
      )
    }

    function renderEmptyHome() {
      return (
        <div class="ol-home-empty">
          <section class="ol-home-welcome">
            <div class="ol-home-welcome-copy">
              <span class="ol-home-eyebrow">
                <span class="ol-home-eyebrow-line" />
                {t("media.home_empty_eyebrow")}
              </span>
              <h1>{t("media.home_empty_title")}</h1>
              <p>{t("media.home_empty")}</p>
              <div class="ol-home-welcome-actions">
                {user.isLogin ? (
                  <UiButton
                    type="primary"
                    size="large"
                    onClick={() => void router.push({ name: "media-libraries" })}
                  >
                    <UiIcon><Setting /></UiIcon>
                    {t("media.home_empty_action")}
                  </UiButton>
                ) : null}
                <UiButton
                  size="large"
                  onClick={() => void router.push({ name: "media-library" })}
                >
                  {t("media.home_browse_library")}
                  <UiIcon><ArrowRight /></UiIcon>
                </UiButton>
              </div>
            </div>
            {renderReel()}
          </section>

          <section class="ol-home-shortcuts" aria-label={t("media.home_shortcuts")}>
            <div class="ol-home-shortcuts-head">
              <h2>{t("media.home_shortcuts")}</h2>
              <span>{t("media.home_shortcuts_hint")}</span>
            </div>
            <div class="ol-home-shortcut-grid">
              {quickDestinations.value.map((entry) => (
                <button
                  key={entry.key}
                  type="button"
                  class="ol-home-shortcut"
                  onClick={() => void router.push(entry.route)}
                >
                  <span class="ol-home-shortcut-icon"><UiIcon><entry.icon /></UiIcon></span>
                  <span class="ol-home-shortcut-copy">
                    <strong>{entry.title}</strong>
                    <span>{entry.description}</span>
                  </span>
                  <UiIcon class="ol-home-shortcut-arrow"><ArrowRight /></UiIcon>
                </button>
              ))}
            </div>
          </section>

          {user.isLogin || settings.homeGuestAccess ? (
            <section class="ol-home-source">
              <span class="ol-home-source-icon"><UiIcon><FolderOpened /></UiIcon></span>
              <div>
                <h2>{t("media.home_source_title")}</h2>
                <p>{t("media.home_source_hint")}</p>
              </div>
              <button
                type="button"
                class="ol-text-link"
                onClick={() => void router.push({ name: "files" })}
              >
                {t("media.home_open_files")}
                <UiIcon><ArrowRight /></UiIcon>
              </button>
            </section>
          ) : null}
        </div>
      )
    }

    return () => (
      <div class="ol-media">
        {loadFailed.value ? (
          <div role="alert">
            <UiEmpty title={t("media.home_load_error")}>
              <UiButton onClick={() => void load()}>{t("media.retry")}</UiButton>
            </UiEmpty>
          </div>
        ) : !loading.value && !hasContent.value ? (
          renderEmptyHome()
        ) : (
          <>
            {heroItem.value ? (
              <section
                class={["ol-media-hero", heroBackdrop.value && "is-image"]}
                style={heroBackdrop.value ? { backgroundImage: heroBackdrop.value } : undefined}
              >
                <div class="ol-media-hero-body">
                  <div class="ol-media-hero-kicker">
                    {heroProgressSeconds.value > 0
                      ? t("media.continue_watching")
                      : t("media.home_hero_kicker")}
                  </div>
                  <h1 class="ol-media-hero-title">{heroItem.value.title}</h1>
                  <div class="ol-media-hero-meta">
                    {heroItem.value.year ? <span>{heroItem.value.year}</span> : null}
                    {heroGenres.value.map((genre) => (
                      <span key={genre}>{genre}</span>
                    ))}
                    {heroItem.value.rating ? (
                      <span class="ol-media-hero-rating">★ {heroItem.value.rating.toFixed(1)}</span>
                    ) : null}
                  </div>
                  {heroItem.value.overview ? (
                    <p class="ol-media-hero-overview">{heroItem.value.overview}</p>
                  ) : null}
                  {heroProgressSeconds.value > 0 ? (
                    <div class="ol-media-hero-progress">
                    {heroDuration.value > 0 && <div class="ol-media-hero-track">
                        <div
                          class="ol-media-hero-fill"
                          style={{ width: `${heroPercent.value}%` }}
                        />
                      </div>}
                      <span class="ol-media-hero-progress-label">
                        {heroPercent.value > 0
                          ? `${heroPercent.value}%`
                          : t("media.minutes_value", {
                              minutes: Math.max(1, Math.round(heroProgressSeconds.value / 60)),
                            })}
                      </span>
                    </div>
                  ) : null}
                  <div class="ol-media-hero-actions">
                    <UiButton
                      type="primary"
                      onClick={() => {
                        if (heroItem.value) void router.push({ name: "media-play", params: { id: heroItem.value.id } })
                      }}
                    >
                      <UiIcon><VideoPlay /></UiIcon>
                      {heroProgressSeconds.value > 0
                        ? t("media.continue_watching")
                        : t("media.play")}
                    </UiButton>
                    <UiButton
                      class="ol-media-hero-secondary"
                      onClick={() => heroItem.value && openItem(heroItem.value)}
                    >
                      {t("media.home_hero_open")}
                    </UiButton>
                  </div>
                </div>
                {hasMediaArtwork(heroItem.value) ? (
                  <div class="ol-media-hero-poster">
                    <img
                      src={mediaImageLink(heroItem.value.id)}
                      alt={heroItem.value.title}
                      loading="lazy"
                    />
                  </div>
                ) : !heroBackdrop.value ? renderReel(heroItem.value.title) : null}
              </section>
            ) : null}
            <details class="ol-home-sections">
              <summary><UiIcon><Setting /></UiIcon>{t("media.home_sections")}</summary>
              <div class="ol-custom-fields">{sections.value.map((key, index) => (
                <div key={key} class="ol-home-section-setting">
                  <label><input type="checkbox" checked={!hidden.value.includes(key)} onChange={() => toggleSection(key)} /> {t("media." + key)}</label>
                  <UiButton size="small" disabled={!index} aria-label={t("media.section_up") + " · " + t("media." + key)}
                    onClick={() => moveSection(index, -1)}>↑</UiButton>
                  <UiButton size="small" disabled={index === sections.value.length - 1} aria-label={t("media.section_down") + " · " + t("media." + key)}
                    onClick={() => moveSection(index, 1)}>↓</UiButton>
                </div>
              ))}</div>
            </details>
            {sections.value.map(key => {
              if (key === "continue_watching") return renderSection(key, continueWatching.value, "strip",
                () => void router.push({ name: "media-history" }))
              if (key === "tab_later") return user.isLogin && renderSection(key, watchLater.value, "strip",
                () => void router.push({ name: "media-watch-later" }))
              if (key === "home_recent") return renderSection(key, recentlyAdded.value, "grid", () => openLibrary({ sort: "created" }))
              return renderSection(key, recentlyFavorited.value, "grid", () => openLibrary({ state: "favorite" }))
            })}
          </>
        )}
      </div>
    )
  },
})
