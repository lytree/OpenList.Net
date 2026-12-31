import { computed, defineComponent, onMounted, ref, watch } from "vue"
import { useRoute, useRouter } from "vue-router"
import {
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
  UiEmpty,
  UiIcon,
  UiInput,
  UiTag,
  confirm,
  toast,
} from "~/ui"
import { ArrowLeft, Close, Link } from "~/ui/icons"
import {
  mediaFollowPerson,
  mediaFollowState,
  mediaGetPerson,
  mediaListPersonItems,
  mediaListItems,
  mediaListPersons,
  mediaMergePersons,
  mediaSetPersonAliases,
  mediaUnfollowPerson,
  mediaUpdateState,
  type MediaItem,
  type MediaPersonSummary,
  type PersonAggregate,
} from "~/api/media"
import MediaGrid from "~/components/MediaGrid"
import PersonAvatar from "~/components/PersonAvatar"
import FilePager from "~/pages/home/Pager"
import { useUserStore } from "~/stores/user"
import { t } from "~/i18n"

/**
 * 人物详情页 —— `/media/persons/:id`。
 *
 * 两次请求各管一半：
 * - `GET /media/persons/{id}`（聚合）拿人物信息 + 完整作品列表（带 role/character），
 *   用来算「作品数」与角色标签；
 * - `GET /media/persons/{id}/items`（分页）渲染海报网格。
 *
 * 聚合接口不分页，作品上千的演员一次全返回不划算；只用它取头部信息，
 * 网格走分页接口，两者口径一致（都按可见库过滤）。
 */

const PAGE_SIZE = 30

/** 角色 → i18n 键尾（未知角色原样显示）。 */
const ROLE_KEYS: Record<string, string> = {
  director: "media.role_director",
  actor: "media.role_actor",
  writer: "media.role_writer",
  creator: "media.role_creator",
}

export default defineComponent({
  name: "MediaPersonDetail",
  setup() {
    const route = useRoute()
    const router = useRouter()
    const user = useUserStore()

    const aggregate = ref<PersonAggregate | null>(null)
    const items = ref<MediaItem[]>([])
    const total = ref(0)
    const page = ref(1)
    const loading = ref(true)
    const favorites = ref<Set<number>>(new Set())
    /** 是否已关注这位创作者（关注 → 新作品更新流）。 */
    const following = ref(false)
    const followBusy = ref(false)
    /** 别名编辑（管理台）：输入框内容与保存中标记。 */
    const aliasInput = ref("")
    const aliasBusy = ref(false)
    /** 合并对话框：候选搜索词 / 结果 / 进行中标记。 */
    const mergeVisible = ref(false)
    const mergeKeyword = ref("")
    const mergeResults = ref<MediaPersonSummary[]>([])
    const mergeBusy = ref(false)

    const personId = computed(() => Number(route.params.id))
    const person = computed(() => aggregate.value?.person ?? null)
    /** 作品里出现过的角色类型（去重后展示为标签）。 */
    const roles = computed(() => {
      const set = new Set<string>()
      for (const entry of aggregate.value?.items ?? []) {
        if (entry.role) set.add(entry.role)
      }
      return [...set]
    })

    async function loadPerson() {
      const resp = await mediaGetPerson(personId.value)
      aggregate.value = resp.code === 200 ? resp.data : null
    }

    async function loadItems() {
      loading.value = true
      try {
        const resp = await mediaListPersonItems(personId.value, page.value, PAGE_SIZE)
        if (resp.code === 200) {
          items.value = resp.data?.content ?? []
          total.value = resp.data?.total ?? 0
        } else {
          items.value = []
          total.value = 0
        }
      } finally {
        loading.value = false
      }
    }

    /** 收藏态：一次拉「我的收藏」首页数据不现实，改为按当前页条目回填。 */
    async function loadFavorites() {
      const resp = await mediaListItems({ state: "favorite", page: 1, per_page: 100 })
      if (resp.code === 200) {
        favorites.value = new Set((resp.data?.content ?? []).map((item) => item.id))
      }
    }

    onMounted(() => {
      void loadPerson()
      void loadItems()
      // 游客没有「我的收藏」，这个请求对 user_id=0 只会拿到空集，不如不发
      if (user.isLogin) void loadFavorites()
      void loadFollowState()
    })
    watch(personId, () => {
      page.value = 1
      void loadPerson()
      void loadItems()
      void loadFollowState()
    })
    watch(page, () => void loadItems())

    /** 关注状态是公开读：游客也能问（私有库里的人物不会出现在结果里，按未关注处理）。 */
    async function loadFollowState() {
      const resp = await mediaFollowState([personId.value])
      following.value = resp.code === 200 ? resp.data?.[String(personId.value)] === true : false
    }

    /**
     * 关注 / 取关。没有 TMDB id 的本地人物关注了也永远不会更新，
     * 后端直接 400 —— 这里把按钮置灰并给出原因，不让用户白点。
     */
    async function toggleFollow() {
      if (!user.isLogin) {
        void router.push({ name: "login", query: { redirect: route.fullPath } })
        return
      }
      followBusy.value = true
      try {
        const resp = following.value
          ? await mediaUnfollowPerson(personId.value)
          : await mediaFollowPerson(personId.value)
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        following.value = !following.value
      } finally {
        followBusy.value = false
      }
    }

    const pages = computed(() => Math.max(1, Math.ceil(total.value / PAGE_SIZE)))

    async function toggleFavorite(item: MediaItem) {
      // 乐观更新 + 失败回滚（与媒体首页同一套写法）
      const next = !favorites.value.has(item.id)
      const set = new Set(favorites.value)
      if (next) set.add(item.id)
      else set.delete(item.id)
      favorites.value = set
      const resp = await mediaUpdateState(item.id, { favorite: next })
      if (resp.code !== 200) {
        const rollback = new Set(favorites.value)
        if (next) rollback.delete(item.id)
        else rollback.add(item.id)
        favorites.value = rollback
      }
    }

    const roleLabel = (role: string) => (ROLE_KEYS[role] ? t(ROLE_KEYS[role]!) : role)

    // ---- 别名 / 合并（仅管理台：单用户产品下 = 已登录） --------------------

    /** 别名存的是 JSON 数组字符串，与题材同一套落库约定。 */
    const aliases = computed<string[]>(() => {
      try {
        const raw = person.value?.aliases
        return raw ? (JSON.parse(raw) as string[]) : []
      } catch {
        return []
      }
    })

    async function saveAliases(next: string[]) {
      aliasBusy.value = true
      try {
        const resp = await mediaSetPersonAliases(personId.value, next)
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        // 接口返回人物本体，覆盖聚合里的 person 即可，不用整页重载。
        if (aggregate.value) aggregate.value.person = resp.data
        aliasInput.value = ""
      } finally {
        aliasBusy.value = false
      }
    }

    function addAlias() {
      const value = aliasInput.value.trim()
      if (!value) return
      if (aliases.value.includes(value)) {
        aliasInput.value = ""
        return
      }
      void saveAliases([...aliases.value, value])
    }

    function removeAlias(alias: string) {
      void saveAliases(aliases.value.filter((a) => a !== alias))
    }

    async function searchMergeCandidates() {
      const resp = await mediaListPersons({ keyword: mergeKeyword.value.trim(), page: 1, per_page: 20 })
      if (resp.code !== 200) {
        mergeResults.value = []
        return
      }
      // 自己不能当合并来源。
      mergeResults.value = (resp.data?.content ?? []).filter((p) => p.id !== personId.value)
    }

    async function mergeIntoCurrent(source: MediaPersonSummary) {
      const ok = await confirm({
        title: t("media.merge"),
        description: t("media.merge_confirm", {
          source: source.name,
          target: person.value?.name ?? "",
        }),
      })
      if (!ok) return
      mergeBusy.value = true
      try {
        const resp = await mediaMergePersons(personId.value, source.id)
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        toast.success(t("media.merge_done", { name: source.name }))
        mergeVisible.value = false
        mergeResults.value = []
        mergeKeyword.value = ""
        await Promise.all([loadPerson(), loadItems()])
      } finally {
        mergeBusy.value = false
      }
    }

    return () => {
      const current = person.value
      return (
        <div class="ol-media">
          <div class="ol-media-toolbar">
            <div class="ol-media-title-row">
              <UiButton size="small" text={true} onClick={() => router.push({ name: "media-persons" })}>
                <UiIcon style={{ marginRight: "4px" }}>
                  <ArrowLeft />
                </UiIcon>
                {t("media.back_to_persons")}
              </UiButton>
            </div>
          </div>

          <div class="ol-media-person-head">
            <PersonAvatar
              personId={person.value?.id ?? personId.value}
              name={person.value?.name ?? ""}
              profilePath={person.value?.profile_path}
              profileAvailable={person.value?.profile_available}
              large={true}
            />
            <div class="ol-media-person-head-meta">
              <h2 class="ol-media-detail-title-plain">{current?.name ?? t("media.no_person")}</h2>
              <div class="ol-media-detail-tags">
                <UiTag size="small" type="info">
                  {t("media.item_count", { count: total.value })}
                </UiTag>
                {roles.value.map((role) => (
                  <UiTag key={role} size="small">
                    {roleLabel(role)}
                  </UiTag>
                ))}
                {current?.tmdb_id ? <UiTag size="small" type="info">TMDB {current.tmdb_id}</UiTag> : null}
              </div>
              {aliases.value.length > 0 ? (
                <div class="ol-media-detail-tags">
                  <span class="ol-media-page-sub">{t("media.aliases")}:</span>
                  {aliases.value.map((alias) => (
                    <UiTag
                      key={alias}
                      size="small"
                      type="info"
                      closable={user.isLogin}
                      onClose={() => removeAlias(alias)}
                    >
                      {alias}
                    </UiTag>
                  ))}
                </div>
              ) : null}
              {user.isLogin ? (
                <div class="ol-media-detail-tags">
                  <UiInput
                    modelValue={aliasInput.value}
                    size="small"
                    style={{ width: "160px" }}
                    placeholder={t("media.alias_placeholder")}
                    onUpdate:modelValue={(v: string) => (aliasInput.value = v)}
                    onKeyup={(e: KeyboardEvent) => {
                      if (e.key === "Enter") addAlias()
                    }}
                  />
                  <UiButton size="small" loading={aliasBusy.value} onClick={addAlias}>
                    {t("media.alias_add")}
                  </UiButton>
                  <UiButton
                    size="small"
                    type="info"
                    onClick={() => {
                      mergeVisible.value = true
                      mergeResults.value = []
                      mergeKeyword.value = ""
                    }}
                  >
                    <UiIcon style={{ marginRight: "4px" }}>
                      <Link />
                    </UiIcon>
                    {t("media.merge")}
                  </UiButton>
                </div>
              ) : null}
              <div class="ol-media-detail-tags">
                {/* 原生 title 挂在组件上会被 TSX 拒绝，包一层 span 承载提示 */}
                <span title={current?.tmdb_id ? undefined : t("media.follow_no_tmdb")}>
                  <UiButton
                    size="small"
                    type={following.value ? "info" : "primary"}
                    loading={followBusy.value}
                    disabled={!current?.tmdb_id}
                    onClick={() => void toggleFollow()}
                  >
                    {following.value ? t("media.following_person") : t("media.follow_person")}
                  </UiButton>
                </span>
                {!current?.tmdb_id ? (
                  <span class="ol-media-page-sub">{t("media.follow_no_tmdb")}</span>
                ) : null}
              </div>
            </div>
          </div>

          {items.value.length === 0 && !loading.value ? (
            <UiEmpty description={t("media.no_person_items")} />
          ) : (
            <MediaGrid
              items={items.value}
              favoriteIds={[...favorites.value]}
              showFavorite={user.isLogin}
              onOpen={(item: MediaItem) => router.push({ name: "media-item", params: { id: item.id } })}
              onFavorite={(item: MediaItem) => void toggleFavorite(item)}
            />
          )}

          <FilePager
            page={page.value}
            pageSize={PAGE_SIZE}
            total={total.value}
            pages={pages.value}
            onUpdate:page={(p: number) => (page.value = p)}
          />

          <UiDialog
            open={mergeVisible.value}
            onOpenChange={(open: boolean) => (mergeVisible.value = open)}
          >
            <UiDialogPortal>
              <UiDialogBackdrop />
              <UiDialogPopup style={{ "--ui-dialog-width": "520px" }}>
                <UiDialogHeader>
                  <UiDialogTitle>{t("media.merge")}</UiDialogTitle>
                </UiDialogHeader>
                <UiDialogBody>
                  <p class="ol-media-page-sub">{t("media.merge_hint")}</p>
                  <div style={{ display: "flex", gap: "8px" }}>
                    <UiInput
                      modelValue={mergeKeyword.value}
                      placeholder={t("media.merge_search")}
                      onUpdate:modelValue={(v: string) => (mergeKeyword.value = v)}
                      onKeyup={(e: KeyboardEvent) => {
                        if (e.key === "Enter") void searchMergeCandidates()
                      }}
                    />
                    <UiButton onClick={() => void searchMergeCandidates()}>
                      {t("media.search")}
                    </UiButton>
                  </div>
                  <div style={{ maxHeight: "280px", overflow: "auto", marginTop: "12px" }}>
                    {mergeResults.value.map((candidate) => (
                      <div
                        key={candidate.id}
                        style={{
                          display: "flex",
                          alignItems: "center",
                          justifyContent: "space-between",
                          gap: "12px",
                          padding: "6px 0",
                        }}
                      >
                        <span>
                          {candidate.name}
                          {candidate.tmdb_id ? ` · TMDB ${candidate.tmdb_id}` : ""}
                        </span>
                        <UiButton
                          size="small"
                          loading={mergeBusy.value}
                          onClick={() => void mergeIntoCurrent(candidate)}
                        >
                          {t("media.merge_this")}
                        </UiButton>
                      </div>
                    ))}
                    {mergeResults.value.length === 0 ? (
                      <span class="ol-muted">{t("media.merge_empty")}</span>
                    ) : null}
                  </div>
                </UiDialogBody>
                <UiDialogFooter>
                  <UiDialogClose asChild>
                    <UiButton>{t("media.cancel")}</UiButton>
                  </UiDialogClose>
                </UiDialogFooter>
              </UiDialogPopup>
            </UiDialogPortal>
          </UiDialog>
        </div>
      )
    }
  },
})
