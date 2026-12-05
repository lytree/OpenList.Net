import { computed, defineComponent, ref, watch } from "vue"
import { RouterLink, RouterView, useRoute, useRouter } from "vue-router"
import { UiButton, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon, UiTooltip } from "~/ui"
import { Menu, Moon, Sunny } from "~/ui/icons"
import { availableLanguages, locale, setLocale, t } from "~/i18n"
import { useSettingsStore } from "~/stores/settings"
import { useUserStore } from "~/stores/user"
import { useTheme } from "~/composables/useTheme"
import AccountMenu from "~/components/AccountMenu"

/**
 * 文件门面的外壳（原来的 `BasicLayout`）。
 *
 * 复刻 OpenList-Frontend 的 `pages/home` 布局：顶部一条 ~44px 的 logo 栏，下面是
 * **居中定宽**的内容列（`min(99%, 980px)`），最后是仅含「管理 / 登录」入口的页脚。
 * 导航（面包屑）、操作按钮和批量选择条都是浮在内容之上的小挂件，不占版面 ——
 * 文件浏览器的主视觉必须是列表本身。
 *
 * **与媒体门面（`MediaLayout`）完全隔离**：本布局里**没有任何通往 `/media` 的入口**，
 * 顶栏只留 logo / 语言 / 主题 / 账户。文件树是需要登录的私人门面，媒体是对外的公开
 * 门面，两者的导航语义不同 —— 把「媒体」摆进文件页的顶栏，等于在管理界面里塞一个
 * 内容消费入口，只会让人误以为两者是同一个板块的兄弟页面。媒体门面仍可通过 `/media`
 * 深链直达；反向同理，媒体左栏只在底部给一个「资源库」跳转（`/files`），文件树的主要
 * 入口仍在管理台（`layouts/ManageLayout` 的「看内容」组）与直接地址。
 */
export default defineComponent({
  name: "FilesLayout",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()
    const user = useUserStore()
    const { isDark, toggle } = useTheme()

    const wide = computed(() => route.meta.wide === true)

    /** 手机端汉堡抽屉：导航与账户操作收进这里，避免顶栏在窄屏挤崩。 */
    const navOpen = ref(false)
    watch(() => route.fullPath, () => (navOpen.value = false))

    async function onLogout() {
      navOpen.value = false
      // 退出后文件树立刻不可见（默认要登录）。登录回跳带上当前路径，重新登录后还能回到原目录。
      await router.push({
        name: "login",
        query: { redirect: encodeURIComponent(route.fullPath) },
      })
    }

    return () => (
      <div class="ol-view">
        <header class="ol-view-header">
          <div class="ol-view-header-inner">
            <UiButton
              class="ol-view-menu-btn"
              text={true}
              circle={true}
              onClick={() => (navOpen.value = !navOpen.value)}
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
                  <span class="ol-view-logo-mark">{(settings.siteTitle || "O").slice(0, 1)}</span>
                  <span class="ol-view-site">{settings.siteTitle}</span>
                </>
              )}
            </RouterLink>

            <RouterLink to="/media" class="ol-view-media-link">
              <UiIcon>
                <Menu />
              </UiIcon>
              <span>{t("global.nav_media")}</span>
            </RouterLink>

            <div class="ol-view-header-right">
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
                <UiButton text={true} circle={true} onClick={toggle}>
                  <UiIcon>{isDark.value ? <Sunny /> : <Moon />}</UiIcon>
                </UiButton>
              </UiTooltip>

              <AccountMenu onLogout={() => void onLogout()} onNavigate={() => (navOpen.value = false)} />
            </div>
          </div>
        </header>

        <main class={["ol-view-body", wide.value && "is-wide"]}>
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
        <aside class={["ol-view-drawer", navOpen.value && "is-open"]}>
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
            <UiButton text={true} circle={true} onClick={toggle}>
              <UiIcon>{isDark.value ? <Sunny /> : <Moon />}</UiIcon>
            </UiButton>
          </div>

          <div class="ol-view-drawer-sep" />

          <RouterLink class="ol-view-drawer-link" to="/media" onClick={() => (navOpen.value = false)}>
            {t("global.nav_media")}
          </RouterLink>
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
