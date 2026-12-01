import { computed, defineComponent, reactive, ref } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiButton, UiCheckbox, UiIcon, UiInput, UiTooltip, toast } from "~/ui"
import { Key, Moon, Sunny } from "~/ui/icons"
import { availableLanguages, locale, setLocale, t } from "~/i18n"
import { useSettingsStore } from "~/stores/settings"
import { LoginError, useUserStore } from "~/stores/user"
import { useTheme } from "~/composables/useTheme"
import { webauthnSupported } from "~/api"
import AuthBg from "~/components/AuthBg"

/**
 * 登录页（复刻旧前端 `pages/login/index.tsx`）。
 *
 * 版式：满屏色块背景 + 364px 白色卡片；卡片内是「logo + 标题」一行、填充式输入框、
 * 记住账号/忘记密码一行、Clear/Login 并排两个按钮、以游客身份浏览、底部语言+主题图标。
 *
 * 行为对齐旧前端：
 * - 默认走 `/auth/login/hash`（浏览器侧 sha256，密码明文不出网）。
 * - **验证码按需出现**：后端在缺 `otp_code` 时返回 402，这时才把输入框切成 TOTP，
 *   而不是一进页面就摆一个多数人用不到的输入框。
 * - `remember` 只记用户名，不记密码（旧版把密码写进 localStorage，属安全问题，不复刻）。
 * - 成功后回到 `?redirect=`，缺省回首页。
 */
export default defineComponent({
  name: "LoginPage",
  setup() {
    const router = useRouter()
    const route = useRoute()
    const settings = useSettingsStore()
    const user = useUserStore()
    const { isDark, toggle } = useTheme()

    const loading = ref(false)
    const passkeyLoading = ref(false)
    /** 后端说还要 TOTP，才把输入框切过去。 */
    const needOtp = ref(false)

    const form = reactive({
      username: localStorage.getItem("username") ?? "",
      password: "",
      otp: "",
      remember: localStorage.getItem("remember-pwd") === "true",
      useLdap: false,
    })

    const logoBroken = ref(false)
    const logo = computed(() => settings.logo)

    /** 解码一次，坏值原样返回（`decodeURIComponent("100%")` 会抛 URIError）。 */
    function safeDecode(value: string): string {
      try {
        return decodeURIComponent(value)
      } catch {
        return value
      }
    }

    function targetAfterLogin(): string {
      const redirect = route.query.redirect
      // 守卫传过来的是编码过一次的值（见 router.ts 的 loginRedirect）；老书签里也可能
      // 是裸路径（`%` 未转义），解码失败就按原样用，别让登录页因为一个坏参数白屏。
      const raw = typeof redirect === "string" ? safeDecode(redirect) : "/"
      // 只接受站内绝对路径，避免 ?redirect=https://evil 造成开放重定向。
      return raw.startsWith("/") && !raw.startsWith("//") ? raw : "/"
    }

    function persistRemember() {
      localStorage.setItem("remember-pwd", String(form.remember))
      if (form.remember) localStorage.setItem("username", form.username)
      else localStorage.removeItem("username")
    }

    async function submit() {
      if (loading.value) return
      if (!form.username.trim()) {
        toast.warning(t("login.username-tips"))
        return
      }
      if (!needOtp.value && !form.password) {
        toast.warning(t("login.password-tips"))
        return
      }

      loading.value = true
      try {
        await user.login(form.username, form.password, {
          otp_code: form.otp,
          useLdap: form.useLdap,
        })
        persistRemember()
        toast.success(t("login.success"))
        await router.replace(targetAfterLogin())
      } catch (error) {
        if (error instanceof LoginError && error.code === 402 && !needOtp.value) {
          needOtp.value = true
          toast.info(t("login.otp-tips"))
          return
        }
        toast.error((error as Error).message || "Login failed")
      } finally {
        loading.value = false
      }
    }

    function clear() {
      if (needOtp.value) form.otp = ""
      else {
        form.username = ""
        form.password = ""
      }
    }

    async function loginWithPasskey() {
      if (!form.username) {
        toast.warning(t("login.username-tips"))
        return
      }
      passkeyLoading.value = true
      try {
        await user.loginWithPasskey(form.username)
        persistRemember()
        toast.success(t("login.success"))
        await router.replace(targetAfterLogin())
      } catch (error) {
        toast.error((error as Error).message || "Passkey login failed")
      } finally {
        passkeyLoading.value = false
      }
    }

    /**
     * 游客此刻能落脚的门面（设置 → 访问控制）。
     *
     * 两个开关是独立的：媒体默认开、首页默认关，管理员也可能两个都关（纯私有站点）。
     * 都关时站点没有任何「游客可看」的页面，登录页就不该再摆「以游客身份浏览」这个按钮 ——
     * 点了只会被守卫原样弹回来，看起来像页面坏了。
     */
    const guestEntry = computed(() => {
      if (settings.mediaGuestAccess) return "/media"
      if (settings.homeGuestAccess) return "/files"
      return ""
    })

    /**
     * 游客进不去的媒体路径（与 `router.ts` 里 `requiresAuth: true` 的页面一一对应）。
     * 「以游客身份浏览」按钮据此决定落点，避免把游客送进一个会被守卫原样弹回登录页的地址。
     */
    const PRIVATE_MEDIA_PREFIXES = [
      "/media/watch-later",
      "/media/history",
      "/media/playlists",
      "/media/taste",
    ]

    function guestCanOpen(path: string): boolean {
      if (path.startsWith("/@manage")) return false
      if (path.startsWith("/files")) return settings.homeGuestAccess
      if (path.startsWith("/media")) {
        // 想看 / 历史 / 播放列表 / 口味 / 任务中心是「按用户」的数据，
        // 「允许游客浏览媒体」这个开关管不到它们（与路由 meta.requiresAuth 同一份名单）。
        if (PRIVATE_MEDIA_PREFIXES.some((prefix) => path.startsWith(prefix))) return false
        return settings.mediaGuestAccess
      }
      return Boolean(guestEntry.value)
    }

    async function browseAsGuest() {
      await user.logout()
      // `?redirect=` 指向游客进不去的地方时落回「当前还开着的门面」，
      // 别再把人送进一个会被守卫弹回来的页面（来回死循环）。
      const target = targetAfterLogin()
      await router.replace(guestCanOpen(target) ? target : guestEntry.value || "/@login")
    }

    return () => (
      <div class="ol-auth">
        <form
          class="ol-auth-card"
          onSubmit={(e: Event) => {
            e.preventDefault()
            void submit()
          }}
        >
          <div class="ol-auth-head">
            {logo.value && !logoBroken.value ? (
              <img
                class="ol-auth-logo"
                src={logo.value}
                alt=""
                onError={() => (logoBroken.value = true)}
              />
            ) : (
              <span class="ol-auth-mark">{(settings.siteTitle || "O").slice(0, 1)}</span>
            )}
            <h1 class="ol-auth-title">
              {t("login.login_to")} {settings.siteTitle}
            </h1>
          </div>

          {!needOtp.value ? (
            <>
              <UiInput
                v-model={form.username}
                name="username"
                placeholder={t("login.username-tips")}
                autocomplete="username"
              />
              <UiInput
                v-model={form.password}
                name="password"
                type="password"
                placeholder={t("login.password-tips")}
                autocomplete="current-password"
                showPassword={true}
                onKeydown={(e: Event | KeyboardEvent) => {
                  if ((e as KeyboardEvent).key === "Enter") void submit()
                }}
              />
              <div class="ol-auth-row">
                <UiCheckbox v-model={form.remember} label={t("login.remember")} />
                <a class="ol-auth-forget" href={t("login.forget_url")} target="_blank" rel="noopener">
                  {t("login.forget")}
                </a>
              </div>
            </>
          ) : (
            <UiInput
              v-model={form.otp}
              name="otp"
              placeholder={t("login.otp-tips")}
              maxlength={6}
              autofocus={true}
              onInput={(value: string) => {
                // 6 位满了直接提交，和旧前端一致（少点一次按钮）
                if (/^\d{6}$/.test(value)) void submit()
              }}
              onKeydown={(e: Event | KeyboardEvent) => {
                if ((e as KeyboardEvent).key === "Enter") void submit()
              }}
            />
          )}

          <div class="ol-auth-actions">
            {!needOtp.value && (
              <UiButton class="ol-auth-btn" onClick={clear}>
                {t("login.clear")}
              </UiButton>
            )}
            <UiButton class="ol-auth-btn" type="primary" loading={loading.value} onClick={submit}>
              {t("login.login")}
            </UiButton>
          </div>

          {settings.ldapEnabled && (
            <UiCheckbox v-model={form.useLdap} class="ol-auth-ldap">
              {/* 管理员在「LDAP 设置」里填了提示文案就用它，未填回退多语言默认值 */}
              {settings.ldapLoginTips || t("login.ldap_tips")}
            </UiCheckbox>
          )}

          {guestEntry.value && (
            <UiButton class="ol-auth-btn is-ghost" onClick={() => void browseAsGuest()}>
              {t("login.use_guest")}
            </UiButton>
          )}

          <div class="ol-auth-foot">
            <UiTooltip content={t("home.toolbar.switch_lang")} placement="top">
              <UiButton
                text={true}
                circle={true}
                onClick={() => {
                  const index = availableLanguages.findIndex((l) => l.code === locale.value)
                  setLocale(availableLanguages[(index + 1) % availableLanguages.length]?.code ?? "en")
                }}
              >
                {locale.value.toUpperCase()}
              </UiButton>
            </UiTooltip>
            <UiTooltip content={t("home.toolbar.toggle_theme")} placement="top">
              <UiButton text={true} circle={true} onClick={toggle}>
                <UiIcon>{isDark.value ? <Sunny /> : <Moon />}</UiIcon>
              </UiButton>
            </UiTooltip>
            {settings.webauthnEnabled && webauthnSupported() && (
              <UiTooltip content="Passkey" placement="top">
                <UiButton text={true} circle={true} loading={passkeyLoading.value} onClick={() => void loginWithPasskey()}>
                  <UiIcon>
                    <Key />
                  </UiIcon>
                </UiButton>
              </UiTooltip>
            )}
          </div>
        </form>
        <AuthBg />
      </div>
    )
  },
})
