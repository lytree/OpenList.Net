import { computed, defineComponent, ref, watch } from "vue"
import { RouterLink, RouterView, useRoute, useRouter } from "vue-router"
import { ElAvatar, ElDropdown, ElDropdownItem, ElDropdownMenu, ElTooltip } from "element-plus"
import { UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogClose, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiIcon, UiInput, toast } from "~/ui"
import { ArrowDown, Menu, Moon, Sunny, SwitchButton } from "@element-plus/icons-vue"
import { availableLanguages, locale, setLocale, t } from "~/i18n"
import { updateMe } from "~/api/auth"
import { useSettingsStore } from "~/stores/settings"
import { useUserStore } from "~/stores/user"
import { useTheme } from "~/composables/useTheme"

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
 * 深链直达；反向同理，媒体左栏里也不再挂「资源库」，文件树的入口只在管理台
 * （`layouts/ManageLayout` 的「看内容」组）与直接地址。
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
      await user.logout()
      // 退出后文件树立刻不可见（默认要登录）。这里不再落媒体首页 —— 文件门面不引流
      // 媒体，直接把登录页摆在面前；`redirect` 带上当前路径，重新登录后还能回到原目录。
      await router.push({ name: "login", query: { redirect: loginRedirect(route.fullPath) } })
    }

    /** 登录回跳参数：与 router.ts 里的同名逻辑同口径（自己再编一次）。 */
    function loginRedirect(fullPath: string): string {
      return encodeURIComponent(fullPath)
    }

    function onUserCommand(command: string) {
      if (command === "logout") void onLogout()
      if (command === "manage") void router.push("/@manage")
      if (command === "password") {
        navOpen.value = false
        password.value = ""
        confirmPassword.value = ""
        passwordVisible.value = true
      }
    }

    /** 文件门面的账户菜单只做「改自己的密码」；管理台另有「用户管理」页（只放行编辑）。 */
    const passwordVisible = ref(false)
    const password = ref("")
    const confirmPassword = ref("")
    const passwordSaving = ref(false)

    async function submitPassword() {
      if (password.value.length < 4) {
        toast.warning(t("global.password_too_short"))
        return
      }
      if (password.value !== confirmPassword.value) {
        toast.warning(t("global.password_mismatch"))
        return
      }
      passwordSaving.value = true
      const resp = await updateMe({ password: password.value })
      passwordSaving.value = false
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      passwordVisible.value = false
      toast.success(t("global.password_updated"))
    }

    function goManage() {
      navOpen.value = false
      void router.push("/@manage")
    }

    return () => (
      <div class="ol-view">
        <header class="ol-view-header el-header">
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

            {/* 文件门面的顶栏不再挂任何板块链接：品牌之后直接是右侧功能区。 */}
            <div class="ol-view-header-right">
              <ElDropdown
                trigger="click"
                onCommand={(code: string) => setLocale(code)}
                v-slots={{
                  default: () => (
                    <UiButton text={true} size="small" class="ol-view-lang">
                      {availableLanguages.find((l) => l.code === locale.value)?.name ?? locale.value}
                    </UiButton>
                  ),
                  dropdown: () => (
                    <ElDropdownMenu>
                      {availableLanguages.map((lang) => (
                        <ElDropdownItem command={lang.code} disabled={lang.code === locale.value}>
                          {lang.name}
                        </ElDropdownItem>
                      ))}
                    </ElDropdownMenu>
                  ),
                }}
              />

              <ElTooltip content={t("home.toolbar.toggle_theme")} placement="bottom">
                <UiButton text={true} circle={true} onClick={toggle}>
                  <UiIcon>{isDark.value ? <Sunny /> : <Moon />}</UiIcon>
                </UiButton>
              </ElTooltip>

              {user.isLogin ? (
                <ElDropdown
                  trigger="click"
                  onCommand={onUserCommand}
                  v-slots={{
                    default: () => (
                      <span class="ol-user">
                        <ElAvatar size={26}>
                          {(user.username || "?").slice(0, 1).toUpperCase()}
                        </ElAvatar>
                        <span class="ol-user-name">{user.username}</span>
                        <UiIcon size={12}>
                          <ArrowDown />
                        </UiIcon>
                      </span>
                    ),
                    dropdown: () => (
                      <ElDropdownMenu>
                        <ElDropdownItem command="manage">{t("global.nav_manage")}</ElDropdownItem>
                        <ElDropdownItem command="password">
                          {t("global.change_password")}
                        </ElDropdownItem>
                        <ElDropdownItem command="logout" divided={true}>
                          <UiIcon>
                            <SwitchButton />
                          </UiIcon>
                          {t("global.logout")}
                        </ElDropdownItem>
                      </ElDropdownMenu>
                    ),
                  }}
                />
              ) : (
                <UiButton
                  type="primary"
                  size="small"
                  onClick={() => router.push({ name: "login", query: { redirect: encodeURIComponent(route.fullPath) } })}
                >
                  {t("login.login")}
                </UiButton>
              )}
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
                  lang.code === locale.value ? "var(--el-color-primary-light-9)" : "transparent",
                color: lang.code === locale.value ? "var(--el-color-primary)" : "var(--ol-text)",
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

          {user.isLogin ? (
            <>
              <div class="ol-view-drawer-user">
                <ElAvatar size={28}>
                  {(user.username || "?").slice(0, 1).toUpperCase()}
                </ElAvatar>
                <span class="ol-user-name">{user.username}</span>
              </div>
              {user.isLogin && (
                <div class="ol-view-drawer-link" onClick={goManage}>
                  {t("global.nav_manage")}
                </div>
              )}
              <div
                class="ol-view-drawer-link"
                onClick={() => {
                  navOpen.value = false
                  password.value = ""
                  confirmPassword.value = ""
                  passwordVisible.value = true
                }}
              >
                {t("global.change_password")}
              </div>
              <div class="ol-view-drawer-link" onClick={() => void onLogout()}>
                {t("global.logout")}
              </div>
            </>
          ) : (
            <UiButton
              type="primary"
              onClick={() => {
                navOpen.value = false
                void router.push({ name: "login", query: { redirect: encodeURIComponent(route.fullPath) } })
              }}
            >
              {t("login.login")}
            </UiButton>
          )}
        </aside>

        <UiDialog
          open={passwordVisible.value}
          onOpenChange={(open: boolean) => (passwordVisible.value = open)}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "360px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("global.change_password")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-col">
                  <UiInput
                    modelValue={password.value}
                    type="password"
                    showPassword={true}
                    placeholder={t("global.new_password")}
                    data-autofocus=""
                    onUpdate:modelValue={(value: string) => (password.value = value)}
                  />
                  <UiInput
                    modelValue={confirmPassword.value}
                    type="password"
                    showPassword={true}
                    placeholder={t("global.confirm_password")}
                    onUpdate:modelValue={(value: string) => (confirmPassword.value = value)}
                  />
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("global.cancel")}</UiButton>
                </UiDialogClose>
                <UiButton
                  variant="default"
                  loading={passwordSaving.value}
                  onClick={() => void submitPassword()}
                >
                  {t("global.confirm")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      </div>
    )
  },
})
