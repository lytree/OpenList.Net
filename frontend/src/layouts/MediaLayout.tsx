import PlaybackQueue, { clearQueue } from "~/components/PlaybackQueue"
import { defineComponent, onMounted, onUnmounted, ref } from "vue"
import { useNavDrawer } from "~/composables/useNavDrawer"
import { RouterLink, RouterView, useRoute, useRouter } from "vue-router"
import { UiButton, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon, UiTooltip } from "~/ui"
import { Film, FolderOpened, Fold, Expand, HomeFilled, List, Menu, Moon, Search, Setting, Sunny, User } from "~/ui/icons"
import AccountMenu from "~/components/AccountMenu"
import TaskCenterPopover from "~/components/TaskCenterPopover"
import { availableLanguages, locale, setLocale, t } from "~/i18n"
import { useSettingsStore } from "~/stores/settings"
import { useUserStore } from "~/stores/user"
import { useTheme } from "~/composables/useTheme"
import MediaNav from "~/pages/media/MediaNav"

/**
 * 媒体门面的外壳（版式参照 Peach）。
 *
 * 与文件门面（`FilesLayout`）**完全独立**：不同的组件、不同的导航、不同的守卫。
 * 理由见 `router.ts` 顶部注释 —— 媒体对游客开放、文件要登录，把两者塞进同一个布局，
 * 每一处都要判断「我现在在哪个门面」，而且游客会在公开页面上看到一个自己进不去的
 * 「文件」入口。
 *
 * **形式**（`peach-mitao/peach` 的壳）：**左侧常驻竖导航 + 右侧宽幅内容**。左栏顶上放品牌，
 * 下面是一列图标 + 文字的栏目（「浏览 / 我的」两组），底部是资源库与管理台入口；
 * 内容区顶部只有一条轻量工具条（搜索 / 语言 / 主题）。这样排的理由是媒体侧的栏目最多
 * （首页 / 媒体库 / 演员 / 片商 / 系列 / 搜索，登录后还有想看 / 关注 / 观看历史 / 待下载 /
 * 收藏 / 已标记 / 未看 / 播放列表 / 口味），横排到十项时必然退化成一条要横向滑动的截断列表；竖排则一直挂在那儿，
 * 海报墙也不用再让出顶部一整条的高度。
 *
 * **账户入口**：媒体与文件门面共用 `AccountMenu`。游客看到登录按钮；登录后可从顶栏
 * 进入资源库/管理台、修改密码或退出。媒体侧的管理台与资源库入口也保留在左栏底部。
 * 窄屏（≤900px）左栏收成抽屉，工具条左侧出现汉堡键。
 */
export default defineComponent({
  name: "MediaLayout",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()
    const user = useUserStore()
    const { isDark, toggle } = useTheme()

    /** 窄屏抽屉开合。换页自动收起，否则点完导航抽屉还盖着内容。 */
    const { open: navOpen, panel, toggleDrawer } = useNavDrawer()

    /** 退出后立即离开需要个人数据的页面，不能等下一个 401 才由全局守卫处理。 */
    async function onLogout() {
      clearQueue()
      navOpen.value = false
      await router.push({
        name: "login",
        query: { redirect: encodeURIComponent(route.fullPath) },
      })
    }

    /**
     * 桌面左栏折叠（224px ↔ 64px）。
     *
     * 折叠状态写进 localStorage：海报墙用户希望「进来就是宽的」，每次刷新都回弹成
     * 展开态等于白折。窄屏（≤900px）左栏是抽屉，折叠类不生效（见 media-shell.scss）。
     */
    const COLLAPSE_KEY = "ol.rail.collapsed"
    const collapsed = ref(localStorage.getItem(COLLAPSE_KEY) === "1")
    function toggleRail() {
      collapsed.value = !collapsed.value
      localStorage.setItem(COLLAPSE_KEY, collapsed.value ? "1" : "0")
    }

    /**
     * Ctrl/⌘+K → 全局搜索。
     *
     * 监听挂在 window 上而不是某个输入框：这是「任何页面都能唤起」的快捷键，
     * 在播放页 / 详情页也要生效。输入框里按组合键同样拦截（浏览器默认行为是
     * 聚焦地址栏一类，与站内搜索冲突）。
     */
    function onKeydown(event: KeyboardEvent) {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "k") {
        event.preventDefault()
        void router.push({ name: "media-search" })
      }
    }
    onMounted(() => window.addEventListener("keydown", onKeydown))
    onUnmounted(() => window.removeEventListener("keydown", onKeydown))

    return () => (
      <div class={["olm-shell", collapsed.value && "is-collapsed"]}>
        {/* 窄屏抽屉的遮罩：桌面端 display:none（断点见 styles/media-shell.scss）。 */}
        <div
          class={["olm-side-mask", navOpen.value && "is-open"]}
          onClick={() => (navOpen.value = false)}
        />

          <header class="olm-header">
            <div class="olm-header-inner">
              <UiButton
                class="olm-menu-btn"
                text={true}
                circle={false}
                aria-label={t("global.expand_nav")}
                aria-expanded={navOpen.value}
                aria-controls="olm-side-panel"
                onClick={toggleDrawer}
              >
                <UiIcon>
                  <Menu />
                </UiIcon>
              </UiButton>

              {/* 窄屏左栏是抽屉，品牌在这条工具条上补一份（桌面隐藏）。 */}
              <RouterLink to="/media" class="olm-header-brand olm-mist-brand" title={settings.siteTitle}>{settings.logo ? <img class="olm-logo" src={settings.logo} alt={settings.siteTitle} /> : <><span class="olm-mist-logo-mark" aria-hidden="true"><UiIcon size={20}><List /></UiIcon></span><span class="olm-mist-site">{settings.siteTitle}</span></>}</RouterLink>
              <button type="button" class="olm-mist-rail-toggle olm-rail-toggle" title={collapsed.value ? t("global.expand_nav") : t("global.collapse_nav")} aria-label={collapsed.value ? t("global.expand_nav") : t("global.collapse_nav")} aria-expanded={!collapsed.value} onClick={toggleRail}><UiIcon>{collapsed.value ? <Expand /> : <Fold />}</UiIcon></button>
              <span class="olm-mist-library-label">{t("media.tab_libraries")}</span>

              {/* 全局搜索的常驻入口：左栏里也有「搜索」，但那条要滚到底部才看得到；
                  这里给一枚带快捷键提示的搜索键，桌面上正好填住工具条左半边的空白。 */}
              <button
                type="button"
                class="olm-search-trigger"
                title={t("media.search")}
                onClick={() => router.push({ name: "media-search" })}
              >
                <UiIcon>
                  <Search />
                </UiIcon>
                <span class="olm-search-label">{t("media.search")}</span>
                <kbd class="olm-search-kbd">Ctrl K</kbd>
              </button>

              <div class="olm-actions">
                <UiDropdown
                  trigger="click"
                  onCommand={(code: string) => setLocale(code)}
                  v-slots={{
                    default: () => (
                      <UiButton text={true} size="small" class="olm-lang">
                        {availableLanguages.find((l) => l.code === locale.value)?.name ??
                          locale.value}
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
                  <UiButton text={true} circle={true} aria-label={t("home.toolbar.toggle_theme")} onClick={toggle} class="olm-icon-btn">
                    <UiIcon>{isDark.value ? <Sunny /> : <Moon />}</UiIcon>
                  </UiButton>
                </UiTooltip>

                <PlaybackQueue />
                {user.isLogin && <TaskCenterPopover />}
                <AccountMenu onLogout={() => void onLogout()} onNavigate={() => (navOpen.value = false)} />
              </div>
            </div>
          </header>

        <aside id="olm-side-panel" ref={panel} class={["olm-side", navOpen.value && "is-open"]}>
          <div class="olm-side-head">
            <RouterLink to="/media" class="olm-brand" title={settings.siteTitle}>
              {settings.logo ? (
                <img class="olm-logo" src={settings.logo} alt={settings.siteTitle} />
              ) : (
                <>
                  <span class="olm-logo-mark">{(settings.siteTitle || "O").slice(0, 1)}</span>
                  <span class="olm-site">{settings.siteTitle}</span>
                </>
              )}
            </RouterLink>
            <button
              type="button"
              class="olm-rail-toggle"
              title={collapsed.value ? t("global.expand_nav") : t("global.collapse_nav")}
              aria-label={collapsed.value ? t("global.expand_nav") : t("global.collapse_nav")}
              onClick={toggleRail}
            >
              <UiIcon>{collapsed.value ? <Expand /> : <Fold />}</UiIcon>
            </button>
          </div>

          <div class="olm-side-scroll">
            <MediaNav />
          </div>

          {(user.isLogin || settings.homeGuestAccess) && (
            <div class="olm-side-foot">
              {/* 底部放两条跳转：资源库（`/files`，回磁盘看原貌）在上，管理（`/@manage`，
                  改配置）在下。它们都不是媒体导航里的「栏目」，所以不和左栏那列内容混排。 */}
              <RouterLink to="/files" class="olm-side-link" title={t("media.tab_resources")}>
                <UiIcon class="olm-nav-icon">
                  <FolderOpened />
                </UiIcon>
                <span class="olm-nav-label">{t("media.tab_resources")}</span>
              </RouterLink>
              {user.isLogin && (
                <RouterLink to="/@manage" class="olm-side-link" title={t("global.nav_manage")}>
                  <UiIcon class="olm-nav-icon">
                    <Setting />
                  </UiIcon>
                  <span class="olm-nav-label">{t("global.nav_manage")}</span>
                </RouterLink>
              )}
            </div>
          )}
        </aside>

        <div class="olm-main">


          <main class="olm-body">
            <RouterView />
          </main>

          <footer class="olm-footer">
            <span class="olm-footer-brand">{settings.siteTitle}</span>
            {user.isLogin && <>
              <span class="olm-footer-sep">·</span>
              <RouterLink to="/@manage">{t("media.footer_manage")}</RouterLink>
            </>}
          </footer>
          <nav class="olm-dock" aria-label={t("media.nav_browse")}>
            <RouterLink to="/media" exactActiveClass="is-current">
              <UiIcon><HomeFilled /></UiIcon>{t("media.tab_home")}
            </RouterLink>
            <RouterLink to="/media/library" exactActiveClass="is-current">
              <UiIcon><Film /></UiIcon>{t("media.tab_libraries")}
            </RouterLink>
            {(user.isLogin || settings.homeGuestAccess) && (
              <RouterLink to="/files"><UiIcon><FolderOpened /></UiIcon>{t("media.nav_files")}</RouterLink>
            )}
            {user.isLogin && (
              <button type="button" aria-controls="olm-side-panel" aria-expanded={navOpen.value}
                class={{ "is-current": /^\/media\/(watch-later|history|favorites|playlists|wants|flagged|unseen|taste)(\/|$)/.test(route.path) }}
                onClick={(event) => toggleDrawer(event, ".olm-nav-extra a")}>
                <UiIcon><User /></UiIcon>{t("media.nav_mine")}
              </button>
            )}
          </nav>
        </div>
      </div>
    )
  },
})
