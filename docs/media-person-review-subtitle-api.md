# 媒体域新增接口：人物合并 / 元数据复核 / 字幕轨道

本文档对应 2026-12-01 落地的三项能力：

1. 人物合并与别名（含旧 id 重定向）
2. 字段所有权与元数据人工复核
3. 条目字幕列表 / 原文读取（供播放器字幕轨道切换）

所有接口挂在 `/api/media` 分组下（`MediaEndpoints.cs`）。

---

## 0. 通用约定

- **响应信封**：除字幕原文件读取外，均返回 `Resp<T>`：

```json
{ "code": 200, "message": "success", "data": {} }
```

- **鉴权**：
  - 分组默认 `RequireAuthorization()`（必须登录）。单用户产品下「已登录」即管理员。
  - 人物合并 / 别名 / 复核 / 修正四个写接口在服务层再次校验 `user.IsAdmin()`，未登录直接 403。
  - 字幕两个 GET 显式 `AllowAnonymous()`：游客可读，但可见性仍按条目判定；
    若站点关闭了 `media_guest_access`，匿名请求会被分组过滤器拦成 401。
- **JSON 命名**：全局 camelCase；带 `[JsonPropertyName]` 的字段按显式名输出（如 `tmdb_id`、`merged_into_id`、`match_confidence`）。

### 错误码

| code | 场景 |
|---|---|
| 200 | 成功 |
| 400 | 参数非法（自合并、已合并、年份/评分越界、标题为空等） |
| 403 | 未登录 / 非管理员 |
| 404 | 人物、条目或字幕不存在 / 不可见 |

---

## 1. 人物合并

把重复人物 `source` 并入 `target`：

- 条目关联（`x_media_item_persons`）迁到目标；同条目同角色已存在时删除来源那条，避免唯一索引冲突；
- 来源姓名与来源别名追加到目标别名（忽略大小写去重，排除目标本名）；
- 目标缺失 `tmdb_id` / `profile_path` 时沿用来源值；
- 来源的「关注」迁到目标（目标已有关注时清理来源关注与更新流）；
- 来源行**保留**并写入 `merged_into_id = target.id`，旧 id 的详情/作品接口会沿该链解析到目标。

```
POST /api/media/manage/catalog/persons/{targetId}/merge
Content-Type: application/json
```

请求体：

```json
{ "source_id": 42 }
```

响应 `data` 为目标人物：

```json
{
  "id": 7,
  "name": "目标人物",
  "tmdb_id": "12345",
  "profile_path": "/media/people/7.jpg",
  "aliases": "[\"来源人物\",\"旧名\"]",
  "merged_into_id": null,
  "createdAt": "2026-11-20T10:00:00+00:00",
  "updatedAt": "2026-12-01T04:32:20+00:00"
}
```

说明：

- `aliases` 是 **JSON 数组字符串**（与 `genres` 同一套落库约定），前端自行 `JSON.parse`。
- 幂等性：来源已被合并再次调用返回 400。
- 不可撤销：没有「拆分」接口。

示例：

```bash
curl -X POST http://localhost:5244/api/media/manage/catalog/persons/7/merge \
  -H "Authorization: <token>" -H "Content-Type: application/json" \
  -d '{"source_id":42}'
```

### 旧 id 重定向

以下既有接口在内部先做合并链解析（最多 16 跳）：

- `GET /api/media/persons/{id}` → 返回目标人物 + 目标作品；
- `GET /api/media/persons/{id}/items` → 按目标 id 分页返回作品。

人物列表 `GET /api/media/persons` 与搜索都会排除 `merged_into_id != null` 的行。

---

## 2. 设置人物别名

整体替换别名集合（不是追加）：

```
POST /api/media/manage/catalog/persons/{id}/aliases
Content-Type: application/json
```

请求体：

```json
{ "aliases": ["旧名", "英文名"] }
```

响应 `data` 同上（人物本体）。

规则：

- 服务端去首尾空白、忽略大小写去重、丢弃空项；
- 与人物本名相同的别名会被忽略；
- 单个别名最长 256 字符，最多 50 个，越界返回 400；
- 传空数组等于清空别名。

---

## 3. 低置信度条目列表（复核）

```
GET /api/media/review?threshold=0.75&page=1&per_page=30
```

| 参数 | 默认 | 说明 |
|---|---|---|
| `threshold` | `0.75` | 阈值（裁剪到 0–1） |
| `page` | `1` | 页码，服务层从 1 开始 |
| `per_page` | `30` | 每页条数，服务层夹在 1–200 |

筛选口径：`status = Matched` 且 `match_confidence != null` 且 `< threshold` 的可见条目；
按置信度升序（最可疑的在前），再按标题排序。

响应 `data` 为分页：

```json
{
  "content": [
    {
      "id": 101,
      "library_id": 3,
      "title": "某部电影",
      "year": 2021,
      "match_confidence": 0.42,
      "field_owners": "{\"title\":\"tmdb\"}",
      "status": 1,
      "directory_path": "/media/movies/foo",
      "poster_path": "/media/movies/foo/poster.jpg"
    }
  ],
  "total": 1
}
```

相关字段语义：

| 字段 | 说明 |
|---|---|
| `match_confidence` | 自动匹配置信度 0–1；人工匹配 / 人工修正后为 1；历史未计算为空 |
| `field_owners` | 字段所有权账本（JSON 对象字符串）：`field → manual / nfo / provider` |

所有权优先级：`manual(3) > nfo(2) > 任一 provider(1) > 无(0)`。
刮削写字段前检查账本，低优先级来源不会覆盖高优先级来源写下的值。

---

## 4. 人工修正条目

```
POST /api/media/items/{id}/correct
Content-Type: application/json
```

请求体（所有字段可选，`null` / 省略表示不改）：

```json
{
  "title": "修正后的标题",
  "year": 2024,
  "rating": 8.5,
  "overview": "修正后的简介"
}
```

校验：

- `title` 去空白后不能为空；
- `year` 必须在 1800–2200；
- `rating` 必须在 0–10。

副作用：

- 被修改字段的 `field_owners` 记为 `manual`，后续 NFO 扫描与 provider 刮削都不会覆盖；
- `match_confidence` 置为 `1`；
- `status` 置为 `Matched`。

响应 `data` 为更新后的 `MediaItem`。

---

## 5. 条目字幕文件列表

```
GET /api/media/items/{id}/subtitles
```

公开读（可见性按条目判定）。扫描条目文件所在目录，返回字幕扩展名文件：

支持格式：`.srt` / `.ass` / `.ssa` / `.vtt` / `.sub`。

响应 `data` 为数组（不是分页）：

```json
[
  {
    "path": "/media/movies/foo/foo.zh-CN.srt",
    "name": "foo.zh-CN.srt",
    "format": "srt",
    "video_path": "/media/movies/foo/foo.mkv"
  }
]
```

`video_path` 的匹配顺序：同名字幕 → 字幕名以视频名开头（如 `foo.zh-CN.srt`）→ 同目录第一个视频。

---

## 6. 读取字幕原文

```
GET /api/media/items/{id}/subtitles/raw?file=/media/movies/foo/foo.zh-CN.srt
```

- 返回**原始文本**（`text/plain; charset=utf-8`），不是 `Resp` 信封；
- 前端负责把 SRT / ASS/SSA 转成 WebVTT 后挂成 `<track>`；
- 安全约束：`file` 必须位于该条目某个视频文件所在目录，且扩展名在支持列表内，否则 404；
- 单文件读取上限 10 MB；
- 缺少 `file` 参数：400；文件不存在 / 越界：404；
- 游客访问同样需要 `access_token` 查询参数（`<track>` / `fetch` 不便带 Authorization 头），
  形如 `.../subtitles/raw?file=...&access_token=<jwt>`；登录用户可直接带 Bearer。

示例：

```bash
curl "http://localhost:5244/api/media/items/101/subtitles/raw?file=%2Fmedia%2Fmovies%2Ffoo%2Ffoo.zh-CN.srt" \
  -H "Authorization: <token>"
```

---

## 7. 相关代码位置

| 能力 | 文件 |
|---|---|
| 人物实体 / 别名 | `src/OpenList.Media.Domain/Domain/MediaPerson.cs`、`MediaAliases.cs` |
| 人物合并服务 | `src/OpenList.Media/Services/MediaPersonService.cs` |
| 人物端点 | `src/OpenList.Media/Endpoints/CatalogEndpoints.cs` |
| 字段所有权 | `src/OpenList.Media.Domain/Domain/MediaFieldOwners.cs` |
| 刮削写权 | `src/OpenList.Media/Services/MediaMetadataService.cs`、`MediaLibraryScanner.cs` |
| 复核服务 / 端点 | `src/OpenList.Media/Services/MediaReviewService.cs`、`Endpoints/ReviewEndpoints.cs` |
| 字幕列表 / 原文 | `src/OpenList.Media/Services/SubtitleService.cs`、`Endpoints/SubtitleEndpoints.cs` |
| 迁移 | `src/OpenList.Migrations.Sqlite/Migrations/20261201043220_AddMediaReviewAndPersonMerge.cs`、`src/OpenList.Migrations.Postgres/Migrations/20261201043232_AddMediaReviewAndPersonMerge.cs` |
| 前端 API 封装 | `frontend/src/api/media.ts` |
| 前端页面 | `frontend/src/pages/media/PersonDetail.tsx`、`frontend/src/pages/manage/media/MediaReview.tsx`、`frontend/src/pages/media/MediaPlayer.tsx` |
| 字幕转换 | `frontend/src/utils/subtitles.ts` |
