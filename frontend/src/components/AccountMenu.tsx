import { defineComponent, ref } from "vue"
import { useRoute, useRouter } from "vue-router"

import {
  UiAvatar,
  UiButton,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiDropdown,
  UiDropdownItem,
  UiDropdownMenu,
  UiIcon,
  UiInput,
  toast,
} from "~/ui"
import { ArrowDown, FolderOpened, Setting, SwitchButton } from "~/ui/icons"
import { t } from "~/i18n"
import { updateMe } from "~/api/auth"
import { useUserStore } from "~/stores/user"

/** 当前完整路径作为登录回跳值；路由守卫会自行解码一次。 */
export function currentLoginRedirect(fullPath: string): string {
  return encodeURIComponent(fullPath)
}

/**
 * 媒体与文件外壳共用的账户菜单。
 *
 * 只负责账户命令与改密对话框；调用方通过 `navigate`/`logout` 收尾自己的抽屉状态，
 * 文件门面退出后仍回当前文件路径的登录页，媒体门面则回媒体登录页。
 */
export default defineComponent({
  name: "AccountMenu",
  props: {
    /** 手机抽屉等场景使用文字按钮，而不是顶栏的紧凑头像。 */
    drawer: { type: Boolean, default: false },
  },
  emits: ["navigate", "logout"],
  setup(props, { emit }) {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()

    const passwordVisible = ref(false)
    const password = ref("")
    const confirmPassword = ref("")
    const saving = ref(false)

    function closeSurface() {
      emit("navigate")
    }

    function openPassword() {
      closeSurface()
      password.value = ""
      confirmPassword.value = ""
      passwordVisible.value = true
    }

    async function logout() {
      closeSurface()
      await user.logout()
      emit("logout")
    }

    function command(command: string) {
      if (command === "password") openPassword()
      if (command === "logout") void logout()
      if (command === "files" || command === "manage") {
        closeSurface()
        void router.push(command === "files" ? "/files" : "/@manage")
      }
    }

    async function submitPassword() {
      if (password.value.length < 4) {
        toast.warning(t("global.password_too_short"))
        return
      }
      if (password.value !== confirmPassword.value) {
        toast.warning(t("global.password_mismatch"))
        return
      }
      saving.value = true
      try {
        const resp = await updateMe({ password: password.value })
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        passwordVisible.value = false
        toast.success(t("global.password_updated"))
      } finally {
        saving.value = false
      }
    }

    function login() {
      closeSurface()
      void router.push({
        name: "login",
        query: { redirect: currentLoginRedirect(route.fullPath) },
      })
    }

    return () => {
      if (!user.isLogin) {
        return (
          <UiButton type="primary" size={props.drawer ? "small" : "small"} onClick={login}>
            {t("login.login")}
          </UiButton>
        )
      }

      const items = () => (
        <UiDropdownMenu>
          <UiDropdownItem command="files">
            <UiIcon>
              <FolderOpened />
            </UiIcon>
            {t("media.tab_resources")}
          </UiDropdownItem>
          <UiDropdownItem command="manage">
            <UiIcon>
              <Setting />
            </UiIcon>
            {t("global.nav_manage")}
          </UiDropdownItem>
          <UiDropdownItem command="password" divided={true}>
            {t("global.change_password")}
          </UiDropdownItem>
          <UiDropdownItem command="logout" divided={true} class="is-danger">
            <UiIcon>
              <SwitchButton />
            </UiIcon>
            {t("global.logout")}
          </UiDropdownItem>
        </UiDropdownMenu>
      )

      return (
        <>
          {props.drawer ? (
            <div class="ol-account-drawer">
              <div class="ol-view-drawer-user">
                <UiAvatar size={28}>{(user.username || "?").slice(0, 1).toUpperCase()}</UiAvatar>
                <span class="ol-user-name">{user.username}</span>
              </div>
              <button type="button" class="ol-view-drawer-link" onClick={() => command("files")}>
                {t("media.tab_resources")}
              </button>
              <button type="button" class="ol-view-drawer-link" onClick={() => command("manage")}>
                {t("global.nav_manage")}
              </button>
              <button type="button" class="ol-view-drawer-link" onClick={openPassword}>
                {t("global.change_password")}
              </button>
              <button type="button" class="ol-view-drawer-link" onClick={() => void logout()}>
                {t("global.logout")}
              </button>
            </div>
          ) : (
            <UiDropdown
              trigger="click"
              onCommand={command}
              v-slots={{
                default: () => (
                  <button
                    type="button"
                    class="ol-account-trigger"
                    aria-label={user.username || t("global.nav_manage")}
                  >
                    <UiAvatar size={28}>
                      {(user.username || "?").slice(0, 1).toUpperCase()}
                    </UiAvatar>
                    <span class="ol-user-name">{user.username}</span>
                    <UiIcon size={12}>
                      <ArrowDown />
                    </UiIcon>
                  </button>
                ),
                dropdown: items,
              }}
            />
          )}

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
                      onKeydown={(event: KeyboardEvent) => {
                        if (event.key === "Enter") void submitPassword()
                      }}
                    />
                  </div>
                </UiDialogBody>
                <UiDialogFooter>
                  <UiDialogClose asChild>
                    <UiButton>{t("global.cancel")}</UiButton>
                  </UiDialogClose>
                  <UiButton loading={saving.value} onClick={() => void submitPassword()}>
                    {t("global.confirm")}
                  </UiButton>
                </UiDialogFooter>
              </UiDialogPopup>
            </UiDialogPortal>
          </UiDialog>
        </>
      )
    }
  },
})
