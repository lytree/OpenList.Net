import { computed, defineComponent, onMounted, ref } from "vue"
import { useRoute, useRouter } from "vue-router"
import {
  UiButton,
  UiCheckbox,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiEmpty,
  UiIcon,
  UiInput,
  UiSelect,
  UiSelectOption,
  confirm,
  toast,
} from "~/ui"
import { Plus } from "~/ui/icons"
import {
  mediaBatchStates,
  mediaCreateTag,
  mediaDeleteTag,
  mediaListTagItems,
  mediaListTags,
  mediaMergeTags,
  mediaUpdateState,
  type MediaItem,
  type MediaTagSummary,
} from "~/api/media"
import MediaGrid from "~/components/MediaGrid"
import FilePager from "~/pages/home/Pager"
import { t } from "~/i18n"

/**
 * 标签管理页 —— `/@manage/tags`（管理台「内容」组）。
 *
 * 标签是横向分类（不归属某个库），这一页同时承担三件事：
 * 1. 看全部标签及可见条目数；
 * 2. 新建 / 删除 / 多选合并（合并只迁关联，不动条目本身）；
 * 3. 点标签名就地展开该标签下的海报墙（避免跳到另一个列表页再选一次）。
 *
 * 建 / 删 / 合并改的是全站共享的分类体系，属于内容治理，因此入口在管理台，
 * 不在媒体门面的「我的」分组（那里只放个人状态）。
 */

const PAGE_SIZE = 30

export default defineComponent({
  name: "MediaTagsPage",
  setup() {
    const router = useRouter()
    const route = useRoute()

    const tags = ref<MediaTagSummary[]>([])
    const loading = ref(true)
    const keyword = ref("")
    /** 多选合并的选中集合（标签 id）。 */
    const selected = ref<number[]>([])

    const newTag = ref("")
    const creating = ref(false)

    const mergeDialog = ref(false)
    /** 0 表示「用下面的名称新建一个目标标签」。 */
    const mergeTargetId = ref(0)
    const mergeName = ref("")
    const merging = ref(false)

    /** 正在浏览的标签；null 表示没展开。 */
    const activeTag = ref<MediaTagSummary | null>(null)
    const items = ref<MediaItem[]>([])
    const favoriteIds = ref<Set<number>>(new Set())
    const total = ref(0)
    const page = ref(1)
    const itemsLoading = ref(false)

    const filtered = computed(() => {
      const kw = keyword.value.trim().toLowerCase()
      return kw ? tags.value.filter((tag) => tag.name.toLowerCase().includes(kw)) : tags.value
    })

    const pages = computed(() => Math.max(1, Math.ceil(total.value / PAGE_SIZE)))

    async function load() {
      loading.value = true
      try {
        const resp = await mediaListTags()
        tags.value = resp.code === 200 ? (resp.data ?? []) : []
        if (resp.code !== 200) toast.error(resp.message)
        // 选中的标签可能已被删除 / 合并掉，重取后清掉失效项。
        const alive = new Set(tags.value.map((tag) => tag.id))
        selected.value = selected.value.filter((id) => alive.has(id))
        if (activeTag.value && !alive.has(activeTag.value.id)) closeTag()
      } finally {
        loading.value = false
      }
    }

    onMounted(async () => {
      await load()
      // 全局搜索的标签结果带着 `?tag=<id>` 跳进来：直接展开该标签，省一次点击。
      const wanted = Number(route.query.tag ?? 0)
      if (!wanted) return
      const tag = tags.value.find((row) => row.id === wanted)
      if (tag) await openTag(tag)
    })

    function toggleSelect(tag: MediaTagSummary) {
      selected.value = selected.value.includes(tag.id)
        ? selected.value.filter((id) => id !== tag.id)
        : [...selected.value, tag.id]
    }

    async function createTag() {
      const name = newTag.value.trim()
      if (!name) return
      creating.value = true
      try {
        const resp = await mediaCreateTag(name)
        if (resp.code !== 200) {
          toast.error(resp.message || t("global.failed"))
          return
        }
        newTag.value = ""
        toast.success(t("media.tag_created"))
        await load()
      } finally {
        creating.value = false
      }
    }

    async function deleteTag(tag: MediaTagSummary) {
      const ok = await confirm({
        title: t("media.delete"),
        description: t("media.confirm_delete_tag", { name: tag.name, count: tag.item_count }),
        danger: true,
        confirmText: t("media.delete"),
        cancelText: t("media.cancel"),
      })
      if (!ok) return
      const resp = await mediaDeleteTag(tag.id)
      if (resp.code !== 200) {
        toast.error(resp.message || t("global.failed"))
        return
      }
      toast.success(t("media.tag_deleted"))
      await load()
    }

    function openMerge() {
      if (selected.value.length < 2) return
      mergeTargetId.value = selected.value[0] ?? 0
      mergeName.value = ""
      mergeDialog.value = true
    }

    async function confirmMerge() {
      if (selected.value.length < 2) return
      const name = mergeName.value.trim()
      if (mergeTargetId.value === 0 && !name) {
        toast.warning(t("media.tag_name_required"))
        return
      }
      merging.value = true
      try {
        const resp = await mediaMergeTags({
          source_ids: selected.value,
          target_id: mergeTargetId.value || undefined,
          name: mergeTargetId.value ? undefined : name,
        })
        if (resp.code !== 200) {
          toast.error(resp.message || t("global.failed"))
          return
        }
        toast.success(t("media.tags_merged", { name: resp.data?.name ?? name }))
        mergeDialog.value = false
        selected.value = []
        if (activeTag.value) closeTag()
        await load()
      } finally {
        merging.value = false
      }
    }

    async function openTag(tag: MediaTagSummary) {
      activeTag.value = tag
      page.value = 1
      await loadTagItems()
    }

    function closeTag() {
      activeTag.value = null
      items.value = []
      total.value = 0
      favoriteIds.value = new Set()
    }

    async function loadTagItems() {
      const tag = activeTag.value
      if (!tag) return
      itemsLoading.value = true
      try {
        const resp = await mediaListTagItems(tag.id, page.value, PAGE_SIZE)
        if (resp.code !== 200) {
          items.value = []
          total.value = 0
          toast.error(resp.message)
          return
        }
        items.value = resp.data?.content ?? []
        total.value = resp.data?.total ?? 0

        // 收藏星标单独问一次：标签页里也要看得出哪些已经收藏过。
        const states = await mediaBatchStates(items.value.map((item) => item.id))
        if (states.code === 200) {
          favoriteIds.value = new Set(
            (states.data ?? []).filter((state) => state.favorite).map((state) => state.item_id),
          )
        }
      } finally {
        itemsLoading.value = false
      }
    }

    async function toggleFavorite(item: MediaItem) {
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

    return () => (
      <div class="ol-manage-page">
        <div class="ol-media-toolbar">
          <div class="ol-media-title-row">
            <span class="ol-media-page-title">{t("media.tab_tags")}</span>
            <span class="ol-media-page-sub">{t("media.tag_count", { count: tags.value.length })}</span>
          </div>
        </div>

        <div class="ol-tags-panel">
          <div class="ol-tags-toolbar">
            <UiInput
              modelValue={keyword.value}
              size="sm"
              placeholder={t("media.tag_search_placeholder")}
              onUpdate:modelValue={(value: string) => (keyword.value = value)}
            />
            <span class="ol-tags-spacer" />
            <UiInput
              modelValue={newTag.value}
              size="sm"
              placeholder={t("media.tag_name_placeholder")}
              onUpdate:modelValue={(value: string) => (newTag.value = value)}
              onKeydown={(event: KeyboardEvent) => {
                if (event.key === "Enter" && !event.isComposing) void createTag()
              }}
            />
            <UiButton size="small" loading={creating.value} onClick={createTag}>
              <UiIcon>
                <Plus />
              </UiIcon>
              {t("media.add_tag")}
            </UiButton>
            <UiButton
              size="small"
              type="primary"
              disabled={selected.value.length < 2}
              onClick={openMerge}
            >
              {t("media.merge_tags")} ({selected.value.length})
            </UiButton>
          </div>

          {loading.value ? (
            <div class="ol-dialog-hint">{t("global.loading")}</div>
          ) : tags.value.length === 0 ? (
            <UiEmpty description={t("media.no_tags_hint")} />
          ) : (
            <div class="ol-tags-cloud">
              {filtered.value.map((tag) => (
                <div
                  key={tag.id}
                  class={[
                    "ol-tag-chip",
                    selected.value.includes(tag.id) && "is-selected",
                    activeTag.value?.id === tag.id && "is-active",
                  ]}
                >
                  <UiCheckbox
                    modelValue={selected.value.includes(tag.id)}
                    size="sm"
                    onChange={() => toggleSelect(tag)}
                  />
                  <span class="ol-tag-name" title={tag.name} onClick={() => void openTag(tag)}>
                    {tag.name}
                  </span>
                  <span class="ol-tag-count">{tag.item_count}</span>
                  <button
                    type="button"
                    class="ol-tag-delete"
                    title={t("media.delete")}
                    onClick={() => void deleteTag(tag)}
                  >
                    ×
                  </button>
                </div>
              ))}
            </div>
          )}
        </div>

        {activeTag.value ? (
          <section class="ol-media-section">
            <div class="ol-media-section-head">
              <div class="ol-media-section-title">
                {activeTag.value.name}
                <span class="ol-media-page-sub"> · {t("media.item_count", { count: total.value })}</span>
              </div>
              <UiButton size="small" text={true} onClick={closeTag}>
                {t("media.close")}
              </UiButton>
            </div>
            {itemsLoading.value ? (
              <div class="ol-dialog-hint">{t("global.loading")}</div>
            ) : (
              <>
                <MediaGrid
                  items={items.value}
                  favoriteIds={[...favoriteIds.value]}
                  onOpen={(item: MediaItem) =>
                    void router.push({ name: "media-item", params: { id: item.id } })
                  }
                  onFavorite={(item: MediaItem) => void toggleFavorite(item)}
                />
                {total.value > PAGE_SIZE ? (
                  <FilePager
                    page={page.value}
                    pageSize={PAGE_SIZE}
                    total={total.value}
                    pages={pages.value}
                    onUpdate:page={(p: number) => {
                      page.value = p
                      void loadTagItems()
                    }}
                  />
                ) : null}
              </>
            )}
          </section>
        ) : null}

        {/* 合并：目标可以是选中项之一，也可以新起一个名字 */}
        <UiDialog open={mergeDialog.value} onOpenChange={(open: boolean) => (mergeDialog.value = open)}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "420px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.merge_tags")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">{t("media.merge_tags_hint")}</div>
                  <UiSelect
                    modelValue={mergeTargetId.value}
                    style={{ width: "100%" }}
                    onUpdate:modelValue={(value: number) => (mergeTargetId.value = Number(value))}
                  >
                    {tags.value
                      .filter((tag) => selected.value.includes(tag.id))
                      .map((tag) => (
                        <UiSelectOption
                          key={tag.id}
                          label={`${tag.name} (${tag.item_count})`}
                          value={tag.id}
                        />
                      ))}
                    <UiSelectOption label={t("media.new_tag")} value={0} />
                  </UiSelect>
                  {mergeTargetId.value === 0 ? (
                    <UiInput
                      modelValue={mergeName.value}
                      placeholder={t("media.tag_name_placeholder")}
                      onUpdate:modelValue={(value: string) => (mergeName.value = value)}
                    />
                  ) : null}
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("media.cancel")}</UiButton>
                </UiDialogClose>
                <UiButton variant="default" loading={merging.value} onClick={confirmMerge}>
                  {t("media.merge_tags")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      </div>
    )
  },
})
