/**
 * 媒体域 API（`/api/media/*`）。
 *
 * 后端直接返回实体 JSON（`MediaItem` / `MediaLibrary` / `MediaFile`），snake_case
 * 由实体上的 `[JsonPropertyName]` 提供 —— 这里的类型按**线上字段名**写，
 * 不照搬 C# 属性名（`genres` 是字符串、`poster_path` 可能是 VFS 路径）。
 */

export * from "./media/types"
export * from "./media/association"
export * from "./media/libraries"
export * from "./media/tasks"
export * from "./media/items"
export * from "./media/scrape"
export * from "./media/states"
export * from "./media/discovery"
export * from "./media/playlists"
export * from "./media/subtitles"
export * from "./media/links"
export * from "./media/social"
export * from "./media/tags"
export * from "./media/cleanup"
export * from "./media/organize"
export * from "./media/rss"
