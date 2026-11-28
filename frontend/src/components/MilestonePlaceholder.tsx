import { defineComponent, type PropType } from "vue"
import { UiCard, UiEmpty, UiTag } from "~/ui"
import { t } from "~/i18n"

/**
 * 里程碑占位页。
 *
 * 存在的意义不是「凑一个页面」，而是让侧边导航与路由表在 M0 就完整：
 * 导航项点击后落到明确的「属于哪个里程碑」而不是 404 或白屏。
 *
 * 用 `UiEmpty` 取代 `ElResult`：占位页要表达的就是「这里还没有内容」，
 * 换成组件库自带的空状态后，插图、标题、副标题与全站其它空状态是同一套视觉。
 */
export default defineComponent({
  name: "MilestonePlaceholder",
  props: {
    title: { type: String, required: true },
    milestone: { type: String, required: true },
    points: { type: Array as PropType<string[]>, default: () => [] },
  },
  setup(props) {
    return () => (
      <UiCard shadow="never">
        <UiEmpty title={props.title} description={t("global.under_construction")} imageSize={96}>
          {{
            action: () => (
              <div style={{ display: "flex", flexDirection: "column", gap: "8px", alignItems: "center" }}>
                <UiTag type="warning" size="large">
                  {props.milestone}
                </UiTag>
                {props.points.length > 0 && (
                  <ul style={{ textAlign: "left", margin: 0, paddingLeft: "18px", color: "var(--ol-text-secondary)", fontSize: "13px" }}>
                    {props.points.map((p) => (
                      <li>{p}</li>
                    ))}
                  </ul>
                )}
              </div>
            ),
          }}
        </UiEmpty>
      </UiCard>
    )
  },
})
