/**
 * 自研组件库入口。
 *
 * 设计原则（对齐 base-ui 的组件形式 + shadcn/ui 的视觉）：
 *   1. headless：交互状态在组件里，视觉全在 .scss —— 组件不内联样式；
 *   2. 多态：每个组件都支持 `as` / `asChild`，不把标签写死；
 *   3. 状态用 data 属性：`data-slot` / `data-state` / `data-disabled`，
 *      样式与测试都靠它定位，不依赖会变的类名；
 *   4. 迁移期兼容 Element Plus 的 props 语义，因此替换只需改 import 一行。
 */

export { cn } from "./lib/cn"
export type { ClassValue } from "./lib/cn"

export { variants } from "./lib/variants"
export type { VariantMap, VariantSelection, CompoundVariant, VariantsConfig } from "./lib/variants"

export { Primitive } from "./lib/primitive"
export type { PrimitiveAs } from "./lib/primitive"

export { UiButton, resolveButtonVariant, resolveButtonSize } from "./button/Button"
export type {
  ButtonVariant,
  ButtonSize,
  LegacyButtonType,
  LegacyButtonSize,
  ButtonVariantInput,
} from "./button/Button"

export { UiTag, resolveTagVariant } from "./tag/Tag"
export type {
  TagVariant,
  TagEffect,
  TagSize,
  LegacyTagSize,
  LegacyTagType,
  TagVariantInput,
} from "./tag/Tag"
export { resolveTagSize } from "./tag/Tag"

export { UiCard, UiCardHeader, UiCardTitle, UiCardDescription, UiCardContent, UiCardFooter } from "./card/Card"
export type { CardShadow } from "./card/Card"

export { UiAlert, resolveAlertVariant } from "./alert/Alert"
export type { AlertVariant, AlertEffect, LegacyAlertType } from "./alert/Alert"

export { UiEmpty } from "./empty/Empty"
export { UiSkeleton } from "./skeleton/Skeleton"
export { UiSpace } from "./space/Space"
export type { SpaceSize, SpaceAlignment } from "./space/Space"
export { UiIcon } from "./icon/Icon"

export { UiInput, resolveInputSize } from "./input/Input"
export type { InputSize, LegacyInputSize } from "./input/Input"

export { CheckIcon, ChevronDownIcon, ChevronRightIcon, ChevronUpIcon, CloseIcon, EyeIcon, EyeOffIcon, MoreIcon, SearchIcon } from "./lib/icons"

export { UiTooltip } from "./tooltip/Tooltip"

export { UiDropdown, UiDropdownMenu, UiDropdownItem } from "./dropdown/Dropdown"

export { UiToggleGroup, UiToggleGroupItem } from "./toggle-group/ToggleGroup"
export type { ToggleGroupType, ToggleGroupSize, ToggleGroupVariant } from "./toggle-group/ToggleGroup"

export { UiCheckbox, resolveCheckboxSize } from "./checkbox/Checkbox"
export type { CheckboxSize, LegacyCheckboxSize } from "./checkbox/Checkbox"

export { UiSwitch, resolveSwitchSize } from "./switch/Switch"
export type { SwitchSize, LegacySwitchSize } from "./switch/Switch"

export { UiRadioGroup, UiRadioGroupItem, resolveRadioSize } from "./radio-group/RadioGroup"
export type { RadioGroupOrientation, RadioGroupSize, LegacyRadioSize } from "./radio-group/RadioGroup"

export { UiInputNumber } from "./input-number/InputNumber"

export { UiProgress } from "./progress/Progress"
export type { ProgressStatus } from "./progress/Progress"

export { UiSelect, UiSelectOption, resolveSelectSize } from "./select/Select"
export type { SelectSize, LegacySelectSize } from "./select/Select"

export { UiBreadcrumb, UiBreadcrumbItem } from "./breadcrumb/Breadcrumb"

export { UiTabs, UiTabsList, UiTabsTrigger, UiTabsContent } from "./tabs/Tabs"

export { UiDescriptions, UiDescriptionsItem } from "./descriptions/Descriptions"

export { UiAvatar } from "./avatar/Avatar"
export type { AvatarSize } from "./avatar/Avatar"

export { UiTree } from "./tree/Tree"
export type { UiTreeNode } from "./tree/Tree"

// ---- 表单布局 ----
// Form 只管「标签列宽 + 行列间距」，FormField 是「标签 + 控件 + 说明/错误」一行。
// 这个项目没有 rules 校验（全部手写判断），所以不需要带校验引擎的 Form。
export { UiForm, UiFormField } from "./form/Form"
export type { FormLabelPosition, FormAsterisk } from "./form/Form"

// ---- 浮层 ----
// Dialog 是「零件式」的：Root/Trigger/Portal/Backdrop/Popup/Header/Title/Description/Body/Footer/Close，
// AlertDialog 复用同一套零件，只把 role 换成 alertdialog、遮罩不可点关。
// 字符串式确认不需要拼结构，直接用 confirm() / prompt()。
export {
  UiDialog,
  UiDialogTrigger,
  UiDialogPortal,
  UiDialogBackdrop,
  UiDialogPopup,
  UiDialogHeader,
  UiDialogTitle,
  UiDialogDescription,
  UiDialogBody,
  UiDialogFooter,
  UiDialogClose,
} from "./dialog/Dialog"
export {
  UiAlertDialog,
  UiAlertDialogPortal,
  UiAlertDialogBackdrop,
  UiAlertDialogPopup,
  UiAlertDialogHeader,
  UiAlertDialogTitle,
  UiAlertDialogDescription,
  UiAlertDialogBody,
  UiAlertDialogFooter,
  UiAlertDialogClose,
} from "./alert-dialog/AlertDialog"
export { confirm, prompt } from "./dialog/service"
export type { ConfirmOptions, PromptOptions } from "./dialog/service"

// ---- 反馈 ----
export { toast, UiToaster } from "./toast/Toast"
export type { ToastVariant, ToastOptions } from "./toast/Toast"
