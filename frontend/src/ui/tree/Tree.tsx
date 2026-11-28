import { computed, defineComponent, h, inject, provide, reactive, ref, watch } from "vue"
import type { Component, InjectionKey, PropType, Ref, VNode } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { ChevronDownIcon, ChevronRightIcon } from "../lib/icons"
import "./tree.scss"

/**
 * Tree —— base-ui 的树形结构形态 + shadcn/ui 的视觉。
 *
 * 只服务一个真实场景（文件首页左侧的目录树），所以刻意保持小：
 * 懒加载一层、展开/收起、选中高亮、键盘方向键。没有拖拽、多选、过滤。
 *
 *   <UiTree
 *     nodes={[{ key: "/", label: "/" }]}
 *     lazy={(node) => fsList(node.key).then(toNodes)}
 *     expandedKeys={ancestorKeys(current)}
 *     current={current}
 *     onNodeClick={(node) => router.push(node.key)}
 *   />
 *
 * `expandedKeys` 是「受控的展开集合」：传入的键会被合并进内部集合
 * （不会移除用户手动展开的项），深链定位时把祖先链整段传进来即可。
 */

export interface UiTreeNode {
  key: string
  label: string
  /** 叶子节点不显示展开箭头、也不会触发 lazy。 */
  leaf?: boolean
  data?: unknown
}

interface TreeContext {
  expanded: Set<string>
  loading: Set<string>
  children: Map<string, UiTreeNode[]>
  current: Ref<string>
  expandOnClick: boolean
  toggle: (node: UiTreeNode) => void
  ensureLoaded: (node: UiTreeNode) => Promise<void>
  select: (node: UiTreeNode) => void
  root: Ref<HTMLElement | null>
}

const TREE_KEY: InjectionKey<TreeContext> = Symbol("UiTree")

// 递归组件：显式标成 Component，否则 TS 会在「初始值里引用自身」时报隐式 any。
const TreeRow: Component = defineComponent({
  name: "UiTreeRow",
  props: {
    node: { type: Object as PropType<UiTreeNode>, required: true },
    depth: { type: Number, default: 0 },
  },
  setup(props) {
    const ctx = inject(TREE_KEY, null)
    if (!ctx) throw new Error("[ui] UiTreeRow 必须放在 UiTree 内")
    const tree: TreeContext = ctx

    const open = computed(() => tree.expanded.has(props.node.key))
    const loading = computed(() => tree.loading.has(props.node.key))
    const children = computed(() => tree.children.get(props.node.key) ?? [])

    // 展开态一变化就补加载：包括「由 expandedKeys 预置的祖先链」——
    // 这样深链进来时不用手工逐层请求。
    watch(
      open,
      (value) => {
        if (value) void tree.ensureLoaded(props.node)
      },
      { immediate: true },
    )

    function siblings(): HTMLElement[] {
      return Array.from(
        tree.root.value?.querySelectorAll<HTMLElement>(".ui-tree__row") ?? [],
      )
    }

    function onKeydown(event: KeyboardEvent) {
      const list = siblings()
      const index = list.indexOf(event.currentTarget as HTMLElement)

      switch (event.key) {
        case "ArrowRight":
          event.preventDefault()
          if (!props.node.leaf && !open.value) tree.toggle(props.node)
          else if (list[index + 1]) (list[index + 1] as HTMLElement).focus()
          break
        case "ArrowLeft":
          event.preventDefault()
          if (open.value) tree.toggle(props.node)
          else {
            // 回到父行：DOM 顺序里前面最近的一个更浅缩进的节点
            for (let i = index - 1; i >= 0; i -= 1) {
              if (Number(list[i].dataset.depth ?? 0) < props.depth) {
                list[i].focus()
                break
              }
            }
          }
          break
        case "ArrowDown":
          event.preventDefault()
          list[index + 1]?.focus()
          break
        case "ArrowUp":
          event.preventDefault()
          list[index - 1]?.focus()
          break
        case "Enter":
        case " ":
          event.preventDefault()
          tree.select(props.node)
          break
        default:
          break
      }
    }

    return (): VNode => {
      const node = props.node
      const isCurrent = tree.current.value === node.key
      const isOpen = open.value

      const chevron = node.leaf
        ? h("span", { class: "ui-tree__chevron-placeholder", "aria-hidden": "true" })
        : h(
            "button",
            {
              type: "button",
              class: cn("ui-tree__chevron", isOpen && "is-open", loading.value && "is-loading"),
              tabindex: -1,
              "aria-label": isOpen ? "收起" : "展开",
              onClick: (event: MouseEvent) => {
                event.stopPropagation()
                tree.toggle(node)
              },
            },
            [h(isOpen ? ChevronDownIcon : ChevronRightIcon)],
          )

      return h("div", { class: "ui-tree__node", "data-slot": "tree-node" }, [
        h(
          "div",
          {
            class: cn("ui-tree__row", isCurrent && "is-active"),
            role: "treeitem",
            tabindex: isCurrent ? 0 : -1,
            "aria-selected": isCurrent ? "true" : "false",
            "aria-expanded": node.leaf ? undefined : isOpen ? "true" : "false",
            "data-depth": String(props.depth),
            "data-key": node.key,
            "data-state": isCurrent ? "selected" : "unselected",
            style: { paddingLeft: `${props.depth * 14 + 6}px` },
            onClick: () => {
              tree.select(node)
              if (tree.expandOnClick && !node.leaf) tree.toggle(node)
            },
            onKeydown,
          },
          [chevron, h("span", { class: "ui-tree__label" }, node.label)],
        ),
        isOpen && children.value.length > 0
          ? h(
              "div",
              { role: "group", class: "ui-tree__group" },
              children.value.map((child) => h(TreeRow, { key: child.key, node: child, depth: props.depth + 1 })),
            )
          : null,
      ])
    }
  },
})

export const UiTree = defineComponent({
  name: "UiTree",
  inheritAttrs: false,
  props: {
    nodes: { type: Array as PropType<UiTreeNode[]>, default: () => [] },
    /** 预置展开的键（深链祖先链）；只增不减。 */
    expandedKeys: { type: Array as PropType<string[]>, default: () => [] },
    /** 当前选中节点。 */
    current: { type: String, default: "" },
    /** 懒加载子节点；一次只请求被展开的那一层。 */
    lazy: { type: Function as PropType<(node: UiTreeNode) => Promise<UiTreeNode[]>>, default: undefined },
    /** 点击整行即展开（默认只选中，箭头负责展开）。 */
    expandOnClickNode: { type: Boolean, default: false },
    emptyText: { type: String, default: "暂无数据" },
  },
  emits: ["node-click"],
  setup(props, { attrs, slots, emit }) {
    const root = ref<HTMLElement | null>(null)
    const expanded = reactive(new Set<string>(props.expandedKeys))
    const loading = reactive(new Set<string>())
    const children = reactive(new Map<string, UiTreeNode[]>())
    const current = computed(() => props.current)

    watch(
      () => props.expandedKeys,
      (keys) => {
        for (const key of keys) expanded.add(key)
      },
      { immediate: true, deep: true },
    )

    async function ensureLoaded(node: UiTreeNode) {
      if (!props.lazy || node.leaf) return
      if (children.has(node.key) || loading.has(node.key)) return
      loading.add(node.key)
      try {
        children.set(node.key, await props.lazy(node))
      } catch {
        children.set(node.key, [])
      } finally {
        loading.delete(node.key)
      }
    }

    function toggle(node: UiTreeNode) {
      if (node.leaf) return
      if (expanded.has(node.key)) expanded.delete(node.key)
      else {
        expanded.add(node.key)
        void ensureLoaded(node)
      }
    }

    function select(node: UiTreeNode) {
      emit("node-click", node)
    }

    provide(TREE_KEY, {
      expanded,
      loading,
      children,
      current,
      expandOnClick: props.expandOnClickNode,
      toggle,
      ensureLoaded,
      select,
      root,
    })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      return h(
        "div",
        {
          ...rest,
          ref: root,
          role: "tree",
          class: cn("ui-tree", attrsClass),
          "data-slot": "tree",
        },
        props.nodes.length === 0
          ? [h("div", { class: "ui-tree__empty" }, props.emptyText)]
          : props.nodes.map((node) => h(TreeRow, { key: node.key, node, depth: 0 })),
      )
    }
  },
})

export default UiTree
