import { defineComponent } from "vue"
import { useNavDrawer } from "~/composables/useNavDrawer"
import { RouterLink, RouterView, useRoute, useRouter } from "vue-router"
import { UiButton, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon, UiTooltip } from "~/ui"
import { List, Menu, Moon, Sunny } from "~/ui/icons"
import { availableLanguages, locale, setLocale, t } from "~/i18n"
import { useSettingsStore } from "~/stores/settings"
import { useUserStore } from "~/stores/user"
import { useTheme } from "~/composables/useTheme"
import AccountMenu from "~/components/AccountMenu"

/** 资源库使用单列布局，目录导航由文件页的面包屑承担。 */
export default defineComponent({
  name: "FilesLayout",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()
    const user = useUserStore()
    const { isDark, toggle } = useTheme()

    /** 手机端汉堡抽屉：导航与账户操作收进这里，避免顶栏在窄屏挤崩。 */
    const { open: navOpen, panel, toggleDrawer } = useNavDrawer(767)

    async function onLogout() {
      navOpen.value = false
      // 退出后文件树立刻不可见（默认要登录）。登录回跳带上当前路径，重新登录后还能回到原目录。
      await router.push({
        name: "login",
        query: { redirect: encodeURIComponent(route.fullPath) },
      })
    }

    return () => (
      <div class="ol-view ol-mist-resources">
        <header class="ol-view-header">
          <div class="ol-view-header-inner">
            <UiButton
              class="ol-view-menu-btn"
              text={true}
              circle={true}
              aria-label={t("global.expand_nav")}
              aria-expanded={navOpen.value}
              aria-controls="ol-view-drawer-panel"
              onClick={toggleDrawer}
            >
              <UiIcon>
                <Menu />
              </UiIcon>
            </UiButton>

            <RouterLink to="/files" class="ol-view-brand" title={settings.siteTitle}>
              {settings.logo ? (
                <img class="ol-view-logo" src={settings.logo} alt={settings.siteTitle} />
              ) : (
                // 没配 logo 时旧前端会渲染一个空的 <img>（页头一片空白）。这里退化成
                // 「首字母方块 + 站点名」，至少有东西可点、站点身份也一目了然。
                <>
                  <span class="ol-view-logo-mark" aria-hidden="true"><UiIcon size={20}><List /></UiIcon></span>
                  <span class="ol-view-site">{settings.siteTitle}</span>
                </>
              )}
            </RouterLink>

            <span class="ol-mist-library-label">{t("media.tab_resources")}</span>

            <div class="ol-view-header-right">
              {(user.isLogin || settings.mediaGuestAccess) && (
                <RouterLink to="/media" class="ol-view-media-link" title={t("media.tab_libraries")}>
                  <span>{t("media.tab_libraries")}</span><span aria-hidden="true">↗</span>
                </RouterLink>
              )}
              <UiDropdown
                trigger="click"
                onCommand={(code: string) => setLocale(code)}
                v-slots={{
                  default: () => (
                    <UiButton text={true} size="small" class="ol-view-lang">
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

              <AccountMenu onLogout={() => void onLogout()} onNavigate={() => (navOpen.value = false)} />
            </div>
          </div>
        </header>

        <main class="ol-view-body">
          <div class="ol-view-inner">
            <RouterView />
          </div>
        </main>

        <footer class="ol-view-footer">
          <RouterLink to={user.isLogin ? "/@manage" : "/@login"}>
            {user.isLogin ? t("home.footer.manage") : t("login.login")}
          </RouterLink>
        </footer>

        {/* 手机端汉堡抽屉（断点见 styles/responsive.scss）。桌面端这两个节点 display:none。 */}
        <div
          class={["ol-view-drawer-mask", navOpen.value && "is-open"]}
          onClick={() => (navOpen.value = false)}
        />
        <aside id="ol-view-drawer-panel" ref={panel} class={["ol-view-drawer", navOpen.value && "is-open"]}>
          <div class="ol-view-drawer-section">{t("global.language")}</div>
          {availableLanguages.map((lang) => (
            <button
              key={lang.code}
              class="ol-view-drawer-link"
              onClick={() => {
                setLocale(lang.code)
                navOpen.value = false
              }}
              style={{
                border: "none",
                background:
                  lang.code === locale.value ? "var(--ol-brand-light-9)" : "transparent",
                color: lang.code === locale.value ? "var(--ol-brand)" : "var(--ol-text)",
                textAlign: "left",
                cursor: "pointer",
                font: "inherit",
              }}
            >
              {lang.name}
            </button>
          ))}

          <div class="ol-view-drawer-row" style={{ padding: "10px 12px" }}>
            <span style={{ fontSize: "14px", color: "var(--ol-text)" }}>{t("home.toolbar.toggle_theme")}</span>
            <UiButton text={true} circle={true} aria-label={t("home.toolbar.toggle_theme")} onClick={toggle}>
              <UiIcon>{isDark.value ? <Sunny /> : <Moon />}</UiIcon>
            </UiButton>
          </div>

          <div class="ol-view-drawer-sep" />

          {(user.isLogin || settings.mediaGuestAccess) && (
            <RouterLink class="ol-view-drawer-link" to="/media" onClick={() => (navOpen.value = false)}>
              {t("global.nav_media")}
            </RouterLink>
          )}
          <AccountMenu
            drawer={true}
            onLogout={() => void onLogout()}
            onNavigate={() => (navOpen.value = false)}
          />
        </aside>
      </div>
    )
  },
})
