import { computed, defineComponent, h, type Component } from "vue"
import { RouterLink, useRoute, useRouter } from "vue-router"

import { UiIcon } from "~/ui"
import {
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
 * 媒体门面的主导航：**竖排**，住在左栏（`layouts/MediaLayout`）里。
 *
 * 版式参照 Peach 的侧栏：图标 + 文字、一行一项、选中项是一块圆角胶囊。横排导航在栏目
 * 长到十几项时会退化成「一条要横向滑动的截断列表」，而媒体侧恰恰是栏目最多的一侧；
 * 竖排在桌面还能一直挂着分类，不占内容区的上部宽度。
 *
 * 入口分级：**浏览类**（首页 / 媒体库 / 演员 / 片商 / 系列 / 搜索）恒在；**按用户**的想看 / 历史
 * 只在登录后出现 —— 游客没有个人状态，摆上去只会换来一串 401。
 *
 * **「资源库」（`/files`）不在这条导航里**：它属于文件门面，点进去整个外壳换成
 * `FilesLayout`，这一栏连同版式一起消失。摆在媒体左栏里，读起来像是这一栏的兄弟页面
 * （同一批内容的另一种视角），点下去却是换了一套界面 —— 用户会以为「这个入口该显示
 * 某个目录」。要文件树请走管理台的「看内容」组（`layouts/ManageLayout`），那里它明确的
 * 身份是「回磁盘看原貌」。
 *
 * 左栏**底部**放「资源库」与「管理」（`layouts/MediaLayout` 的 `.olm-side-foot`）：前者换到
 * 文件门面去看磁盘原貌，后者去改配置，都与「去看内容」的栏目不同类，所以不和栏目混成一列。
 *
 * 播放列表 / 口味放在**第二组**（按用户、低频）：它们原来是右上角账户菜单里的条目，
 * 账户区拿掉之后必须有地方接住，否则页面变成只能手打地址。分组用的是另一个容器
 * （`.olm-nav-extra`）而不是同一组后面追加 —— 顶层的「浏览」与「我的」在语义上是两栏。
 * 统计 / 标签 / 任务中心不在这里：它们是库治理与运维（全站共享的数字与全局分类），
 * 入口在管理台「内容」「运维」组，这一栏只留「我的」个人状态。
 *
 * **公开 / 私有**：媒体内容按「库」分区，公开库对所有人（含游客）默认显示，私有库
 * （`MediaLibrary.Private`）只对登录用户可见 —— 后端在 `MediaLibraryService.CanSeeLibrary`
 * 一处收口，所以游客这里的列表里根本不会出现私有库的条目。游客态额外给一个带锁的
 * 「私有资源」入口：它不是假入口，而是一句明确的「这边要登录」，点了直接去登录页并回跳。
 */
export default defineComponent({
  name: "MediaNav",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()

    /**
     * 每项带一个 `prefix` 而不是依赖 RouterLink 的 activeClass：
     * 演员详情（`/media/persons/12`）与演员列表（`/media/persons`）是不同的路由记录，
     * 靠 RouterLink 的匹配规则，详情页上「演员」不会高亮。前缀判断把「列表 + 详情」
     * 当成同一个栏目，符合导航的语义。
     */
    const browse = computed<NavEntry[]>(() => [
      { prefix: "/media", label: t("media.tab_home"), icon: HomeFilled, exact: true },
      { prefix: "/media/library", label: t("media.tab_libraries"), icon: Film },
      { prefix: "/media/persons", label: t("media.persons"), icon: User },
      { prefix: "/media/studios", label: t("media.studios"), icon: OfficeBuilding },
      { prefix: "/media/series", label: t("media.series"), icon: Collection },
      // 全局搜索放在浏览组末尾：它是「找内容」的兜底入口，不抢首页 / 媒体库的位置。
      // 游客也能用（结果按可见范围过滤），Ctrl/⌘+K 同样落到这一页。
      { prefix: "/media/search", label: t("media.search"), icon: Search },
      ...(user.isLogin
        ? [
            { prefix: "/media/watch-later", label: t("media.tab_later"), icon: Star },
            { prefix: "/media/follow", label: t("media.tab_follow"), icon: Bell },
            { prefix: "/media/history", label: t("media.tab_history"), icon: Clock },
          ]
        : []),
    ])

    const mine = computed<NavEntry[]>(() =>
      user.isLogin
        ? [
            { prefix: "/media/wants", label: t("media.tab_wants"), icon: Download },
            { prefix: "/media/favorites", label: t("media.tab_favorites"), icon: StarFilled },
            { prefix: "/media/flagged", label: t("media.tab_flagged"), icon: Select },
            { prefix: "/media/unseen", label: t("media.tab_unseen"), icon: View },
            { prefix: "/media/playlists", label: t("media.tab_playlists"), icon: List },
            { prefix: "/media/taste", label: t("media.tab_taste"), icon: Odometer },
          ]
        : [],
    )

    const active = (prefix: string, exact?: boolean) =>
      exact ? route.path === prefix : route.path === prefix || route.path.startsWith(`${prefix}/`)

    const link = (entry: NavEntry) => {
      const icon = h(entry.icon)
      return (
        <RouterLink
          key={entry.prefix}
          to={entry.prefix}
          class={["olm-nav-link", active(entry.prefix, entry.exact) && "is-active"]}
          title={entry.label}
        >
          <UiIcon class="olm-nav-icon">{icon}</UiIcon>
          <span class="olm-nav-label">{entry.label}</span>
        </RouterLink>
      )
    }

    return () => (
      <>
        <nav class="olm-nav">
          <div class="olm-nav-caption">{t("media.nav_browse")}</div>
          {browse.value.map(link)}

          {/* 游客态：私有资源不是「点进去会被弹回登录页的假入口」，而是一个明确的
              「这里需要登录」提示 —— 锁图标 + 悬停说明，点了直接去登录页并回跳媒体首页。
              登录后这一项消失（私有库自己会出现在下面的列表里）。 */}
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
            {/* 分组小标题 + 细线：把「浏览」与「我的」明确切开，一列十几项也能扫读。 */}
            <div class="olm-nav-sep" />
            <nav class="olm-nav-extra">
              <div class="olm-nav-caption">{t("media.nav_mine")}</div>
              {mine.value.map(link)}
            </nav>
          </>
        )}
      </>
    )
  },
})
