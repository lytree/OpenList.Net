import { computed, defineComponent, ref, watch, type PropType } from "vue"
import { t } from "~/i18n"
import {
  UiButton,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiInput,
  UiSelect,
  UiSelectOption,
  UiTag,
} from "~/ui"
import type { MediaOperation } from "~/api/media"
import {
  ORGANIZE_PATTERNS,
  type OrganizeBatch,
  type OrganizeGroup,
  type OrganizePreset,
} from "~/api/media"
import { humanSize } from "~/utils/format"

/**
 * 整理预览确认框：展示「源路径 → 目标路径」和任务类型，确认后才真正移动文件。
 *
 * 重命名与回收站恢复都先调用 `/libraries/{id}/organize/preview` 生成预览任务，
 * 再由这里让用户确认/取消；取消会调用 `cancel` 收掉预览记录，不留悬挂任务。
 *
 * `mode="batch"` 时扩展为批量整理计划视图：模板（预设 / 自定义模板）与重新生成、
 * 可执行 / 冲突 / 跳过计数、冲突筛选、按组确认、执行结果与撤销。旧的单项模式与
 * 历史保持原样（由 `media.organize_preview*` 文案与 `.ol-organize-preview` 结构锁定）。
 */
export default defineComponent({
  name: "OrganizePreviewDialog",
  props: {
    open: { type: Boolean, default: false },
    operation: { type: Object as PropType<MediaOperation | null>, default: null },
    busy: { type: Boolean, default: false },
    onConfirm: { type: Function as PropType<() => void>, default: undefined },
    onCancel: { type: Function as PropType<() => void>, default: undefined },
    // ---- 批量整理模式（mode="batch"） -----------------------------------
    mode: { type: String as PropType<"single" | "batch">, default: "single" },
    batch: { type: Object as PropType<OrganizeBatch | null>, default: null },
    planning: { type: Boolean, default: false },
    planError: { type: String, default: "" },
    preset: { type: String as PropType<OrganizePreset>, default: "movie" },
    pattern: { type: String, default: "" },
    undoBusy: { type: Boolean, default: false },
    /** 为 false 时隐藏模板编辑与重新生成（历史批次查看场景，避免用丢失的范围重算整库）。 */
    editor: { type: Boolean, default: true },
    onPresetChange: { type: Function as PropType<(preset: OrganizePreset) => void>, default: undefined },
    onPatternChange: { type: Function as PropType<(pattern: string) => void>, default: undefined },
    onRegenerate: { type: Function as PropType<() => void>, default: undefined },
    onConfirmGroups: { type: Function as PropType<(groupIds: number[]) => void>, default: undefined },
    onUndoBatch: { type: Function as PropType<() => void>, default: undefined },
    onCancelBatch: { type: Function as PropType<() => void>, default: undefined },
    onReviewCurrent: { type: Function as PropType<() => void>, default: undefined },
  },
  setup(props) {
    const selectedIds = ref<Set<number>>(new Set())
    const conflictOnly = ref(false)

    function resetSelection() {
      const batch = props.batch
      selectedIds.value = new Set(
        batch && !batch.reviewRequired && batch.state === "preview"
          ? batch.groups.filter((group) => group.state === "ready").map((group) => group.id)
          : [],
      )
      conflictOnly.value = false
    }

    watch(
      () => props.batch?.id,
      () => resetSelection(),
      { immediate: true },
    )

    function toggleGroup(group: OrganizeGroup) {
      if (props.batch?.reviewRequired || group.state !== "ready") return
      const next = new Set(selectedIds.value)
      if (next.has(group.id)) next.delete(group.id)
      else next.add(group.id)
      selectedIds.value = next
    }

    const skippedFiles = computed(() => {
      const batch = props.batch
      if (!batch) return 0
      return batch.groups
        .filter((group) => group.state === "skipped")
        .reduce((sum, group) => sum + group.items.length, 0)
    })

    const visibleGroups = computed(() => {
      const batch = props.batch
      if (!batch) return []
      const groups = batch.groups.filter(
        (group) =>
          !(
            group.state === "skipped" &&
            (group.reason === "unchanged" || group.reason === "not_selected")
          ),
      )
      return conflictOnly.value ? groups.filter((group) => group.state === "conflict") : groups
    })

    function reasonLabel(value?: string | null): string {
      if (!value) return ""
      const key = `media.organize_batch.reason_${value}`
      const text = t(key)
      return text === key ? value : text
    }

    function stateLabel(value: string): string {
      const key = `media.organize_batch.state_${value}`
      const text = t(key)
      return text === key ? value : text
    }

    function stateType(value: string): "success" | "danger" | "warning" | "info" {
      if (value === "ready" || value === "completed" || value === "undone") return "success"
      if (value === "conflict" || value === "failed" || value === "undo_blocked") return "danger"
      if (value === "skipped" || value === "running" || value === "partial" || value === "undo_partial" || value === "restoring")
        return "warning"
      return "info"
    }

    const undoable = computed(() => {
      const state = props.batch?.state
      return !props.batch?.reviewRequired && (state === "completed" || state === "partial" || state === "undo_partial")
    })

    function renderBatchBody() {
      const batch = props.batch
      const editable = props.editor && (!batch || (!batch.reviewRequired && batch.state === "preview"))
      return (
        <div class="ol-dialog-stack ol-organize-batch">
          <div class="ol-dialog-hint">{t("media.organize_batch.hint")}</div>
          {batch?.reviewRequired && <div class="ol-organize-batch-error" role="alert">{t("media.organize_review_hint")}</div>}

          {editable && (
            <div class="ol-organize-batch-editor">
              <label class="ol-organize-batch-field">
                <span>{t("media.organize_batch.preset")}</span>
                <UiSelect
                  modelValue={props.preset}
                  size="small"
                  style={{ width: "120px" }}
                  disabled={props.planning || props.busy}
                  onUpdate:modelValue={(value: number | string) => {
                    if (!props.planning && !props.busy) props.onPresetChange?.(String(value) as OrganizePreset)
                  }}
                >
                  <UiSelectOption label={t("media.organize_batch.preset_movie")} value="movie" />
                  <UiSelectOption label={t("media.organize_batch.preset_series")} value="series" />
                </UiSelect>
              </label>
              <div class="ol-organize-batch-pattern-row">
                <UiInput
                  class="ol-organize-batch-pattern"
                  modelValue={props.pattern}
                  size="sm"
                  disabled={props.planning || props.busy}
                  placeholder={ORGANIZE_PATTERNS[props.preset] ?? ORGANIZE_PATTERNS.movie}
                  onUpdate:modelValue={(value: string | number) => props.onPatternChange?.(String(value))}
                />
                <UiButton
                  size="small"
                  loading={props.planning}
                  disabled={props.busy || !props.pattern.trim()}
                  onClick={() => props.onRegenerate?.()}
                >
                  {t("media.organize_batch.regenerate")}
                </UiButton>
              </div>
              <div class="ol-field-help">{t("media.organize_batch.pattern_help")}</div>
            </div>
          )}

          {props.planError && <div class="ol-organize-batch-error">{props.planError}</div>}

          {props.planning && !batch && (
            <div class="ol-field-help">{t("media.organize_batch.planning")}</div>
          )}

          {batch && (
            <>
              <div class="ol-organize-batch-summary">
                <span>
                  {t("media.organize_batch.summary", {
                    ready: batch.readyGroups,
                    conflict: batch.conflictGroups,
                    skipped: skippedFiles.value,
                  })}
                </span>
                <UiTag size="small" type={stateType(batch.state)}>
                  {stateLabel(batch.state)}
                </UiTag>
                {batch.state === "preview" && batch.conflictGroups > 0 && (
                  <label class="ol-organize-batch-filter">
                    <input
                      type="checkbox"
                      checked={conflictOnly.value}
                      onChange={(event: Event) => {
                        conflictOnly.value = (event.target as HTMLInputElement).checked
                      }}
                    />
                    {t("media.organize_batch.conflict_only")}
                  </label>
                )}
              </div>

              {batch.error && <div class="ol-organize-batch-error">{batch.error}</div>}

              {visibleGroups.value.length === 0 ? (
                <div class="ol-field-help">
                  {batch.conflictGroups > 0 && conflictOnly.value
                    ? t("media.organize_batch.no_conflict")
                    : t("media.organize_batch.empty")}
                </div>
              ) : (
                <div class="ol-organize-batch-groups">
                  {visibleGroups.value.map((group) => {
                    const selectable = !batch.reviewRequired && batch.state === "preview" && group.state === "ready"
                    return (
                      <div
                        key={group.id}
                        class={{
                          "ol-organize-batch-group": true,
                          "ol-organize-batch-group--conflict": group.state === "conflict",
                        }}
                      >
                        <div class="ol-organize-batch-group-head">
                          {selectable && (
                            <input
                              type="checkbox"
                              checked={selectedIds.value.has(group.id)}
                              aria-label={group.label}
                              onChange={() => toggleGroup(group)}
                            />
                          )}
                          <span class="ol-organize-batch-group-label">{group.label}</span>
                          <UiTag size="small" type={stateType(group.state)}>
                            {reasonLabel(group.reason) || stateLabel(group.state)}
                          </UiTag>
                        </div>
                        {group.detail && <div class="ol-organize-batch-detail">{group.detail}</div>}
                        <div class="ol-organize-batch-items">
                          {group.items.map((item) => (
                            <div key={item.id} class="ol-organize-batch-item">
                              <span class="ol-organize-batch-role">
                                {t(`media.organize_batch.role_${item.role}`) ===
                                `media.organize_batch.role_${item.role}`
                                  ? item.role
                                  : t(`media.organize_batch.role_${item.role}`)}
                              </span>
                              <code class="ol-mono ol-organize-batch-source">{item.source}</code>
                              <span class="ol-organize-batch-arrow" aria-hidden="true">
                                →
                              </span>
                              <code class="ol-mono ol-organize-batch-target">
                                {item.target || "—"}
                              </code>
                              <span class="ol-organize-batch-item-meta">
                                {humanSize(item.size)}
                                {item.state !== "pending" && item.state !== "skipped"
                                  ? ` · ${reasonLabel(item.error) || stateLabel(item.state)}`
                                  : ""}
                              </span>
                            </div>
                          ))}
                        </div>
                      </div>
                    )
                  })}
                </div>
              )}
            </>
          )}
        </div>
      )
    }

    function renderBatchFooter() {
      const batch = props.batch
      if (batch?.reviewRequired) {
        return (
          <>
            <UiButton disabled={props.busy || props.undoBusy} onClick={() => props.onCancel?.()}>
              {t("global.close")}
            </UiButton>
            {batch.state === "preview" && <UiButton disabled={props.busy} onClick={() => props.onCancelBatch?.()}>
              {t("media.organize_batch.cancel")}
            </UiButton>}
            {props.onReviewCurrent && <UiButton type="primary" onClick={() => props.onReviewCurrent?.()}>
              {t("media.organize_review_action")}
            </UiButton>}
          </>
        )
      }
      if (batch && batch.state === "preview") {
        return (
          <>
            <UiButton disabled={props.busy || props.planning} onClick={() => props.onCancelBatch?.()}>
              {t("media.organize_batch.cancel")}
            </UiButton>
            <UiButton
              type="primary"
              loading={props.busy}
              disabled={props.planning || selectedIds.value.size === 0}
              onClick={() => props.onConfirmGroups?.([...selectedIds.value])}
            >
              {t("media.organize_batch.confirm_count", { count: selectedIds.value.size })}
            </UiButton>
          </>
        )
      }
      if (undoable.value) {
        return (
          <>
            <UiButton disabled={props.busy || props.undoBusy} onClick={() => props.onCancel?.()}>
              {t("global.close")}
            </UiButton>
            <UiButton type="primary" loading={props.undoBusy} onClick={() => props.onUndoBatch?.()}>
              {t("media.organize_batch.undo")}
            </UiButton>
          </>
        )
      }
      return (
        <UiButton disabled={props.busy || props.undoBusy} onClick={() => props.onCancel?.()}>
          {t("global.close")}
        </UiButton>
      )
    }

    return () => {
      const op = props.operation
      const batchMode = props.mode === "batch"
      return (
        <UiDialog
          open={props.open}
          onOpenChange={(open: boolean) => {
            if (!open) props.onCancel?.()
          }}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": batchMode ? "720px" : "520px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {batchMode ? t("media.organize_batch.title") : t("media.organize_preview")}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                {batchMode ? (
                  renderBatchBody()
                ) : (
                  <div class="ol-dialog-stack">
                    <div class="ol-dialog-hint">{t("media.organize_preview_hint")}</div>
                    {op && (
                      <div class="ol-organize-preview">
                        <div class="ol-organize-preview-row">
                          <span>{t("media.cleanup.col_operation")}</span>
                          <strong>{op.kind}</strong>
                        </div>
                        <div class="ol-organize-preview-row">
                          <span>{t("media.organize_preview_source")}</span>
                          <code class="ol-mono">{op.source || "—"}</code>
                        </div>
                        <div class="ol-organize-preview-row">
                          <span>{t("media.organize_preview_target")}</span>
                          <code class="ol-mono">{op.target || "—"}</code>
                        </div>
                        <div class="ol-organize-preview-row">
                          <span>{t("media.organize_preview_size")}</span>
                          <span>{humanSize(op.size)}</span>
                        </div>
                      </div>
                    )}
                  </div>
                )}
              </UiDialogBody>
              <UiDialogFooter>
                {batchMode ? (
                  renderBatchFooter()
                ) : (
                  <>
                    <UiButton disabled={props.busy} onClick={() => props.onCancel?.()}>
                      {t("media.cleanup.op_cancel")}
                    </UiButton>
                    <UiButton type="primary" loading={props.busy} onClick={() => props.onConfirm?.()}>
                      {t("media.cleanup.op_apply")}
                    </UiButton>
                  </>
                )}
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      )
    }
  },
})
