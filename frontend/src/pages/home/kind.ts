import { Document, FolderOpened, Headset, Picture, VideoCamera } from "~/ui/icons"
import { objKind } from "~/composables/useFileList"
import type { Obj } from "~/api/types"

/**
 * 文件条目的「种类 → 图标 / 颜色」映射。
 *
 * 列表（`index.tsx`）、网格（`GridView.tsx`）、手机卡片行（`ListRows.tsx`）三个视图都要画
 * 同一枚图标，此前各自写了一份，颜色还不完全一致（目录/文本两处有偏差）。这里收成唯一来源，
 * 新增视图只 import 不复制。
 *
 * 颜色刻意不走主题变量：它表达的是**文件类型**（目录橙、视频蓝、音频绿…），
 * 深浅色下要一致，跟随主题反而会让「视频蓝」在暗色下变淡、失去区分度。
 */

export type FileKind = ReturnType<typeof objKind>

/**
 * 图标组件类型。用 vendored 图标里的一个具体类型做代表，
 * 这样返回值仍然可以当 JSX 标签用（标成 `Component` 会失去可调用签名）。
 */
export type FileKindIcon = typeof Document

export const KIND_ICON: Record<FileKind, FileKindIcon> = {
  folder: FolderOpened,
  video: VideoCamera,
  audio: Headset,
  image: Picture,
  text: Document,
  other: Document,
}

export const KIND_COLOR: Record<FileKind, string> = {
  // 图标色不跟主题走，所以每个色值都要同时通过白底与中性黑底：
  // 目录用暮金棕（图形 3.39:1）、视频用信息蓝灰、音频用青瓷绿、图片/文本用含紫中性灰。
  folder: "#a88654",
  video: "#7082a6",
  audio: "#5d9685",
  image: "#a6a0b5",
  // 文本与图片同为中性灰：深色主题下也不至于消失（旧的 #606266 在暗底几乎看不见）。
  text: "#a6a0b5",
  other: "#a6a0b5",
}

/** 条目的种类（目录 / 视频 / 音频 / 图片 / 文本 / 其他）。 */
export function kindOf(obj: Obj): FileKind {
  return objKind(obj)
}

/** 条目对应的图标组件。 */
export function kindIcon(obj: Obj): FileKindIcon {
  return KIND_ICON[kindOf(obj)]
}

/** 条目对应的图标颜色。 */
export function kindColor(obj: Obj): string {
  return KIND_COLOR[kindOf(obj)]
}
