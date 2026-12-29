import { defineComponent } from "vue"
import { RouterLink, useRoute } from "vue-router"
import { t } from "~/i18n"
import { useSettingsStore } from "~/stores/settings"
import { useUserStore } from "~/stores/user"

export default defineComponent({
  name: "LibraryTabs",
  setup() {
    const route = useRoute()
    const settings = useSettingsStore()
    const user = useUserStore()
    const tab = (path: string, label: string) => (
      <RouterLink to={path} aria-current={route.path.startsWith(path) ? "location" : undefined}>
        {label}
      </RouterLink>
    )
    return () => (
      <nav class="ol-library-tabs">
        {(user.isLogin || settings.homeGuestAccess) && tab("/files", t("media.tab_resources"))}
        {(user.isLogin || settings.mediaGuestAccess) && tab("/media", t("media.tab_libraries"))}
      </nav>
    )
  },
})
