import { defineComponent, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import {
  UiButton,
  UiCard,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiForm,
  UiFormField,
  UiIcon,
  UiInput,
  UiSelect,
  UiSelectOption,
  toast,
} from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { ArrowLeft } from "~/ui/icons"
import {
  mediaApproveCandidate,
  mediaCorrectItem,
  mediaImageLink,
  mediaListReview,
  mediaRejectCandidate,
  type MediaItem,
} from "~/api/media"
import { t } from "~/i18n"

const PAGE_SIZE = 30
/** 可选阈值：低于该值的已匹配条目会被列为「需要人工复核」。 */
const THRESHOLDS = [0.5, 0.7, 0.85, 0.95]

/**
 * 元数据复核页 —— `/@manage/media-review`。
 *
 * 批量刮削只看「有没有匹配上」，但标题相似度低的匹配往往是错的（同名不同年、外文译名）。
 * 这里把置信度低于阈值的已匹配条目挑出来，允许管理台直接改标题/年份/评分/简介 ——
 * 改过的字段所有权记为 manual，之后的刮削不会再覆盖。
 */
export default defineComponent({
  name: "MediaReview",
  setup() {
    const router = useRouter()

    const threshold = ref(0.75)
    const items = ref<MediaItem[]>([])
    const total = ref(0)
    const page = ref(1)
    const loading = ref(false)

    const dialogVisible = ref(false)
    const saving = ref(false)
    const editing = ref<MediaItem | null>(null)
    const form = ref({ title: "", year: "", rating: "", overview: "" })

    async function load() {
      loading.value = true
      try {
        const resp = await mediaListReview(threshold.value, page.value, PAGE_SIZE)
        if (resp.code === 200) {
          items.value = resp.data?.content ?? []
          total.value = resp.data?.total ?? 0
        } else {
          items.value = []
          total.value = 0
          toast.error(resp.message)
        }
      } finally {
        loading.value = false
      }
    }

    onMounted(() => void load())

    function changeThreshold(value: number | string) {
      threshold.value = Number(value)
      page.value = 1
      void load()
    }

    function openEdit(item: MediaItem) {
      editing.value = item
      form.value = {
        title: item.title,
        year: item.year != null ? String(item.year) : "",
        rating: item.rating != null ? String(item.rating) : "",
        overview: item.overview ?? "",
      }
      dialogVisible.value = true
    }

    async function save() {
      const current = editing.value
      if (!current) return
      const title = form.value.title.trim()
      if (!title) {
        toast.error(t("media.review.title_required"))
        return
      }
      const year = form.value.year.trim() ? Number(form.value.year) : undefined
      const rating = form.value.rating.trim() ? Number(form.value.rating) : undefined
      if (year != null && (!Number.isFinite(year) || year < 1800 || year > 2200)) {
        toast.error(t("media.review.year_invalid"))
        return
      }
      if (rating != null && (!Number.isFinite(rating) || rating < 0 || rating > 10)) {
        toast.error(t("media.review.rating_invalid"))
        return
      }

      saving.value = true
      try {
        const resp = await mediaCorrectItem(current.id, {
          title,
          year,
          rating,
          overview: form.value.overview,
        })
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        toast.success(t("media.review.saved"))
        dialogVisible.value = false
        await load()
      } finally {
        saving.value = false
      }
    }

    async function approve(item: MediaItem) {
      const resp = await mediaApproveCandidate(item.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("media.review.approved"))
      await load()
    }

    async function reject(item: MediaItem) {
      const resp = await mediaRejectCandidate(item.id)
      if (resp.code !== 200) {
        toast.error(resp.message)
        return
      }
      toast.success(t("media.review.rejected"))
      await load()
    }

    const pages = () => Math.max(1, Math.ceil(total.value / PAGE_SIZE))
    const percent = (value: number | null | undefined) =>
      value != null ? `${Math.round(value * 100)}%` : "—"

    return () => (
      <div class="ol-manage-page">
        <div class="ol-manage-toolbar">
          <h2 class="ol-manage-h2">{t("media.review.title")}</h2>
          <div class="ol-manage-actions">
            <UiButton size="small" onClick={() => router.push("/@manage/media")}>
              <UiIcon style={{ marginRight: "4px" }}>
                <ArrowLeft />
              </UiIcon>
              {t("media.review.back")}
            </UiButton>
            <UiSelect
              modelValue={threshold.value}
              size="small"
              style={{ width: "150px" }}
              onUpdate:modelValue={changeThreshold}
            >
              {THRESHOLDS.map((value) => (
                <UiSelectOption key={value} label={`< ${Math.round(value * 100)}%`} value={value} />
              ))}
            </UiSelect>
            <UiButton size="small" loading={loading.value} onClick={() => void load()}>
              {t("media.review.refresh")}
            </UiButton>
          </div>
        </div>

        <UiCard>
          <VexTable data={items.value} size="small" style={{ width: "100%" }} v-loading={loading.value}>
            <VexColumn label={t("media.review.col_poster")} width={80}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <img
                    src={mediaImageLink(row.id)}
                    alt={row.title}
                    style={{ width: "40px", height: "60px", objectFit: "cover", borderRadius: "4px" }}
                  />
                ),
              }}
            </VexColumn>
            <VexColumn label={t("media.review.col_title")} minWidth={240}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <div>
                    <div>{row.title}</div>
                    <div class="ol-field-help">
                      {row.directory_path}
                    </div>
                    {row.candidate ? (
                      <div class="ol-field-help">
                        {t("media.review.candidate_title")}: {row.candidate.metadata.title}
                        {row.candidate.metadata.year ? ` (${row.candidate.metadata.year})` : ""}
                        {" · "}
                        {t("media.review.candidate_source")}: {row.candidate.provider}
                      </div>
                    ) : null}
                  </div>
                ),
              }}
            </VexColumn>
            <VexColumn label={t("media.review.col_year")} width={90}>
              {{ default: ({ row }: { row: MediaItem }) => row.year ?? "—" }}
            </VexColumn>
            <VexColumn label={t("media.review.col_confidence")} width={120}>
              {{
                default: ({ row }: { row: MediaItem }) => percent(row.match_confidence),
              }}
            </VexColumn>
            <VexColumn label={t("media.review.col_actions")} width={220}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <div style={{ display: "flex", gap: "6px", flexWrap: "wrap" }}>
                    {row.candidate ? (
                      <>
                        <UiButton size="small" variant="default" onClick={() => void approve(row)}>
                          {t("media.review.approve")}
                        </UiButton>
                        <UiButton size="small" onClick={() => void reject(row)}>
                          {t("media.review.reject")}
                        </UiButton>
                      </>
                    ) : null}
                    <UiButton size="small" onClick={() => openEdit(row)}>
                      {t("media.review.correct")}
                    </UiButton>
                  </div>
                ),
              }}
            </VexColumn>
          </VexTable>

          <div style={{ display: "flex", justifyContent: "flex-end", gap: "8px", marginTop: "12px" }}>
            <UiButton
              size="small"
              disabled={page.value <= 1}
              onClick={() => {
                page.value -= 1
                void load()
              }}
            >
              {t("media.review.prev")}
            </UiButton>
            <span class="ol-field-help" style={{ alignSelf: "center" }}>
              {page.value} / {pages()}
            </span>
            <UiButton
              size="small"
              disabled={page.value >= pages()}
              onClick={() => {
                page.value += 1
                void load()
              }}
            >
              {t("media.review.next")}
            </UiButton>
          </div>
        </UiCard>

        <UiDialog open={dialogVisible.value} onOpenChange={(open: boolean) => (dialogVisible.value = open)}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "560px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.review.correct")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <UiForm labelWidth="110px">
                  <UiFormField label={t("media.review.field_title")} required={true}>
                    <UiInput
                      modelValue={form.value.title}
                      data-autofocus=""
                      onUpdate:modelValue={(value: string) => (form.value.title = value)}
                    />
                  </UiFormField>
                  <UiFormField label={t("media.review.field_year")}>
                    <UiInput
                      modelValue={form.value.year}
                      placeholder="2024"
                      onUpdate:modelValue={(value: string) => (form.value.year = value)}
                    />
                  </UiFormField>
                  <UiFormField label={t("media.review.field_rating")}>
                    <UiInput
                      modelValue={form.value.rating}
                      placeholder="0 - 10"
                      onUpdate:modelValue={(value: string) => (form.value.rating = value)}
                    />
                  </UiFormField>
                  <UiFormField label={t("media.review.field_overview")}>
                    <UiInput
                      modelValue={form.value.overview}
                      type="textarea"
                      rows={4}
                      onUpdate:modelValue={(value: string) => (form.value.overview = value)}
                    />
                  </UiFormField>
                </UiForm>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("media.cancel")}</UiButton>
                </UiDialogClose>
                <UiButton variant="default" loading={saving.value} onClick={save}>
                  {t("global.save")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      </div>
    )
  },
})
