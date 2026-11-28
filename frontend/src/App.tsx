import { defineComponent } from "vue"
import { RouterView } from "vue-router"
import { useBrandColor } from "~/composables/useBrandColor"
import { useSettingsStore } from "~/stores/settings"

/**
 * 应用根：只做两件事
 * 1. 把站点品牌色注入成 --ol-brand 系列变量（自研 ui 的 --ui-primary 跟着它走）；
 * 2. 渲染 RouterView（布局由路由表承担：媒体 MediaLayout、文件 FilesLayout、登录页 blank）。
 *
 * 原先这里还包了一层 `ElConfigProvider` 同步 Element Plus 的组件内文案；
 * 组件库已全部迁到 src/ui，不再需要语言包注入。
 */
export default defineComponent({
  name: "App",
  setup() {
    const settings = useSettingsStore()
    useBrandColor(() => settings.mainColor)

    return () => <RouterView />
  },
})
