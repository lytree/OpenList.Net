import { computed, nextTick, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import { fsGet, fsList, fsSearch, type SearchNode } from "~/api/fs"
import { ObjType, type FsGetData, type Obj } from "~/api/types"
import { useSettingsStore } from "~/stores/settings"
import { filterObjs, paginate, PAGE_SIZES } from "~/utils/list"
import { pathDir, pathJoin, standardizePath } from "~/utils/path"

export type SortKey = "name" | "size" | "modified"
export type SortOrder = "asc" | "desc"

/** 目录状态机：一次进入路径只有这四种结局，UI 按状态渲染即可。 */
export type ViewState = "loading" | "folder" | "file" | "need-password" | "error"

/** 把站点设置里的每页条数收敛到 UI 能表达的取值域。 */
function resolvePageSize(raw: number): number {
  if (raw <= 0) return 0
  const sizes = PAGE_SIZES as readonly number[]
  return sizes.includes(raw) ? raw : PAGE_SIZES[0]
}

/**
 * 文件列表数据源。
 *
 * 与旧前端 `usePath` 的差异：
 * - **不缓存历史**（旧版有 path→objs 的 LRU 历史与滚动恢复）。先做正确性，
 *   M1 后续再按需要加回；否则一次性搬过来会有大量隐式状态难以对齐。
 * - **不做 fsGet/fsList 的「已知是目录」推测**，每次进入都先 fsGet 判定类型：
 *   多一次请求，但不会出现「把目录当文件渲染」的错判。
 * - 路径是 URL query 的唯一真源（`/?path=/a/b`），刷新/前进后退都自然正确。
 */
export function useFileList() {
  const route = useRoute()
  const router = useRouter()
  const settings = useSettingsStore()

  const path = computed(() => standardizePath(String(route.query.path ?? "/")))
  /** 搜索关键词是 URL 真源：从全局搜索/收藏等入口可直接带 `?q=` 到某个目录。 */
  const keyword = ref(String(route.query.q ?? ""))
  /** current=仅当前层；tree=当前目录及子目录；all=从站点根递归。 */
  const searchScope = ref<"current" | "tree" | "all">(
    route.query.scope === "current" || route.query.scope === "all" ? route.query.scope : "tree",
  )
  const searchResults = ref<Obj[]>([])
  const searchTotal = ref(0)
  const searchError = ref("")
  const searchDone = ref(false)
  let searchGeneration = 0
  let searchTimer: ReturnType<typeof setTimeout> | null = null
  const password = ref("")

  const state = ref<ViewState>("loading")
  const errorMessage = ref("")

  const objs = ref<Obj[]>([])
  const total = ref(0)
  const provider = ref("")
  const canWrite = ref(false)
  const canUpload = ref(false)
  const canMultipart = ref<boolean>()
  const readme = ref("")
  const current = ref<FsGetData | null>(null)
  /** 当前目录可用的直传工具（如 HttpDirect），供上传面板挑选通道。 */
  const directUploadTools = ref<string[] | undefined>(undefined)

  const sortKey = ref<SortKey>("name")
  const sortOrder = ref<SortOrder>("asc")

  /** 当前页（1 基）。搜索时是服务端页码，浏览时是客户端分页页码。 */
  const page = ref(1)
  /**
   * 每页条数：跟随站点设置 `default_page_size`（Public 设置，默认 30）。
   * 0 = 不分页 —— 与旧前端的语义一致，也留了一条「大目录一次看全」的逃生路径。
   * 站点配了候选之外的数字时回落到 30：分页器的 sizes 下拉只列候选，
   * 传一个不在候选里的值会让 Element Plus 显示空白。
   */
  const pageSize = ref(resolvePageSize(settings.getNumber("default_page_size", 30)))

  /**
   * 分页方式（设置 `pagination_type`，`all` / `pagination`）。
   *
   * `all` 时一次渲染全部条目（`paginate` 收到 pageSize=0 会原样返回），
   * 分页条也会因为 `pages === 1` 自动隐藏 —— 不用再给宿主加一个开关。
   * 上游默认值虽是 `all`，本仓库的种子给的是 `pagination` —— 接线前就是每页 30 条，
   * 换默认值等于升级后悄悄改掉用户看到的列表形态（E2E 的 B/ops 轮正是守这条）。
   */
  const paged = computed(() => settings.get("pagination_type") !== "all")

  /** 关键词非空时进入搜索模式；即使结果暂时为空，也不再显示“空目录”。 */
  const filtering = computed(() => (keyword.value ?? "").trim().length > 0)
  const searchLoading = ref(false)

  /** 普通目录在前端排序；搜索结果已由后端对完整命中集排序并分页。 */
  const sortedObjs = computed(() => {
    if (filtering.value) return searchResults.value
    const factor = sortOrder.value === "asc" ? 1 : -1
    return [...objs.value].sort((a, b) => {
      if (a.is_dir !== b.is_dir) return a.is_dir ? -1 : 1
      let diff = 0
      if (sortKey.value === "name") diff = a.name.localeCompare(b.name, "zh-CN")
      else if (sortKey.value === "size") diff = a.size - b.size
      else diff = Date.parse(a.modified) - Date.parse(b.modified)
      if (diff === 0) diff = a.name.localeCompare(b.name, "zh-CN")
      return diff * factor
    })
  })

  /**
   * 浏览模式再做一次当前层过滤；搜索结果已经由后端按关键词匹配，不能再过滤
   * （后端还可能匹配目录路径等扩展字段，二次按文件名过滤会把结果删掉）。
   */
  const filteredObjs = computed(() => {
    if (filtering.value) return sortedObjs.value
    const matched = filterObjs(sortedObjs.value, keyword.value)
    if (kindFilter.value === "all") return matched
    return matched.filter((obj) => obj.is_dir || obj.type === ObjType.IMAGE)
  })

  /** 搜索走服务端分页；普通目录保持一次取全量后的客户端排序/分页。 */
  const pagedObjs = computed(() => {
    if (filtering.value) {
      const size = paged.value ? pageSize.value : 0
      return {
        // 服务端已按页返回；这里不能再按当前页切片。
        items: filteredObjs.value,
        total: searchTotal.value,
        pages: size > 0 ? Math.max(1, Math.ceil(searchTotal.value / size)) : 1,
        page: page.value,
      }
    }
    return paginate(filteredObjs.value, page.value, paged.value ? pageSize.value : 0)
  })

  /** 供 UI 直接用：当前页的可见条目。 */
  const viewObjs = computed(() => pagedObjs.value.items)

  /**
   * 内容类型过滤。图墙视图下只保留「目录 + 图片」，
   * 并且**参与分页**——否则 46 项 / 每页 30 会把 5 张图摊到两页里，
   * 分页器写着「共 46 项」，用户看到的却只有 5 个格子。
   */
  const kindFilter = ref<"all" | "image">("all")

  const currentPath = ref("")
  function captureOrigin() {
    return {
      dir: path.value, keyword: keyword.value.trim(), scope: searchScope.value,
      page: page.value, pageSize: pageSize.value, sort: sortKey.value, order: sortOrder.value,
    }
  }

  function matchesOrigin(origin: ReturnType<typeof captureOrigin>) {
    return origin.dir === path.value && origin.keyword === keyword.value.trim() &&
      (!origin.keyword || origin.scope === searchScope.value)
  }

  let pendingOrigin: ReturnType<typeof captureOrigin> | undefined
  function rememberOrigin() {
    pendingOrigin = captureOrigin()
    return pendingOrigin
  }
  let loadSeq = 0
  /** 同目录切换时保留已加载的文件与路径，等新详情就绪再一起更新。 */
  async function load(force = false) {
    const seq = ++loadSeq
    const target = path.value
    if (force || state.value !== "file" || pathDir(currentPath.value) !== pathDir(target)) {
      state.value = "loading"
      current.value = null
    }
    errorMessage.value = ""

    const getResp = await fsGet(target, password.value)
    if (seq !== loadSeq) return
    if (getResp.code === 403) {
      state.value = "need-password"
      return
    }
    if (getResp.code !== 200) {
      errorMessage.value = getResp.message
      state.value = "error"
      return
    }

    const detail = getResp.data
    if (!detail.is_dir) {
      currentPath.value = target
      current.value = detail
      state.value = "file"
      return
    }

    // per_page = 0 表示「不分页」，一次取全量；M1 后续接设置里的 default_page_size 时再改。
    state.value = "loading"
    current.value = null
    const listResp = await fsList(target, password.value, 1, 0, force)
    if (seq !== loadSeq) return
    if (listResp.code === 403) {
      state.value = "need-password"
      return
    }
    if (listResp.code !== 200) {
      errorMessage.value = listResp.message
      state.value = "error"
      return
    }

    objs.value = listResp.data.content ?? []
    total.value = listResp.data.total ?? objs.value.length
    provider.value = listResp.data.provider
    canWrite.value = listResp.data.write
    canUpload.value = listResp.data.can_upload ?? listResp.data.write
    canMultipart.value = listResp.data.can_multipart
    // 后端在「没有任何 meta readme」时下发的是 null（不是空串），这里归一，
    // 免得下游每个消费点都要写 `?? ""`。
    readme.value = listResp.data.readme ?? ""
    directUploadTools.value = listResp.data.direct_upload_tools
    const origin = history.state?.fileOrigin ?? pendingOrigin
    pendingOrigin = undefined
    if (origin && matchesOrigin(origin)) {
      pageSize.value = resolvePageSize(origin.pageSize)
      sortKey.value = origin.sort
      sortOrder.value = origin.order
      // 在普通分页与搜索共用的监听器重置页码后，再定位到原页。
      await nextTick()
      if (seq !== loadSeq) return
      page.value = origin.page
    } else page.value = 1
    await nextTick()
    if (seq !== loadSeq) return
    const focus = route.query.focus
    if (typeof focus === "string" && paged.value && pageSize.value > 0) {
      const index = filteredObjs.value.findIndex(row => objPath(row) === focus)
      if (index >= 0) page.value = Math.floor(index / pageSize.value) + 1
    }
    state.value = "folder"
    if (filtering.value) void runSearch()
  }

  /** SearchNode 缺少 modified 时补空串，兼容普通 Obj 渲染。 */
  function toObj(node: SearchNode): Obj {
    const fullPath = node.path || pathJoin(node.parent || "/", node.name)
    return {
      ...node,
      path: fullPath,
      modified: node.modified ?? "",
      thumb: node.thumb ?? "",
    } as Obj
  }

  function searchRoot() {
    return searchScope.value === "all" ? "/" : path.value
  }

  async function runSearch() {
    const q = keyword.value.trim()
    if (!q || state.value !== "folder") return
    const generation = ++searchGeneration
    if (searchTimer) {
      clearTimeout(searchTimer)
      searchTimer = null
    }
    searchLoading.value = true
    searchDone.value = false
    searchError.value = ""
    try {
      const size = paged.value ? pageSize.value : 0
      const resp = await fsSearch(
        searchRoot(),
        q,
        password.value,
        0,
        page.value,
        // 0 在后端表示返回全部；分页模式使用当前每页条数。
        size || 0,
        searchScope.value !== "current",
        undefined,
        sortKey.value,
        sortOrder.value,
        kindFilter.value === "image",
      )
      if (generation !== searchGeneration) return
      if (resp.code === 403) {
        state.value = "need-password"
        return
      }
      if (resp.code !== 200) {
        searchError.value = resp.message
        searchResults.value = []
        searchTotal.value = 0
        return
      }
      const results = (resp.data?.content ?? []).map(toObj)
      searchTotal.value = resp.data?.total ?? results.length
      const last = size > 0 ? Math.max(1, Math.ceil(searchTotal.value / size)) : 1
      if (page.value > last) {
        page.value = last
        return
      }
      searchResults.value = results
      searchDone.value = true
    } catch (error) {
      if (generation !== searchGeneration) return
      searchError.value = (error as Error)?.message || "search failed"
      searchResults.value = []
      searchTotal.value = 0
    } finally {
      if (generation === searchGeneration) searchLoading.value = false
    }
  }

  function scheduleSearch() {
    if (searchTimer) clearTimeout(searchTimer)
    searchTimer = setTimeout(() => void runSearch(), 300)
  }

  function syncSearchQuery() {
    const q = keyword.value.trim()
    const scope = q && searchScope.value !== "tree" ? searchScope.value : undefined
    if (route.query.q === (q || undefined) && route.query.scope === scope) return
    void router.replace({
      path: route.path,
      query: {
        ...route.query,
        q: q || undefined,
        scope,
      },
    })
  }

  /** 进入新路径（写入 URL，由 watch 触发加载，保证「状态只跟 URL 走」）。 */
  function go(target: string, replace = false) {
    const next = standardizePath(target)
    const query = {
      ...route.query,
      path: next === "/" ? undefined : next,
      preview: undefined,
      // 打开结果后回到普通目录浏览，避免新目录仍带着原关键词显示搜索态。
      q: undefined,
      scope: undefined,
    }
    return replace ? router.replace({ path: route.path, query }) : router.push({ path: route.path, query })
  }

  function goUp() {
    const parent = path.value.split("/").slice(0, -1).join("/") || "/"
    return go(parent)
  }

  function toggleSort(key: SortKey) {
    if (sortKey.value === key) {
      sortOrder.value = sortOrder.value === "asc" ? "desc" : "asc"
    } else {
      sortKey.value = key
      sortOrder.value = "asc"
    }
  }

  /**
   * 打开一个条目。
   *
   * 文件也走 URL（`?path=/a/b.txt`），不另走一条「原地切状态」的分支：
   * 这样刷新/复制链接/前进后退都能回到同一个视图，且只保留一套类型判定逻辑。
   */
  function open(obj: Obj) {
    const target = obj.path || pathJoin(path.value, obj.name)
    return go(target)
  }

  /** 搜索结果可能来自任意子目录，所有文件操作都必须使用它自己的完整路径。 */
  function objPath(obj: Obj) {
    return obj.path || pathJoin(path.value, obj.name)
  }

  // 只依赖 path：密码提交/手动刷新走 load()，避免 watch 里再判断一次来源。
  // q 不随目录变化清空，因此「全部资源」搜索可以在跳转后保留关键词（go 会主动清除）。
  function resetSearch() {
    searchGeneration++
    searchDone.value = false
    searchLoading.value = false
    searchResults.value = []
    searchTotal.value = 0
    searchError.value = ""
    if (searchTimer) clearTimeout(searchTimer)
    searchTimer = null
  }
  watch(path, () => {
    resetSearch()
    page.value = 1
    void load()
  }, { immediate: true })

  // 浏览器前进/后退或外部入口改变 ?q= 时，同步回输入框与范围选择器。
  watch(
    () => route.query.q,
    (value) => {
      const next = String(value ?? "")
      if (next !== keyword.value) keyword.value = next
    },
  )
  watch(
    () => route.query.scope,
    (value) => {
      const next = value === "current" || value === "all" ? value : "tree"
      if (next !== searchScope.value) searchScope.value = next
    },
  )

  // 关键词 / 范围变化：回第 1 页、同步 URL 并防抖发起新搜索。
  watch([keyword, searchScope], () => {
    // 防抖窗口内旧请求可能先返回，不能把旧结果当成新关键词的命中。
    resetSearch()
    const wasFirstPage = page.value === 1
    if (!wasFirstPage) page.value = 1
    syncSearchQuery()
    // 从第 2 页回到第 1 页时 page watcher 会立即搜索；这里不再叠加防抖请求。
    if (filtering.value && wasFirstPage && state.value === "folder") scheduleSearch()
  })
  // 每页条数变化时回第 1 页；搜索需要按新的 pageSize 重新请求服务端。
  watch(pageSize, () => {
    page.value = 1
    if (filtering.value && state.value === "folder") scheduleSearch()
  })
  watch(page, (next, previous) => {
    if (next !== previous && filtering.value && state.value === "folder") void runSearch()
  })
  // 图墙过滤与排序在搜索时属于服务端查询条件；变化后回到第 1 页重新请求全集。
  watch([kindFilter, sortKey, sortOrder], () => {
    const wasFirstPage = page.value === 1
    if (!wasFirstPage) page.value = 1
    if (filtering.value && wasFirstPage && state.value === "folder") scheduleSearch()
  })
  watch(
    () => pagedObjs.value.page,
    (p) => {
      if (p !== page.value) page.value = p
    },
  )

  return {
    path,
    password,
    state,
    errorMessage,
    objs,
    sortedObjs,
    filteredObjs,
    pagedObjs,
    viewObjs,
    keyword,
    searchScope,
    searchLoading,
    searchError,
    searchDone,
    rememberOrigin,
    matchesOrigin,
    filtering,
    objPath,
    searchNow: runSearch,
    kindFilter,
    page,
    pageSize,
    paged,
    total,
    provider,
    canWrite,
    canUpload,
    canMultipart,
    readme,
    current,
    currentPath,
    directUploadTools,
    sortKey,
    sortOrder,
    load,
    /** 手动刷新：走 force，绕过后端目录缓存。 */
    refresh: () => load(true),
    go,
    goUp,
    open,
    toggleSort,
  }
}

/** 把 ObjType 映射成图标语义，供列表与网格共用。 */
export const objKind = (obj: Obj): "folder" | "video" | "audio" | "image" | "text" | "other" => {
  if (obj.is_dir) return "folder"
  switch (obj.type) {
    case ObjType.VIDEO:
      return "video"
    case ObjType.AUDIO:
      return "audio"
    case ObjType.IMAGE:
      return "image"
    case ObjType.TEXT:
      return "text"
    default:
      return "other"
  }
}
