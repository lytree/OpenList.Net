import { defineComponent, type PropType } from "vue"
import { UiCheckbox, UiDropdown, UiDropdownItem, UiDropdownMenu, UiIcon } from "~/ui"
import { MoreFilled } from "~/ui/icons"
import type { Obj } from "~/api/types"
import { formatTime, humanSize } from "~/utils/format"
import ThumbIcon from "~/components/ThumbIcon"
import FileName from "./FileName"
import type { RowAction } from "~/pages/home/rowActions"

/**
 * 手机端的文件列表（卡片行）。
 *
 * 为什么不用表格：列表模式的四列（名称/大小/时间/操作）在 390px 宽下必然横向溢出，
 * 表格内部滚动在触屏上既难发现也难操作。手机上改成「图标 + 名称 + 一行副信息 + 更多」，
 * 信息密度接近，全部可见，且每行高度撑到 48px 以上（触控目标下限）。
 *
 * 交互与表格严格对齐，保证切换视图不改肌肉记忆：
 * - 点行 = 打开（目录进入、文件进预览）；
 * - 左侧勾选框 = 选中，点它不会触发行点击；只有可写时才出现（与表格的 selection 列同条件）；
 * - 「更多」= 表格最后一列的下拉菜单，菜单项由父组件 `actions` 提供（唯一来源）；
 * - 长按/右键 = 与表格同一套菜单（父组件传 `contextmenu`）。
 */
export default defineComponent({
  name: "FileListRows",
  props: {
    objs: { type: Array as PropType<Obj[]>, default: () => [] },
    fullPath: Function as PropType<(obj: Obj) => string>,
    mediaLabel: Function as PropType<(obj: Obj) => string>,
    focused: Function as PropType<(obj: Obj) => boolean>,
    openMedia: Function as PropType<(obj: Obj) => void>,
    /** 已选中的行标识（普通目录为文件名，搜索结果为完整路径）。 */
    selected: { type: Array as PropType<string[]>, default: () => [] },
    selectable: { type: Boolean, default: true },
    /** 搜索态显示每个结果的真实父目录。 */
    showLocation: { type: Boolean, default: false },
    /** 行内菜单项。父组件按对象类型与权限算好后传入。 */
    actions: { type: Function as PropType<(obj: Obj) => RowAction[]>, required: true },
  },
  emits: {
    open: (_obj: Obj) => true,
    toggle: (_obj: Obj, _checked: boolean) => true,
    contextmenu: (_obj: Obj, _ev: MouseEvent) => true,
    action: (_command: string, _obj: Obj) => true,
  },
  setup(props, { emit }) {
    return () => (
      <div class="ol-rowlist">
        {props.objs.map((obj) => {
          const rowKey = obj.path || obj.name
          const checked = props.selected.includes(rowKey)
          const directory = obj.parent || (obj.path ? obj.path.slice(0, obj.path.lastIndexOf("/")) : "")
          return (
            <div
              key={rowKey}
              data-result-path={props.fullPath?.(obj) ?? obj.path} style={props.focused?.(obj) ? {outline:"2px solid var(--ol-primary)"} : undefined}
              tabindex={-1}
              class={{ "ol-row": true, "is-selected": checked }}
              onClick={() => emit("open", obj)}
              onContextmenu={(ev: MouseEvent) => {
                ev.preventDefault()
                ev.stopPropagation()
                emit("contextmenu", obj, ev)
              }}
            >
              {props.selectable && (
                <span class="ol-row-check" onClick={(ev: MouseEvent) => ev.stopPropagation()}>
                  <UiCheckbox
                    modelValue={checked}
                    onChange={(v: boolean) => emit("toggle", obj, v)}
                  />
                </span>
              )}
              <ThumbIcon class="ol-row-icon" obj={obj} size={36} iconSize={20} />
              <div class="ol-row-main">
                <div class="ol-row-name"><FileName obj={obj} />
                  {props.mediaLabel?.(obj) && <button type="button" class="ol-display-link" title={props.mediaLabel(obj)} onClick={e => {
                    e.stopPropagation()
                    props.openMedia?.(obj)
                  }}>{props.mediaLabel(obj)}</button>}</div>
                {props.showLocation && directory && (
                  <div class="ol-row-location" title={directory}>{directory}</div>
                )}
                <div class="ol-row-meta">
                  <span>{obj.is_dir ? "文件夹" : humanSize(obj.size)}</span>
                  <span class="ol-row-dot">·</span>
                  <span>{formatTime(obj.modified)}</span>
                </div>
              </div>
              <UiDropdown
                trigger="click"
                onCommand={(command: string) => emit("action", command, obj)}
                v-slots={{
                  default: () => (
                    <span
                      class="ol-row-more"
                      onClick={(ev: MouseEvent) => ev.stopPropagation()}
                    >
                      <UiIcon size={16}>
                        <MoreFilled />
                      </UiIcon>
                    </span>
                  ),
                  dropdown: () => (
                    <UiDropdownMenu>
                      {props.actions(obj).map((item) => (
                        <UiDropdownItem
                          key={item.command}
                          command={item.command}
                          divided={item.divided}
                          class={item.danger ? "is-danger" : undefined}
                        >
                          {item.label}
                        </UiDropdownItem>
                      ))}
                    </UiDropdownMenu>
                  ),
                }}
              />
            </div>
          )
        })}
      </div>
    )
  },
})
