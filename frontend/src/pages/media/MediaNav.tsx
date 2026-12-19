import { computed, defineComponent, h, ref, watch, type Component } from "vue"
import { RouterLink, useRoute, useRouter } from "vue-router"

import { UiIcon } from "~/ui"
import {
  ArrowDown,
  Bell,
  Clock,
  Collection,
  Download,
  Film,
  HomeFilled,
  List,
  Lock,
  Odometer,
  OfficeBuilding,
  Search,
  Select,
  Star,
  StarFilled,
  User,
  View,
} from "~/ui/icons"
import { t } from "~/i18n"
import { useUserStore } from "~/stores/user"

interface NavEntry {
  /** 高亮判定用的路径前缀；`exact` 表示必须完全相等（首页）。 */
  prefix: string
  label: string
  icon: Component
  exact?: boolean
}

/**
 * 媒体门面的主导航。
 *
 * 发现与分类保持稳定；个人入口分成「我的」和「更多」两层，避免十几个平级项目
 * 把海报内容挤到次要位置。所有路由仍可到达，详情页按路径前缀保持栏目高亮。
 */
export default defineComponent({
  name: "MediaNav",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()

    const browse = computed<NavEntry[]>(() => [
      { prefix: "/media", label: t("media.tab_home"), icon: HomeFilled, exact: true },
      { prefix: "/media/library", label: t("media.tab_libraries"), icon: Film },
      { prefix: "/media/search", label: t("media.search"), icon: Search },
      ...(user.isLogin ? [{ prefix: "/media/follow", label: t("media.tab_follow"), icon: Bell }] : []),
    ])
    const categories = computed<NavEntry[]>(() => [
      { prefix: "/media/persons", label: t("media.persons"), icon: User },
      { prefix: "/media/studios", label: t("media.studios"), icon: OfficeBuilding },
      { prefix: "/media/series", label: t("media.series"), icon: Collection },
    ])

    const mine = computed<NavEntry[]>(() =>
      user.isLogin
        ? [
            { prefix: "/media/watch-later", label: t("media.tab_later"), icon: Star },
            { prefix: "/media/history", label: t("media.tab_history"), icon: Clock },
            { prefix: "/media/favorites", label: t("media.tab_favorites"), icon: StarFilled },
            { prefix: "/media/playlists", label: t("media.tab_playlists"), icon: List },
          ]
        : [],
    )

    const more = computed<NavEntry[]>(() =>
      user.isLogin
        ? [
            { prefix: "/media/wants", label: t("media.tab_wants"), icon: Download },
            { prefix: "/media/flagged", label: t("media.tab_flagged"), icon: Select },
            { prefix: "/media/unseen", label: t("media.tab_unseen"), icon: View },
            { prefix: "/media/taste", label: t("media.tab_taste"), icon: Odometer },
          ]
        : [],
    )

    const active = (prefix: string, exact?: boolean) =>
      exact ? route.path === prefix : route.path === prefix || route.path.startsWith(`${prefix}/`)

    const isDetailPath = (path: string) => /^\/media\/(item\/\d+|play\/\d+)/.test(path)
    const sectionPrefix = (path?: string) => {
      if (!path?.startsWith("/media/")) return null
      return [...browse.value, ...categories.value, ...mine.value, ...more.value].find((entry) =>
        entry.exact ? path === entry.prefix : path === entry.prefix || path.startsWith(`${entry.prefix}/`),
      )?.prefix ?? null
    }

    /**
     * 条目详情没有自己的栏目路径。在组件内记录最近的媒体栏目（不依赖 memory history
     * 不写入的 history.state.back），让搜索/收藏/历史里打开的详情保留来源高亮；
     * 直接打开详情或从管理台进入时回退媒体库。
     */
    const detailSourcePath = ref("/media/library")
    watch(
      () => route.path,
      (path, previousPath) => {
        if (isDetailPath(path)) {
          // 人物/片商/系列/播放列表自身还有 /:id 二级详情，统一归一化到导航前缀。
          detailSourcePath.value = sectionPrefix(previousPath) ?? "/media/library"
        } else {
          detailSourcePath.value = sectionPrefix(path) ?? detailSourcePath.value
        }
      },
      { immediate: true },
    )
    const isActive = (entry: NavEntry) => {
      if (active(entry.prefix, entry.exact)) return true
      return isDetailPath(route.path) && detailSourcePath.value === entry.prefix
    }

    const moreActive = computed(() => more.value.some((entry) => isActive(entry)))
    const moreOpen = ref(moreActive.value)
    watch(
      () => route.path,
      () => {
        if (moreActive.value) moreOpen.value = true
      },
    )

    const link = (entry: NavEntry) => (
      <RouterLink
        key={entry.prefix}
        to={entry.prefix}
        class={["olm-nav-link", isActive(entry) && "is-active"]}
        title={entry.label}
      >
        <UiIcon class="olm-nav-icon">{h(entry.icon)}</UiIcon>
        <span class="olm-nav-label">{entry.label}</span>
      </RouterLink>
    )

    return () => (
      <>
        <nav class="olm-nav" aria-label={t("media.nav_browse")}>
          <div class="olm-nav-caption">{t("media.nav_browse")}</div>
          {browse.value.map(link)}
          <div class="olm-nav-caption">{t("media.nav_categories")}</div>
          {categories.value.map(link)}

          {!user.isLogin && (
            <button
              type="button"
              class="olm-nav-link olm-nav-locked"
              title={t("media.private_login_hint")}
              onClick={() => void router.push({ name: "login", query: { redirect: "/media" } })}
            >
              <UiIcon class="olm-nav-icon">
                <Lock />
              </UiIcon>
              <span class="olm-nav-label">{t("media.tab_private")}</span>
            </button>
          )}
        </nav>

        {mine.value.length > 0 && (
          <>
            <div class="olm-nav-sep" />
            <nav class="olm-nav-extra" aria-label={t("media.nav_mine")}>
              <div class="olm-nav-caption">{t("media.nav_mine")}</div>
              {mine.value.map(link)}

              <button
                type="button"
                class={["olm-nav-link olm-nav-more-toggle", moreActive.value && "is-active"]}
                title={t("media.nav_more")}
                aria-expanded={moreOpen.value}
                aria-controls="olm-nav-more"
                onClick={() => (moreOpen.value = !moreOpen.value)}
              >
                <UiIcon class="olm-nav-icon">
                  <Odometer />
                </UiIcon>
                <span class="olm-nav-label">{t("media.nav_more")}</span>
                <UiIcon class={["olm-nav-chevron", moreOpen.value && "is-open"]} size={12}>
                  <ArrowDown />
                </UiIcon>
              </button>
              {moreOpen.value && (
                <div id="olm-nav-more" class="olm-nav-more">
                  {more.value.map(link)}
                </div>
              )}
            </nav>
          </>
        )}
      </>
    )
  },
})
