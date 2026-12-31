import { computed, defineComponent } from "vue"
import { useNavDrawer } from "~/composables/useNavDrawer"
import { RouterLink, RouterView, useRoute, useRouter } from "vue-router"
import { UiButton, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon, UiTooltip } from "~/ui"
import {
  Coin,
  Collection,
  Delete,
  FolderOpened,
  HomeFilled,
  InfoFilled,
  List,
  Menu,
  Moon,
  Odometer,
  Search,
  Setting,
  Sunny,
  SwitchButton,
  User,
  VideoCamera,
} from "~/ui/icons"
import { availableLanguages, locale, setLocale, t } from "~/i18n"
import { useSettingsStore } from "~/stores/settings"
import { useUserStore } from "~/stores/user"
import { useTheme } from "~/composables/useTheme"

/**
 * 管理台外壳（复刻 OpenList-Frontend `pages/manage/index.tsx`）。
 *
 * 旧前端的管理台是**整页独立**的：顶部 64px 标题栏（左侧菜单按钮 + "管理" 标题，
 * 右侧退出登录），左侧 14rem 图标侧栏（阴影、可滚动、底部放语言/主题开关），
 * 右侧内容区独立滚动。它不套在浏览页的外壳里，也不显示 logo。
 *
 * **与旧前端的差别**（按需求收敛）：
 * - 侧栏底部收拢**两条跳转**：首页（`/media`，与站点根路径 `/` 的默认落地一致）、
 *   资源库（`/files`）。它们都是"离开管理台去看内容"，
 *   与上面那列管理模块不同类；原来的「首页 → /files」改名成资源库（落点本来就是文件树）。
 * - 语言 / 主题从侧栏底部搬到**右上角**：它们是"随手切一下"的全局开关，标题栏才是一直
 *   可见的那条；标题栏右侧不再重复放首页按钮（底部已有）。
 * - 不再提供外链「文档」（`https://doc.oplist.org`）：那一栏在自建部署里多半指向别人的
 *   站点，留着只会误导。
 *
 * 菜单顺序与图标对齐旧前端。
 */
type ModuleItem = {
  key: string
  path: string
  icon: unknown
}

type ModuleGroup = {
  /** 分组标题的 i18n 键后缀（`manage.sidemenu.groups.<key>`）。 */
  key: string
  items: ModuleItem[]
}

const GROUPS: ModuleGroup[] = [
  { key: "overview", items: [
    { key: "dashboard", path: "/@manage/dashboard", icon: Odometer },
  ] },
  { key: "site", items: [
    { key: "storages", path: "/@manage/storages", icon: Coin },
    { key: "indexes", path: "/@manage/indexes", icon: Search },
    { key: "metas", path: "/@manage/metas", icon: Collection },
  ] },
  { key: "content", items: [
    { key: "media", path: "/@manage/media", icon: VideoCamera },
    { key: "media-import", path: "/@manage/media-import", icon: FolderOpened },
    { key: "media-content-grade", path: "/@manage/media-content-grade", icon: Collection },
    { key: "media-policy", path: "/@manage/media-policy", icon: Setting },
    { key: "media-items", path: "/@manage/media-items", icon: Setting },
    { key: "media-review", path: "/@manage/media-review", icon: Setting },
    { key: "tags", path: "/@manage/tags", icon: Collection },
    { key: "stats", path: "/@manage/stats", icon: Odometer },
    { key: "media-cleanup", path: "/@manage/media-cleanup", icon: Delete },
  ] },
  { key: "automation", items: [
    { key: "tasks", path: "/@manage/tasks", icon: List },
    { key: "media-rss", path: "/@manage/media-rss", icon: Collection },
  ] },
  { key: "connections", items: [
    { key: "ftp", path: "/@manage/settings?group=10", icon: Setting },
  ] },
  { key: "ops", items: [
    { key: "settings", path: "/@manage/settings", icon: Setting },
    { key: "users", path: "/@manage/users", icon: User },
    { key: "backup-restore", path: "/@manage/backup-restore", icon: FolderOpened },
    { key: "plugins", path: "/@manage/plugins", icon: Coin },
    { key: "about", path: "/@manage/about", icon: InfoFilled },
  ] },
]

const MODULES = GROUPS.flatMap((group) => group.items)

export default defineComponent({
  name: "ManageLayout",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()
    const user = useUserStore()
    const { isDark, toggle } = useTheme()

    /** 窄屏（< 900px）下侧栏改为抽屉，点菜单项后自动收起。 */
    const { open: asideOpen, panel, toggleDrawer } = useNavDrawer()

    /**
     * 侧栏高亮项。子页面（如 `/@manage/media-cleanup`）不在 MODULES 里，
     * 直接拿 `route.path` 会让整个侧栏都没有选中态，所以按「最长前缀」归到父模块。
     */
    const activeModule = computed(() => {
      if (route.path === "/@manage/settings" && route.query.group === "10") return "/@manage/settings?group=10"
      const hit = MODULES
        .filter((m) => route.path === m.path || route.path.startsWith(m.path))
        .sort((a, b) => b.path.length - a.path.length)[0]
      return hit?.path ?? route.path
    })

    async function onLogout() {
      await user.logout()
      await router.push({ path: "/@login", query: { redirect: route.fullPath } })
    }

    const renderItem = (item: ModuleItem) => {
      const Icon = item.icon as typeof Setting
      return (
        <RouterLink
          to={item.path}
          class={["ol-manage-item", activeModule.value === item.path && "is-active"]}
          title={t(`manage.sidemenu.${item.key}`)}
        >
          <UiIcon class="ol-manage-item-icon">
            <Icon />
          </UiIcon>
          <span>{t(`manage.sidemenu.${item.key}`)}</span>
        </RouterLink>
      )
    }

    return () => (
      <div class="ol-manage">
        <header class="ol-manage-header">
          <div class="ol-manage-header-left">
            <UiButton
              class="ol-manage-burger"
              text={true}
              circle={true}
              aria-label={t("global.expand_nav")}
              aria-expanded={asideOpen.value}
              aria-controls="ol-manage-side-panel"
              onClick={toggleDrawer}
            >
              <UiIcon>
                <Menu />
              </UiIcon>
            </UiButton>
            <h1 class="ol-manage-title">
              <RouterLink to="/@manage">{t("manage.title")}</RouterLink>
            </h1>
            <span class="ol-manage-site">{settings.siteTitle}</span>
          </div>

          <div class="ol-manage-header-right">
            {/* 语言 / 主题：全局开关，跟着标题栏常驻。窄屏（≤600px）收起语言，主题留一枚图标。 */}
            <UiDropdown
              trigger="click"
              onCommand={(code: string) => setLocale(code)}
              v-slots={{
                default: () => (
                  <UiButton text={true} size="small" class="ol-manage-lang">
                    {availableLanguages.find((l) => l.code === locale.value)?.name ?? locale.value}
                  </UiButton>
                ),
                dropdown: () => (
                  <UiDropdownMenu>
                    {availableLanguages.map((lang) => (
                      <UiDropdownItem command={lang.code} disabled={lang.code === locale.value}>
                        {lang.name}
                      </UiDropdownItem>
                    ))}
                  </UiDropdownMenu>
                ),
              }}
            />
            <UiTooltip content={t("home.toolbar.toggle_theme")} placement="bottom">
              <UiButton text={true} circle={true} aria-label={t("home.toolbar.toggle_theme")} onClick={toggle}>
                <UiIcon>{isDark.value ? <Sunny /> : <Moon />}</UiIcon>
              </UiButton>
            </UiTooltip>
            <UiTooltip content={t("global.logout")} placement="bottom">
              <UiButton text={true} circle={true} aria-label={t("global.logout")} onClick={() => void onLogout()}>
                <UiIcon>
                  <SwitchButton />
                </UiIcon>
              </UiButton>
            </UiTooltip>
          </div>
        </header>

        <div class="ol-manage-body">
          {asideOpen.value && (
            <div class="ol-manage-scrim" onClick={() => (asideOpen.value = false)} />
          )}

          <aside id="ol-manage-side-panel" ref={panel} class={["ol-manage-side", asideOpen.value && "is-open"]}>
            <nav class="ol-manage-menu">
              {GROUPS.map((group) => (
                <div key={group.key} class="ol-manage-group">
                  <div class="ol-manage-group-title">
                    {t(`manage.sidemenu.groups.${group.key}`)}
                  </div>
                  {group.items.map(renderItem)}
                </div>
              ))}
            </nav>

            <div class="ol-manage-side-foot">
              {/* 侧栏底部的两条**跳转**（不是管理页）：首页去内容站落地页、资源库去文件树。
                  它们是同一个问题的几种视角 —— 「首页的聚合推荐」「磁盘上的原貌」；
                  也正因此不和上面的管理模块混成一列。首页指向 `/media`（与站点根路径 `/`
                  的默认落地一致），不是 `/@manage`。外链「文档」已移除。 */}
              <RouterLink to="/media" class="ol-manage-item" title={t("media.tab_home")}>
                <UiIcon class="ol-manage-item-icon">
                  <HomeFilled />
                </UiIcon>
                <span>{t("media.tab_home")}</span>
              </RouterLink>
              <RouterLink to="/files" class="ol-manage-item" title={t("media.tab_resources")}>
                <UiIcon class="ol-manage-item-icon">
                  <FolderOpened />
                </UiIcon>
                <span>{t("media.tab_resources")}</span>
              </RouterLink>
            </div>
          </aside>

          <main class="ol-manage-content">
            <RouterView />
          </main>
        </div>
      </div>
    )
  },
})
