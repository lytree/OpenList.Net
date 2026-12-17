import { computed, defineComponent, onMounted, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiEmpty, toast } from "~/ui"
import {
  mediaBatchStates,
  mediaListFavorites,
  mediaListFlagged,
  mediaListUnseen,
  mediaUpdateState,
  type MediaItem,
} from "~/api/media"
import MediaGrid from "~/components/MediaGrid"
import FilePager from "~/pages/home/Pager"
import { t } from "~/i18n"

/**
 * 「收藏 / 已标记 / 未看」三个个人视图共用一页组件 ——
 * `/media/favorites`、`/media/flagged` 与 `/media/unseen`。
 *
 * 三页在结构上完全一致（分页海报墙 + 收藏星标 + 移出动作），差别只有数据源、
 * 标题与空态文案；复制三份意味着以后改卡片行为要同步改三处，所以按路由名切换数据源。
 *
 * 「未看」是唯一一条**否定式**查询（基于「没有看过记录」），所以它不带移除操作：
 * 取消未看只能去点「标为已看」，那是详情页的语义。
 */

const PAGE_SIZE = 30

type StateKind = "favorite" | "flagged" | "unseen"

export default defineComponent({
  name: "MediaStateListPage",
  setup() {
    const route = useRoute()
    const router = useRouter()

    const kind = computed<StateKind>(() =>
      route.name === "media-unseen"
        ? "unseen"
        : route.name === "media-favorites"
          ? "favorite"
          : "flagged",
    )
    const items = ref<MediaItem[]>([])
    const favoriteIds = ref<Set<number>>(new Set())
    const total = ref(0)
    const page = ref(1)
    const loading = ref(false)

    async function load() {
      loading.value = true
      try {
        const resp =
          kind.value === "unseen"
            ? await mediaListUnseen(page.value, PAGE_SIZE)
            : kind.value === "favorite"
              ? await mediaListFavorites(page.value, PAGE_SIZE)
              : await mediaListFlagged(page.value, PAGE_SIZE)
        if (resp.code !== 200) {
          items.value = []
          total.value = 0
          return
        }
        items.value = resp.data?.content ?? []
        total.value = resp.data?.total ?? 0

        // 收藏星标要单独问：标记/未看清单里的条目可能早就收藏过，
        // 空心的星会让人以为「这里和收藏状态不一致」。
        const states = await mediaBatchStates(items.value.map((item) => item.id))
        if (states.code === 200) {
          favoriteIds.value = new Set(
            (states.data ?? [])
              .filter((state) => state.favorite)
              .map((state) => state.item_id),
          )
        }
      } finally {
        loading.value = false
      }
    }

    onMounted(() => void load())
    watch(kind, () => {
      page.value = 1
      void load()
    })

    const pages = computed(() => Math.max(1, Math.ceil(total.value / PAGE_SIZE)))

    async function toggleFavorite(item: MediaItem) {
      // 收藏页里所有条目本来就是收藏的：点星等于取消收藏，直接把卡片移出列表。
      if (kind.value === "favorite" && favoriteIds.value.has(item.id)) {
        void removeFromList(item, { favorite: false })
        return
      }
      const next = !favoriteIds.value.has(item.id)
      const set = new Set(favoriteIds.value)
      if (next) set.add(item.id)
      else set.delete(item.id)
      favoriteIds.value = set
      const resp = await mediaUpdateState(item.id, { favorite: next })
      if (resp.code !== 200) {
        const rollback = new Set(favoriteIds.value)
        if (next) rollback.delete(item.id)
        else rollback.add(item.id)
        favoriteIds.value = rollback
      }
    }

    /**
     * 从当前清单里移出：写回对应的个人状态后本地先删，失败再整页重取。
     *
     * 收藏与已标记共用这一条路径 —— 两者的差别只有 patch 字段与文案。
     */
    async function removeFromList(item: MediaItem, patch: { favorite: boolean } | { flagged: boolean }) {
      const before = items.value
      const beforeTotal = total.value
      items.value = items.value.filter((row) => row.id !== item.id)
      total.value = Math.max(0, total.value - 1)
      const resp = await mediaUpdateState(item.id, patch)
      if (resp.code !== 200) {
        items.value = before
        total.value = beforeTotal
        toast.error(resp.message)
        return
      }
      const set = new Set(favoriteIds.value)
      set.delete(item.id)
      favoriteIds.value = set
      if (items.value.length === 0 && page.value > 1) page.value -= 1
      else await load()
    }

    /** 当前页的标题与空态文案（三页各自一套）。 */
    const titleOf = () =>
      kind.value === "unseen"
        ? t("media.tab_unseen")
        : kind.value === "favorite"
          ? t("media.tab_favorites")
          : t("media.tab_flagged")
    const emptyOf = () =>
      kind.value === "unseen"
        ? t("media.no_unseen")
        : kind.value === "favorite"
          ? t("media.no_favorites")
          : t("media.no_flagged")
    /** 卡片左上角的「移出」按钮：未看没有这个概念，不渲染。 */
    const removeLabelOf = () =>
      kind.value === "unseen"
        ? ""
        : kind.value === "favorite"
          ? t("media.unfavorite")
          : t("media.unflag")

    return () => (
      <div class="ol-media">
        <div class="ol-media-toolbar">
          <div class="ol-media-title-row">
            <span class="ol-media-page-title">{titleOf()}</span>
            <span class="ol-media-page-sub">{t("media.item_count", { count: total.value })}</span>
          </div>
        </div>

        {items.value.length === 0 && !loading.value ? (
          <UiEmpty description={emptyOf()} />
        ) : (
          <>
            <MediaGrid
              onChanged={() => void load()}
              items={items.value}
              favoriteIds={[...favoriteIds.value]}
              removeLabel={removeLabelOf()}
              onOpen={(item: MediaItem) =>
                void router.push({ name: "media-item", params: { id: item.id } })
              }
              onFavorite={(item: MediaItem) => void toggleFavorite(item)}
              onRemove={(item: MediaItem) =>
                void removeFromList(
                  item,
                  kind.value === "favorite" ? { favorite: false } : { flagged: false },
                )
              }
            />
            <FilePager
              page={page.value}
              pageSize={PAGE_SIZE}
              total={total.value}
              pages={pages.value}
              onUpdate:page={(p: number) => {
                page.value = p
                void load()
              }}
            />
          </>
        )}
      </div>
    )
  },
})
