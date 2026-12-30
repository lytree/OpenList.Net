import { computed, defineComponent, ref, watch } from "vue"
import type { PropType } from "vue"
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
  UiRadioGroup,
  UiRadioGroupItem,
  UiSkeleton,
} from "~/ui"
import { mediaListScrapeSources, type MediaScrapeSource } from "~/api/media"
import { t } from "~/i18n"

/**
 * 刮削目标。
 *
 * 三种粒度对应后端三个入口，文案不同、后续调用也不同，因此这里只描述「刮什么」，
 * 真正的请求由调用方在 `confirm` 里发（详情页发单条、列表页发选中批次）。
 */
export interface ScrapeTarget {
  kind: "item" | "items" | "file"
  /** 条目数（`kind=item|file` 恒为 1）。 */
  count: number
  /** `kind=file` 时的文件名（只用于说明「按哪个名字去搜」）。 */
  fileLabel?: string
}

/**
 * 刮削源选择框（详情页单条 / 列表页选中批次共用）。
 *
 * 「能选哪些源」由 `GET /media/manage/scrape/providers` 回答，不在前端写死：
 * TMDB 要 api key、番号域要至少启用一家来源，未配置的源必须**置灰 + 说明**，
 * 而不是让用户选完再吃一个 400。默认选中「自动」——它有明确规则（有条目番号走番号源，
 * 否则 TMDB），比让不懂 provider 的用户随便挑一个更靠谱。
 */
export default defineComponent({
  name: "ScrapeDialog",
  props: {
    visible: { type: Boolean, required: true },
    target: { type: Object as PropType<ScrapeTarget>, required: true },
    /** 父级正在请求中：确认按钮转圈并锁住单选框，避免连点。 */
    pending: { type: Boolean, default: false },
  },
  emits: {
    "update:visible": (_visible: boolean) => true,
    /** `provider` 为空字符串表示「自动」。 */
    confirm: (_provider: string) => true,
  },
  setup(props, { emit }) {
    const sources = ref<MediaScrapeSource[]>([])
    const loading = ref(false)
    /** 当前选择；空串 = 自动。 */
    const provider = ref("")

    async function load() {
      loading.value = true
      try {
        const resp = await mediaListScrapeSources()
        // 401（游客）或其它失败：留空列表，界面只显示「自动」并允许提交由后端兜底报错。
        sources.value = resp.code === 200 ? (resp.data ?? []) : []
      } finally {
        loading.value = false
      }
    }

    watch(
      () => props.visible,
      (open) => {
        if (!open) return
        provider.value = ""
        // 每次打开都重新问一次：管理台刚改完设置（比如填了 key）再回来选应当立刻生效。
        void load()
      },
    )

    /** 已配置的源：只有它们能选。 */
    const usable = computed(() => sources.value.filter((source) => source.configured))
    /** 一个可用源都没有时，连「自动」也没有意义，直接把原因摆出来。 */
    const noneConfigured = computed(
      () => !loading.value && sources.value.length > 0 && usable.value.length === 0,
    )

    const summary = computed(() => {
      if (props.target.kind === "items")
        return t("media.scrape_dialog.summary_items", { count: props.target.count })
      if (props.target.kind === "file")
        return t("media.scrape_dialog.summary_file", { name: props.target.fileLabel ?? "" })
      return t("media.scrape_dialog.summary_item")
    })

    const sourceLabel = (source: MediaScrapeSource) =>
      source.name.toLowerCase() === "code"
        ? t("media.scrape_dialog.source_code")
        : source.name.toUpperCase()

    /** 每个源下面的第二行说明：番号域列站点，TMDB 说用途，未配置就说未配置。 */
    function sourceHint(source: MediaScrapeSource): string {
      if (!source.configured) return t("media.scrape_dialog.source_unconfigured")
      if (source.sites && source.sites.length > 0)
        return t("media.scrape_dialog.source_code_sites", { sites: source.sites.join(" / ") })
      if (source.name.toLowerCase() === "tmdb") return t("media.scrape_dialog.source_tmdb_hint")
      return ""
    }

    function close() {
      emit("update:visible", false)
    }

    function confirm() {
      if (props.pending || noneConfigured.value) return
      emit("confirm", provider.value)
    }

    return () => (
      <UiDialog open={props.visible} onOpenChange={(open: boolean) => emit("update:visible", open)}>
        <UiDialogPortal>
          <UiDialogBackdrop />
          <UiDialogPopup
            style={{ "--ui-dialog-width": "460px" }}
            onKeydown={(event: KeyboardEvent) => {
              if (event.key === "Enter" && !event.isComposing) confirm()
            }}
          >
            <UiDialogHeader>
              <UiDialogTitle>
                {props.target.kind === "file"
                  ? t("media.scrape_dialog.title_file")
                  : t("media.scrape_dialog.title")}
              </UiDialogTitle>
            </UiDialogHeader>
            <UiDialogBody>
              <div class="ol-dialog-stack">
                <div class="ol-scrape-summary">{summary.value}</div>

                <div class="ol-scrape-source">
                  <div class="ol-scrape-source-label">{t("media.scrape_dialog.source")}</div>
                  {loading.value ? (
                    <UiSkeleton height={64} />
                  ) : (
                    <UiRadioGroup
                      modelValue={provider.value}
                      orientation="vertical"
                      disabled={props.pending}
                      onUpdate:modelValue={(value: string | number | boolean) =>
                        (provider.value = String(value))
                      }
                    >
                      <UiRadioGroupItem value="" disabled={noneConfigured.value || usable.value.length === 0}>
                        {t("media.scrape_dialog.source_auto")}
                        <span class="ol-scrape-source-hint">
                          {t("media.scrape_dialog.source_auto_hint")}
                        </span>
                      </UiRadioGroupItem>
                      {sources.value.map((source) => (
                        <UiRadioGroupItem
                          key={source.name}
                          value={source.name}
                          disabled={!source.configured}
                        >
                          {sourceLabel(source)}
                          <span class="ol-scrape-source-hint">{sourceHint(source)}</span>
                        </UiRadioGroupItem>
                      ))}
                    </UiRadioGroup>
                  )}
                  {noneConfigured.value ? (
                    <div class="ol-scrape-source-warn">
                      {t("media.scrape_dialog.none_configured")}
                    </div>
                  ) : null}
                </div>
              </div>
            </UiDialogBody>
            <UiDialogFooter>
              <UiDialogClose asChild>
                <UiButton>{t("media.cancel")}</UiButton>
              </UiDialogClose>
              <UiButton
                variant="default"
                loading={props.pending}
                disabled={noneConfigured.value}
                onClick={confirm}
              >
                {t("media.scrape_dialog.confirm")}
              </UiButton>
            </UiDialogFooter>
          </UiDialogPopup>
        </UiDialogPortal>
      </UiDialog>
    )
  },
})
