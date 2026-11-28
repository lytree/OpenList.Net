import { defineComponent, ref } from "vue"
import { UiTree } from "~/ui"
import type { UiTreeNode } from "~/ui"
import { fsList } from "~/api/fs"
import { pathJoin } from "~/utils/path"

/**
 * 目录树（首页左侧导航）。
 *
 * 用自研 `UiTree` 取代 Element Plus 的 `ElTree`，行为约定保持不变：
 * - **懒加载**：只在展开时请求一层（进入挂载点就预拉整棵树会让 S3/网盘类驱动
 *   打出几十次 List 请求）；
 * - **只用 `fs/list` + `is_dir` 过滤**，不用 `fs/dirs`（后者一次返回深度 3 的全路径，
 *   且对根目录有 `force_root` 的管理员语义，做增量展开反而别扭）；
 * - **点击节点即导航**，箭头单独控制展开，避免「想展开却跳走」「想跳走却只是展开」。
 *
 * 深链定位（`?path=/a/b/c`）不手工遍历节点：把当前路径的祖先链交给
 * `expandedKeys`，`UiTree` 会合并它并在对应行挂载时自动补齐那一层子节点。
 */

/** 当前路径的祖先链（含自身），根恒为 "/"。 */
function ancestorKeys(path: string): string[] {
  const keys = ["/"]
  let cur = ""
  for (const seg of path.split("/").filter(Boolean)) {
    cur = `${cur}/${seg}`
    keys.push(cur)
  }
  return keys
}

export default defineComponent({
  name: "FolderTree",
  props: {
    current: { type: String, default: "/" },
    password: { type: String, default: "" },
  },
  emits: {
    navigate: (_path: string) => true,
  },
  setup(props, { emit }) {
    const loadError = ref("")

    async function loadChildren(node: UiTreeNode): Promise<UiTreeNode[]> {
      const resp = await fsList(node.key, props.password, 1, 0)
      if (resp.code !== 200) {
        loadError.value = resp.message
        return []
      }
      loadError.value = ""
      return (resp.data.content ?? [])
        .filter((obj) => obj.is_dir)
        .sort((a, b) => a.name.localeCompare(b.name, "zh-CN"))
        .map<UiTreeNode>((obj) => ({ key: pathJoin(node.key, obj.name), label: obj.name }))
    }

    return () => (
      <div class="ol-tree">
        <UiTree
          nodes={[{ key: "/", label: "/" }]}
          lazy={loadChildren}
          expandedKeys={ancestorKeys(props.current)}
          current={props.current}
          emptyText="暂无子目录"
          onNodeClick={(node: UiTreeNode) => emit("navigate", node.key)}
        />
        {loadError.value && <p class="ol-tree-error">{loadError.value}</p>}
      </div>
    )
  },
})
