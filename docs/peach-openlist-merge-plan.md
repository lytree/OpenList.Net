# OpenList × Peach 功能合并与优化设计方案

> 状态：**设计稿（2026-11-24）**，**2026-11-30 按源码复核并更新进度**。本文是「合并什么、怎么合并、先做哪个」的决策依据；
> 每项落地后在 §5 路线表打勾并补进度日志（复核记录见 §7）。

## 0. 一句话结论

OpenList.Net 今天已经是一个「**OpenList 的文件/驱动/协议底座 + Peach 形态的媒体门面**」的合体，
两边重叠的部分（媒体库、海报墙、播放、历史、想看、播放列表、口味、任务）已经做完；
**Peach 的四块产品能力里已有三块落地**（关注更新流、想看→下载→入库、数据清理，见主计划 §63/§64），
此外 P0 里的**外部播放器**与**游客播放公开媒体**也已落地（2026-11-30 复核）。
P2 里**时间轴预览**与**标签 + 标签合并**也已在 2026-11-30 落地；
**还差的是** 云驱动 / 云下载工具（115、PikPak 的**工具层**）。
人物合并 / 别名、字段所有权 + 人工复核、字幕轨道切换 / 旋转已于 2026-12-01 补齐（见 §8.2）。
P0 / P1 的产品项（任务中心写操作、统计页 / 标记·未看、资源搜索、
美化第一批、回收站留存）同样已补齐。
此外还有 **OpenList 的两块底座能力**（云驱动、云离线下载工具）。
两者的交点只有一个：**Peach 的「想看→下载→整理入库」流水线要跑在 OpenList 的 `IOfflineDownloadTool` 之上**。

## 1. 现状盘点

### 1.1 项目构成

| 层 | 现状 |
|---|---|
| 后端 | .NET 10，11 个工程；Minimal API + `Resp<T>`；SQLite/Postgres 双迁移；673 个 TUnit 用例（2026-12-01 复核，含标签 10 + 精灵图 2 + P3 搜索/多选 6） |
| 文件域 | `/api/fs/*` 全量、Multipart 分片、归档（SharpCompress）、搜索索引、签名直链 `/d /p /ad /ap /ae` |
| 协议服务 | WebDAV `/dav`、S3 网关（含分片/Range/Copy/DeleteObjects）、FTP、SFTP（真实实现） |
| 驱动 | Local、S3、WebDAV、FTP、SFTP、SMB（SMB2，密码认证）、AliyundriveOpen（完整读写）、115 / PikPak（2026-10-25 加入，只读「云下载来源」，`NoUpload`）；云驱动地基（限流/OAuth 回写/回调配额）已就位 |
| 离线下载 | `IOfflineDownloadTool`：Aria2、qBittorrent、Transmission、SimpleHttp；前端 `OfflineDownloadDialog` |
| 媒体域 | 库/扫描/刮削（TMDB + 番号 + OpenSubtitles + NFO 读写）/人物·片商·系列/播放列表/用户状态（收藏·想看·标记·未看）/口味/观看历史/字幕搜索/任务（扫描 / 刮削可取消·重试，索引 / 离线下载未接入）；公开·私有库分区 |
| 前端 | Vue 3 + TSX + 自研 UI（`src/ui/`）+ vxe-table + echarts（2026-11-28 移除 Element Plus）；两个门面（`/media/**` 公开、`/files/**` 登录）+ `/@manage/**` |
| 桌面 / CLI | Avalonia 托盘宿主；`openlist` 运维 CLI |
| 单用户 | 分享 / 站内信 / 角色 / BasePath 已移除；身份 = 匿名 / 管理员 / 系统内部 |

### 1.2 三方功能矩阵

图例：✓ 有 · ◐ 部分 · ✗ 无。**「本项目」列是对照源码与路由得出的，不是文档自述。**

| 能力 | OpenList (Go) | Peach v0.61 | 本项目 | 结论 |
|---|---|---|---|---|
| 文件管理（列表/上传/下载/复制/移动/批量/搜索/归档/预览） | ✓ | ◐ 目录浏览 | ✓ 完整 | 保持 |
| 存储驱动 | 89 个 | 本地 / SMB / 115 / PikPak（经 CloudDrive2） | 9 个（Local / S3 / WebDAV / FTP / SFTP / SMB / AliyundriveOpen / 115 / PikPak；后两个只读）+ 地基 | P2-4 逐个移植（云驱动 3 / 89） |
| WebDAV / S3 / FTP / SFTP 服务端 | ✓ | ✗ | ✓ | 保持 |
| 离线下载 | aria2/qbit/transmission/115/pikpak/thunder… | 115（CD2 gRPC）/PikPak/qBittorrent **+ 番号/磁力搜索 + 完成后整理入库** | ✓ 6 个工具（SimpleHttp / Aria2 / qBittorrent / Transmission / Thunder / 115 Cloud / PikPak）+ 资源搜索 + 想看→下载→扫描入库 | P1-2/P1-4 已落地（云工具 2026-12-02） |
| 元数据刮削 | ✗ | 多源 + 字段所有权 + NFO 读写 + 人工复核 + 合并 | TMDB / OpenSubtitles / 番号来源链（r18.dev·JavBus·JavDB·AVSOX + 自定义 API，按番号形态选源 + 交叉印证），NFO 读写（Kodi 兼容）；字段所有权 + 低置信人工复核已落地 | P2-3 已落地（番号域多源合并 2026-12-03，见 §9） |
| 媒体库 / 海报墙 / 筛选 | ✗ | ✓ | ✓ | §4 美化 |
| 播放 | 预览级 | 内嵌 + 外部播放器 + 字幕轨道 + 倍速 + 旋转 + 时间轴预览 + 沉浸模式 | 内嵌 `<video>` + 字幕搜索 + **多字幕轨道切换 + 画面旋转** + 外部播放器 + 倍速 + 时间轴预览 + 沉浸路由 + 片头卡 / 下一集浮层 | P2-1 / §4.3 已落地 |
| 继续观看 / 历史 / 想看 / 收藏 / 标记 / 未看 | ✗ | ✓ | ✓ 后端 + 前端独立页（继续观看 / 历史 / 想看 / 收藏 / 标记 / 未看），另有关注 / 待下载 / 口味 / 统计 / 任务 | P0-4 / 主计划 §63 已落地 |
| 播放列表 | ✗ | ✓ | ✓ | 保持 |
| 口味画像 / 统计 | ✗ | ✓（独立 `/stats`：库·存储·观看） | ✓ 口味页 + 独立 `/media/stats`（库数 / 体积 / 时长 / 年份·题材·评分分布） | P0-4 已落地 |
| 关注演员 / 作者更新流 | ✗ | ✓（RSS/站点连接器 + 聚合） | ✓ 关注 / 更新流 / 检查（TMDB `combined_credits`；RSS 未做） | P1-3 已落地（RSS 未做） |
| 人物 / 片商 / 系列 / 标签页 | ✗ | performers / studios / creators / agencies / series / tags | persons / studios / series / tags | P2-2 已落地 |
| 标签管理 / 实体合并 / 别名 | ✗ | ✓ | 标签 + 标签合并 ✓（2026-11-30）；人物合并 / 别名 ✓（2026-12-01） | P2-2 已落地 |
| 数据清理（重复文件 / 孤儿记录 / 回收站 / 垃圾文件） | ✗ | ✓ | ✓ 孤儿 / 重复 / 单条删除 / 清空回收站（`/@manage/media-cleanup`）+ 回收站留存任务 | P1-1 已落地 |
| 任务中心 | ✓（`/api/task` 增删改查） | ✓ 暂停 / 恢复 / 取消 + 资源占用 | ✓ 扫描 / 刮削 取消·重试；索引 / 离线下载未接入 | P0-1 已落地 |
| 游客播放公开媒体 | — | — | ✓ `GET|HEAD /api/media/items/{id}/stream`（匿名 + Range，2026-11-30 复核） | P0-3 已落地 |
| 桌面端 | OpenList-Desktop | 托盘 / 自启 / macOS 应用内更新 | Avalonia 托盘宿主 | 保持 |
| 多用户 / 分享 / SSO / LDAP / WebAuthn | ✓ | ✗ | 单用户 + SSO/LDAP/WebAuthn | 保持 |

## 2. 合并原则与许可证边界

1. **OpenList（Go，AGPL-3.0）→ 本项目**：本项目本就是其移植，继续按「行为对齐」移植（API 形状、设置项、驱动语义），
   不引入 Go 源码文件；移植清单见 README「Not Yet Implemented」。
2. **Peach（AGPL-3.0）→ 本项目**：**只借鉴产品形态与结构，不复制代码、不复制文案与美术资源**。
   `docs/frontend-reference-analysis.md` 已把「零接触 Peach 代码」定为书面约束，本方案延续：
   下文所有 Peach 项都是「在我们自己的 Vue / .NET 栈上重新实现同一体验」。
3. **两个产品的主线不能互相稀释**：文件门面保持 OpenList 的「网盘聚合 + 全功能文件管理」；
   媒体门面保持 Peach 的「本地优先的个人媒体中心」。不把文件树内嵌进媒体外壳（§61.4 已定）。
4. **单用户前提不变**：所有新表不挂 `UserId`，身份只有匿名 / 管理员。

## 3. 差距清单与合并方案

优先级：**P0 = 一个独立 PR 可完成、无新表、立刻可见**；**P1 = 需要新表或跨域编排，是产品差异化的主战场**；
**P2 = 依赖外部服务或体量大，排后**。

### P0-1 任务中心写操作 + 数据清理入口

- **现状**：`/media/tasks` 原先只读（2.5s 轮询）；扫描 `POST /libraries/{id}/scan/stop`、`/scrape/cancel` 后端已有；
  `ITaskService` 支持 cancel / retry / delete / clear，但媒体任务与 `/api/task` 是两套。
- **落地（2026-11-30）**：新增 `POST /api/media/tasks/{taskKey}/cancel|retry`（`MediaTaskEndpoints`），
  `taskKey = scan:{libraryId}` / `scrape:{libraryId}`，分别委派 `IMediaScanService.Start/StopAsync`
  与 `IMediaMetadataService.ScrapeLibrary/CancelScrapeAsync`；`Tasks.tsx` 行内按钮按运行态切换「取消 / 重试」。
  **范围差异**：索引与离线下载不在媒体任务中心展示，因此没有接入这两类键（未知前缀回 400）。
- **方案**：
  1. `MediaEndpoints` 增加 `POST /tasks/{taskKey}/cancel|retry`，内部按 `taskKey` 前缀路由到扫描 / 刮削 / 索引 / 离线下载四类控制器；
  2. 前端 `pages/media/Tasks.tsx` 每行加「取消 / 重试」按钮，操作后立即失效轮询缓存；
  3. 任务行补「已处理 / 总数 · 当前文件」进度文案（Peach 的 `task-progress-surfaces` 形态）。
- **验收**：扫描中点取消 → 状态 `cancelled`，库页「扫描」按钮回到可点；重试 → 新 run_id。

### P0-2 外部播放器

- **现状**：**已落地（2026-11-30 复核）**。设置项 `media_external_players`（Group 12 / Public）已注册；前端 `utils/externalPlayers.ts` 解析 JSON 数组，留空时用内置预设（VLC / mpv / PotPlayer / IINA / Infuse / nPlayer，按平台过滤）；`ItemDetail.tsx` 与 `MediaPlayer.tsx` 已渲染「用外部播放器打开」下拉，地址由 `/api/fs/get` 的 `raw_url` 拼 scheme。与下文原方案的差异：**没有** `prefer_external_player` 开关。
- **原方案（已按上述落地，留档）**：
  1. 设置组「播放」新增 `external_players`（JSON 数组：`{id, name, scheme, targets}`，预置 mpv / VLC / PotPlayer / IINA / nplayer / Infuse 的 URL scheme 与平台过滤）；
  2. 播放页工具条加「用外部播放器打开」下拉，拿 `/api/fs/get` 的 `raw_url`（302 直链）拼 scheme；没有直链的驱动置灰并说明「该存储不支持直链」；
  3. 可选 `prefer_external_player` 开关：点播直接唤起。
- **验收**：Windows 上 PotPlayer / mpv 可拉起并从 `raw_url` 起播；无 scheme 支持的浏览器静默失败不报错弹窗。

### P0-3 游客播放公开媒体（补 §61.6）

- **现状**：**已落地（2026-11-30 复核）**。`GET|HEAD /api/media/items/{id}/stream` 匿名可达：`CanSeeItemAsync` 通过后以系统身份经 VFS 代理输出并支持 `Range`；前端 `ItemDetail.tsx` 在游客态改用 `mediaItemStreamLink`。私有库一律 404，`media_guest_access=false` 时由媒体路由组过滤器拦截。
- **原方案（已按上述落地，留档）**：新增 `GET /api/media/items/{id}/stream?file=`（匿名可达）：`CanSeeItemAsync` 通过后，服务端以系统身份经 `IFileSystemService` 打开流并代理输出（支持 `Range`），绕开需要登录的 `/p` 签名链路；私有库一律 404。前端播放器在游客态改用该端点。
- **验收**：游客在公开库点播 200 + 206 Range；私有库 id 404；`media_guest_access=false` 时 401。

### P0-4 独立统计页 + 标记 / 未看页面

- **现状**：`GET /media/stats` 已返回库 / 条目 / 时长分布 / 收藏人数，只被口味页消费；`GET /media/flagged`、`GET /media/unseen` 后端已有（`StateEndpoints`）；前端 `mediaListFavorites` 已定义但**无调用方**。
- **落地（2026-11-30）**：新增 `/media/stats`（库数量 / 体积 / 时长 / 年份与题材分布 / 评分分布）、
  `/media/flagged`、`/media/unseen` 三条路由与导航项（`Stats.tsx` / `StateList.tsx`）；
  详情页补「标记」开关（写 `flagged`），已标记页可取消标记。收藏仍只有首页 rail + 详情星标，
  没有独立收藏页。
- **方案**：
  1. 新页 `/media/stats`：顶部 4 个数字卡（库数 · 条目数 · 总时长 · 已看比例），下面「按年份 / 按类型」两张条形图（纯 CSS/SVG，不引图表库）与「存储用量」表（复用 `/admin/storage` 的用量字段，缺失显示「—」）；
  2. 左栏第二组追加「统计」；想看页旁加「标记」「未看」两个 tab 式页面（复用 `MediaGrid`）。
- **验收**：e2e 导航计数 +3；数字与 `/media/stats` 一致。

### P0-5 美化第一批（§4.1–4.3）

海报墙 / 媒体首页 / 播放器三处，见 §4。

**进度（2026-11-30 复核）**：四条 section（继续观看 / 想看 / 最近入库 / 最近收藏）与
**backdrop hero、海报骨架网格、筛选条吸顶、沉浸播放路由 `/media/play/:id`** 均已落地。
**已补（2026-11-30）**：播放器进度条 hover 时间轴预览（`/api/media/items/{id}/sprite` + 10×10 精灵图）。
**仍未做**：首页 rail 的悬停 3 秒静音预告；海报墙的筛选条与空态维持现状。

### P1-1 数据清理：重复文件 / 孤儿记录 / 回收站

- **现状**：**已落地（2026-11-25，见主计划 §64）**。孤儿、重复、单条删除、清空回收站四件都在
  `IMediaCleanupService` 里，管理台 `/@manage/media-cleanup` 提供「先预览再执行」两步操作。
  与本节方案的差异：① 重复确认只比对前 1 MB SHA-256（不读整文件）；② 回收站按**原路径镜像**
  （`/trash` + 源路径）而不是平铺，同名文件不会互相覆盖；③ 孤儿删除同时清观看会话与播放列表成员，
  并把想看 / 下载记录里指向该条目的 `ItemId` 置空。
- **回收站留存（2026-11-30 落地）**：`media_trash_retention_days`（默认 7 天）现由
  `MediaTrashRetentionHostedService` 消费，调用 `IMediaCleanupService.PurgeTrashAsync`：
  按 `LastWriteTime` 滚动删除过期文件，并收走删空的子目录；0 表示永久保留，回收站指向 `/` 时跳过。
- **方案**（对齐 Peach `/data-cleanup/*`，但只做我们用得上的三件）：
  1. **孤儿记录**：`GET /api/media/cleanup/orphans` — 扫描每库，列出 `MediaFile.Path` 已不存在的条目；`POST .../orphans/delete` 删行（保留观看记录）；
  2. **重复文件**：`GET /api/media/cleanup/duplicates?library=` — 按 `(Size, DurationSeconds)` 分组初筛，再对前 1 MB 做哈希确认；结果页给「保留此条 / 删除文件 + 行」；
  3. **回收站**：库设置 `trash_directory`，删除文件默认 `move` 到该目录而非直接删（`FileSystemService.MoveAsync`），7 天后由现有宿主任务清理；
  4. 管理台「媒体」下新增「数据清理」页，三块各一个卡片 + 「先预览再执行」的两步按钮。
- **验收**：删 1 个文件后跑孤儿扫描能列出并可清行；重复组内删除只删选中那个；开启回收站的库删除后文件出现在回收站目录。

### P1-2 想看 → 搜资源 → 云下载 → 自动入库（核心合并点）

这是唯一需要 **OpenList 底座 + Peach 产品形态** 同时出力的项。

- **现状**：想看清单与「提交下载 → 轮询 → 扫描入库」已落地（2026-11-25，主计划 §63）；
  **资源搜索也已落地（2026-11-30）**：`IResourceSearchService` + `ResourceSearchService`
  （`GET /api/media/resource-search?q=`），站点列表由设置项 `media_resource_search_sites`
  （`[{name,url,format}]`，`{query}` 占位、`format` 为 `json` / `rss`）提供，空 = 不启用。
  前端把搜索直接嵌进「下载」弹层：打开时按「标题 + 年份」自动搜一次，点结果填入 URL，
  手动粘贴磁力/直链仍然可用。
- **方案**（已完成部分保留原描述，便于对照）：
  1. ~~**资源搜索**~~：接口命名为 `IResourceSearchService`，返回 `{title, size_bytes, magnet/url, seeders, source}`；
     多站点并发、单站失败忽略、按做种数倒序、按下载地址去重，最多 80 条；
  2. **提交下载**：复用 `OfflineDownloadService.AddAsync(tool, targetDir, url)`，目标目录 = 想看条目所属库的目录 + 命名规则（`MediaNaming` 已有）；在 `MediaItem` 上记 `DownloadTaskId`；
  3. **完成回流入库**：新增 `MediaDownloadWatchHostedService`，轮询 `IOfflineDownloadTool.QueryAsync`，完成后触发该库的**局部扫描**（`IMediaScanService` 指定目录），再按标题 / 番号匹配到想看条目 → `Status=Ready`，并从想看移除、写入「最近入库」；
  4. 前端：想看卡片的下载弹层内嵌「找资源」搜索（标题 / 大小 / 做种数，点击填入 URL），
     手动粘贴入口保留；任务中心出现该下载任务；详情页显示下载进度。
- **验收**：SimpleHttp 工具 + 本地 HTTP 种子/文件即可端到端：想看 → 搜索 → 下载 → 扫描 → 入库 → 想看消失。

### P1-3 关注演员更新流

- **现状**：**已落地（2026-11-25，见主计划 §63）**。人物页「关注」按钮、`/media/follow`（更新流 + 已关注
  两个页签）、`/api/media/follow/*` 五组端点、`MediaFollowCheckHostedService`（间隔取
  `media_follow_check_interval_hours`，默认关闭）都在跑。与本节方案的差异：差集键用 `(PersonId, ExternalId)`
  而不是 `LastSeenReleaseDate` 快照；更新流按 `Id` 倒序翻页（SQLite 不支持 SQL 层 DateTimeOffset 排序）。
  **仍未做**：RSS/站点连接器类 provider（只有 TMDB `combined_credits`）；更新流里的「找资源」还只是
  「加入待下载」，后半段见 P1-2。
- **原方案**（留档，实际落地见上）：
  1. 新表 `x_media_follows`（`PersonId` 唯一、`CreatedAt`、`LastSeenReleaseDate`），两份迁移；
  2. `IPersonFeedProvider`：首个实现 TMDB `person/{id}/combined_credits` 与上次快照做差集，产出「新作品」；之后可挂 RSS 连接器；
  3. `GET /api/media/follow/feed` 按发布日期倒序返回 `{personId, itemId?/externalTitle, releaseDate, posterUrl}`，已入库的条目带 `itemId` 直达详情，未入库的显示「找资源」（接 P1-2）；
  4. 前端：人物页「关注」按钮；新页 `/media/follow` 以时间线分组展示；左栏登录组追加「关注更新」。
- **验收**：关注后手动「检查更新」能把新作品列出来；取关后 feed 为空。（已由 §63 的 15 条用例覆盖等价语义）

### P1-4 115 / PikPak 云离线下载工具

- **现状（2026-12-02 落地）**：按 Go `internal/offline_download/{115,pikpak}` 的语义补齐。
  新增 Core 接口 `IOfflineDownloadDriver`（提交 / 列表 / 删除云任务），由 `Pan115Driver` / `PikPakDriver` 实现；
  `CloudOfflineTool` 负责在 `115_temp_dir` / `pikpak_temp_dir` 下为每个任务建独立云端子目录，
  轮询完成后把产物取回本地临时目录，再交给既有 transfer 阶段上传。
  115 的「添加任务」走 `lixian.115.com` 的 m115 加密报文（`M115Crypto`，移植自 `SheltonZhu/115driver`）。
  工具在 `/api/public/offline_download_tools` 中以 `115 Cloud` / `PikPak` 暴露，任务类型为
  `115_down/115_transfer`、`pikpak_down/pikpak_transfer`。
- **注意**：两条链路均**未在真实账号上验证**（与迅雷工具同一状态）；115 Cookie / PikPak 账号仍由存储挂载提供，
  工具本身不需要额外凭据设置。

### P2-1 视频时间轴预览 / 悬停预览

- **现状（2026-11-30 落地）**：`GET /api/media/items/{id}/sprite` 返回 **10×10、每帧 160×90** 的 JPEG 精灵图
  （`?meta=1` 返回网格参数）；`MediaSpriteService` 复用缩略图那套外部 ffmpeg 流水线，按
  `路径+大小+mtime` 内存缓存并做单飞，时长优先用扫描结果、否则 ffprobe 探测。
  前端 `MediaPlayer` 在视频下方渲染时间轴条：hover 用 `background-position` 取格 + 时间标签，点击跳转；
  `thumb_enable` / `thumb_video_enable` 关闭或无 ffmpeg 时整条不渲染。**仍未做**：海报卡 hover 播放 3s 静音片段。

### P2-2 标签管理 / 人物别名 / 实体合并

- **现状（2026-11-30，标签部分落地）**：`x_media_tags` + `x_media_item_tags`（双迁移 `AddMediaTags`），
  `IMediaTagService` 提供「列表（按可见条目计数）/ 新建（名称幂等）/ 删除 / 设置条目标签（差集同步、
  缺失按名创建）/ 合并（迁关联 + 去重 + 删来源）/ 按标签分页列条目」；端点挂在 `/api/media/tags` 与
  `/api/media/items/{id}/tags`。前端详情页有标签 chips + 增删输入，`/media/tags` 提供标签云、多选合并与
  「点标签看海报墙」，导航「我的」组加「标签」。**仍未做**：人物合并 / 别名与旧 id 重定向。

### P2-3 刮削增强：字段所有权 + 人工复核

- **现状（2026-11-30 复核）**：**未做**（无 `FieldOwners`；`MediaMetadataService` 只有「覆盖」与「只补缺」两态，见 [MediaMetadataService.cs](../src/OpenList.Media/Services/MediaMetadataService.cs) 的 `overwrite` 分支）。
- 现在重刮会覆盖手改字段。引入 Peach 的「字段来源」思路：`MediaItem.FieldOwnersJson` 记录每个字段是 `manual` / `nfo` / `tmdb` / `code`，重刮只填空字段或来源更弱的字段；「复核」页列出低置信匹配（标题相似度 < 阈值）让用户二选一。

### P2-4 云驱动移植

- **现状（2026-12-01 复核）**：`AliyundriveOpen` 是唯一完整云驱动；`Pan115` / `PikPak` 为只读云下载来源；`src/OpenList.Drivers` 下的具体驱动共 9 个。
- 按 AGENTS.md 的体量顺序：`wopan → mega → weiyun → teambition → dropbox → google_drive → onedrive → quark_open → 123_open → baidu_netdisk → 189 → lanzou → thunder → 115 → pikpak`，
  以 `AliyundriveOpen` 为模板。每加一个驱动，P1-4 的离线下载工具就可以多一个落地面。

## 4. 美化方案（媒体门面优先）

设计约束：**组件只用自研 `src/ui`**（2026-11-28 起已无 Element Plus），图表用 `echarts`；所有颜色只走 `tokens.css` 的 token。

### 4.1 海报墙（`/media/library`）

- 卡片：2:3 海报，底部渐变叠「标题 · 年份 · ★评分」；hover 抬起 2px + 海报轻微放大 1.03，时长不超过 160ms；
- 加载：**骨架网格**（固定 12 个灰块，比例与真卡一致），不再用转圈；
- 筛选条 sticky 置顶，库切换改成横向 chips，年份 / 类型用**横向 chips 多选**（后端 `genres` / `years` 逗号分隔、OR 语义），标签后带已选数量角标；
- 空态：一张插画位 + 「这个库还没有内容 · 去管理台扫描」按钮（登录态）。

### 4.2 媒体首页（`/media`）

- 顶部 **backdrop hero**（取「继续观看」首条或最近入库的 `BackdropPath`，底部渐变到页面底色，左下标题 + 一句简介 + 「继续播放 / 查看详情」）；
- 四条横滑 rail：继续观看 → 想看 → 最近入库 → 最近收藏；左右箭头只在 hover 出现，移动端整行横滑；
- 游客态不渲染「想看」rail（与导航一致，不出现假入口）。

### 4.3 播放页

- 独立沉浸路由 `/media/play/:id`（全屏黑底、无左栏），返回保留来源列表的滚动位置；
- 控制栏：3s 无操作自动隐藏（顶部工具条；原生 `controls` 不替换）；倍速 / 外部播放器 / 停止 都在这一条；
- 片头 5s 显示标题卡片；结束前 10s 出「下一集」浮层（同一文件的下一条，或同系列的下一条目）。

### 4.4 其它

- **管理台**：卡片圆角 / 阴影与媒体门面同 token；表格统一「紧凑」密度；表单两列布局在 ≥1100px 时启用。
- **响应式**：≤900px 左栏抽屉；rail 横滑；hero 高度压到 40vh。
- **暗色主题**：已有开关，校对海报叠字与骨架块的对比度（骨架块用 `--ol-surface-2`）。

## 5. 实施路线

| 阶段 | 内容 | 依赖 |
|---|---|---|
| **A（P0）** | 任务中心写操作 ✓ · 外部播放器 ✓ · 游客播放 ✓ · 统计页 + 标记/未看 ✓ · 美化第一批 ✓ | 无 |
| **B（P1）** | 数据清理 ✓（§64，含回收站留存） · 想看→下载→入库 ✓（含「搜资源」，§63） · 关注更新流 ✓（§63） | 无（P0 已清空） |
| **C（P2）** | 时间轴预览 ✓ · 标签 + 标签合并 ✓ · 人物合并/别名 ✓ · 字段所有权 + 复核 ✓ · 字幕轨道切换/旋转 ✓ · 云驱动（逐个，当前 9 个具体驱动，其中云驱动 3 / 89、115 / PikPak 只读）✗ | 无（P0/P1 已完成） |
| **D（P3）** | 全局搜索 ✓ · 收藏页 + rail 静音预告 ✓ · 播放页美化（片头卡 / 下一集 / 工具条收起）✓ · 筛选条多选角标 + 空态 ✓ | 无 |

每个 PR 的门槛沿用现状：`dotnet build` + `dotnet tests/OpenList.Tests/bin/Debug/net10.0/OpenList.Tests.dll` 全绿、`pnpm typecheck | test | build` 全绿、涉及页面的 `verify-*.mjs` 通过；新表两份迁移。

## 6. 风险与不做的事

- **Peach 代码零复制**是硬约束；若未来要直接复用其前端，整个前端须 AGPL 化（`docs/frontend-stack-decision.md` R-AGPL 已评估并否决）。
- **Peach 的 JAV 专用源**：2026-12-03 起**部分纳入**（详见 `docs/code-source-chain.md`）——
  只接「免浏览器、免逐站代理」的四家（r18.dev / JavBus / JavDB / AVSOX），作为 `code` provider 的来源链；
  需要本机 Chrome 过 Cloudflare 的站（FC2PPV-DB、JAVten、minnano-av）、片商官网（Prestige/FALENO/DAHLIA）
  与订阅类来源（FANBOX / Iwara / SimpCity）仍不做。资源搜索仍是 `media_resource_search_sites` 那套 JSON/RSS 配置。
- **Peach 的双机同步 / ledger 备份**不做：本项目已有 `backup-restore` 页，且单机定位。
- **云驱动逐个移植**周期最长，放在最后且不阻塞媒体域迭代。

## 7. 2026-11-30 源码复核记录

- **口径**：逐项读后端路由 / 服务、前端路由与页面、设置种子；静态核对后跑了 `dotnet build`、`pnpm typecheck`、`pnpm build` 与全量 TUnit（**673/673**，含本轮新增标签 10 + 精灵图 2 + P3 搜索/多选 6）。此前多处写 665。
- **已确认落地**（含原文标为待做的项）：
  - 外部播放器：`media_external_players` 设置 + `frontend/src/utils/externalPlayers.ts` + `ItemDetail` / `MediaPlayer` 入口；无 `prefer_external_player` 开关。
  - 游客播放：`GET|HEAD /api/media/items/{id}/stream` 匿名 + Range；前端游客态改走该端点。
  - 关注更新流 / 想看→下载→入库 / 数据清理：见主计划 §63 / §64。
  - **任务中心写操作（2026-11-30 补齐）**：`POST /api/media/tasks/{scan|scrape}:{libraryId}/cancel|retry` + 任务页行内按钮。
  - **统计页 / 标记 / 未看（2026-11-30 补齐）**：`/media/stats`、`/media/flagged`、`/media/unseen` + 详情页「标记」开关。
  - **回收站留存（2026-11-30 补齐）**：`MediaTrashRetentionHostedService` 消费 `media_trash_retention_days`。
  - **资源搜索（2026-11-30 补齐）**：`IResourceSearchService` + `GET /api/media/resource-search?q=`，
    站点列表 `media_resource_search_sites`（JSON / RSS），下载弹层内嵌搜索与结果填入。
  - **美化第一批（2026-11-30 补齐）**：首页 backdrop hero、媒体库 12 块骨架网格、筛选条吸顶、
    `/media/play/:id` 沉浸播放（复用详情组件，自动起播）。
  - **时间轴预览（2026-11-30 补齐）**：`MediaSpriteService` + `GET /api/media/items/{id}/sprite[?meta=1]`
    （10×10 / 160×90 / 内存缓存 + 单飞）；`MediaPlayer` 视频下方时间轴条 hover 取帧、点击跳转。
  - **标签 + 标签合并（2026-11-30 补齐）**：`x_media_tags` + `x_media_item_tags`（迁移 `AddMediaTags`），
    `/api/media/tags*` 与 `/api/media/items/{id}/tags`；详情页 chips 增删、`/media/tags` 标签云 /
    多选合并 / 按标签看海报墙，导航「我的」组加「标签」。
  - **全局搜索（P3，2026-11-30 补齐）**：`GET /api/media/search?q=&limit=`（匿名，按可见范围过滤）返回
    条目 / 人物 / 片商 / 系列 / 标签五组；`/media/search` 页 + 导航入口 + 外壳 Ctrl/⌘+K 唤起，
    `q` 回写 URL；标签结果带 `?tag=` 直接展开标签页。
  - **收藏独立页（P3，2026-11-30 补齐）**：`/media/favorites` 复用 `StateList`（与标记/未看同构），
    导航「我的」组新增「收藏」；取消收藏即从列表移出。
  - **rail 静音预告（P3，2026-11-30 补齐）**：`MediaGrid` 横滑条卡片悬停 3 秒 → 取文件清单首个可播容器
    → 走 `/api/media/items/{id}/stream` 静音自动播放；移出或卸载立即停止并作废迟到的响应。
  - **播放页美化（P3，2026-11-30 补齐）**：片头 5 秒标题卡（CSS 动画淡出）、结束前 10 秒「下一集」浮层
    （同文件下一条 / 同系列下一条目）、顶部工具条 3 秒无操作自动收起（原生 controls 保留）。
  - **筛选条多选 + 空态（P3，2026-11-30 补齐）**：`genres` / `years` 逗号分隔 OR 查询与横向 chips 多选、
    已选数量角标；海报墙空态改为图标位 + 说明 + 登录态「去管理台扫描」。
- **仍缺**（按优先级）：
  1. **P2**：云驱动（当前 9 个具体驱动 vs Go ~89）；115 / PikPak 离线下载工具已于 2026-12-02 落地，见 §P1-4。
- **文档修正**：
  - `AGENTS.md` 的 torrent「8 个 stub」→ `parse` / `upload_parse` / `rapid_upload` 已实现，仅 `generate` 与旧 `list|info|add|cancel` 为 501。
  - `AGENTS.md` 用例数 665 → 655 → 667 → 673（新增 `MediaTagTests` 10 + `MediaSpriteTests` 2 + `MediaSearchTests` 6）。
  - 主计划 §60.7 / §61.6 中「关注、云下载、游客播放未做」已过时，以 §63 与本表为准。

## 8. 2026-12-01 复核更正（源码静态核对）

> 口径：逐项读后端路由 / 服务 / 驱动、前端路由与页面、`package.json`、设置种子。本轮只做静态审计，未跑构建与全量测试；
> 上游 peach / Go OpenList 仓库本机无克隆、联网抓取不可用，上游侧仍以 §2 与 `docs/frontend-reference-analysis.md` 的 2026-10-26 分析为准。
> **2026-12-01 二次更正**：初版 §8 记为「未做」的人物合并 / 别名、字段所有权 + 人工复核、字幕轨道切换 / 旋转，
> 实际均已随迁移 `AddMediaReviewAndPersonMerge` 落地，已并入下方「已落地」清单。

### 8.1 文档漂移（已就地改正）

1. **前端栈**：不再使用 Element Plus。`package.json` 已无 EP，UI 为自研 `frontend/src/ui/*` + `vxe-table` + `echarts`
   （提交 `26293f1` / `3c8e353` / `3836356`，对应主计划 §62）。
2. **驱动数量**：具体驱动 9 个，新增 `Cloud/Pan115`、`Cloud/PikPak`（提交 `dfe5498`，2026-10-25）。
   §7 的「7 个」「云驱动 1 / 89」已过时；现记 3 / 89（115 / PikPak 只读）。
3. **统计 / 标签 / 任务中心**：`/media/stats`、`/media/tags`、`/media/tasks` 已改为重定向到 `@manage`；
   媒体左栏只剩「浏览」组与「我的」组（收藏 / 标记 / 未看 / 播放列表 / 口味）。
4. 用例数 **686**（`tests/OpenList.Tests` 中 686 个 `[Test]`，初版记 673，新增人物合并 / 复核 / 字幕用例）。
5. **人物合并 / 别名、字段所有权 + 人工复核、字幕轨道切换 / 旋转**：初版记为未做，实际已落地，见 §8.2。

### 8.2 已落地（初版 §8 误记为缺失，此处更正）

1. **人物合并 / 别名**：`MediaPerson.AliasesJson` + `MediaAliases`；`POST /api/media/manage/catalog/persons/{id}/merge`
   与 `/aliases`（`CatalogEndpoints`）；前端 `PersonDetail.tsx` 支持别名增删与合并对话框，
   API 为 `mediaMergePersons` / `mediaSetPersonAliases`。
2. **字段所有权 + 人工复核**：`MediaFieldOwners`（manual=3 > nfo=2 > provider=1，低优先不覆盖高优先）；
   `IMediaReviewService` + `GET /api/media/review?threshold=` 与人工修正端点（`ReviewEndpoints`）；
   管理台 `pages/manage/media/MediaReview.tsx` 挂 `/@manage/media-review`。
3. **字幕轨道切换 / 旋转**：`MediaPlayer.tsx` 支持多字幕轨道选择（`activeTrack`，-1 关闭）与
   `rotate()` 0/90/180/270，换集时轨道与旋转复位。

### 8.3 仍然存在的差距（按优先级）

1. **P2 云驱动**：9 个具体驱动 / 89 个；115 / PikPak 只读（`NoUpload => true`），其余 14 个待移植。
2. ~~**P2 115 / PikPak 离线下载工具**~~ **已落地（2026-12-02）**：`IOfflineDownloadDriver` +
   `CloudOfflineTool`，工具名 `115 Cloud` / `PikPak`，任务类型 `115_down/115_transfer`、
   `pikpak_down/pikpak_transfer`。未在真实账号验证。
3. **关注更新流**：仅 TMDB `combined_credits`（`TmdbPersonFeedProvider`），RSS / 站点连接器未做。
4. **OpenList 底座**：BitTorrent 无下载引擎（`/api/fs/torrent/generate` 与遗留 `list|info|add|cancel` 均为 501）；
   `IFileSystemDirectUploader` / `IFileSystemWithDetails` 无实现；`/debug/pprof/*` 无；`search_index=bleve` 回退实时搜索。
5. **刻意不做**：Peach 的双机同步 / ledger 备份、JAV 专用源；OpenList 的分享 / 站内信 / 角色 / BasePath（单用户产品已移除）。

## 9. 2026-12-03 补齐：番号来源链

原先 `code` provider 只有一条「用户自填 `{code}` URL 模板」，没配就完全不可用；
同时 §6 把 Peach 的 JAV 专用源整体排除。本轮按 Peach `SOURCES.md` 的**行为**（不复制代码）补成来源链。

### 9.1 做了什么

| 项 | 内容 |
|---|---|
| 形态分类 | `CodeClassifier`：有码 / 素人 / 无码 / FC2 / 韩国 MIB / 其它，决定问哪些站 |
| 来源 | `r18`（官方 JSON，免配置）、`javbus`、`javdb`、`avsox`、`custom`（旧 API 模板） |
| 路由 | 有码 r18→JavBus→JavDB；素人 JavBus→JavDB→r18；无码 JavBus→JavDB→AVSOX→r18；FC2 只问 JavDB；韩国 MIB 不问 |
| 停法 | 标题 + 封面 + 年份 + 演员齐了就停；单家 12s、整链 25s 预算 |
| 合并 | 链序优先取字段，类别/演员取并集；封面取第一个有图的来源 |
| 置信度 | 两家标题一致 0.95 / 单源官方 0.85 / 单源社区 0.65 / 说法不一 0.50 → 后两者进「人工复核」（阈值 0.75） |
| 设置 | `media_code_sources` + 四家 `base_url` + JavBus/JavDB 的 Cookie（Group 12） |
| 图片 | 封面下载自动带同源 Referer（番号图床防盗链） |
| 代理 | 进程级 `--proxy` / `OpenList__Proxy` / `appsettings.json:Proxy`，作用于 tmdb/opensubtitles/code/resource_search 四个客户端；桌面设置页可填，拼成核心启动参数（详见 `code-source-chain.md` §5.1） |

### 9.2 复用了已有的什么

- `IMetadataProvider` / `MediaMetadataService.ApplyCoreAsync` 原样不动：来源链只是让 `GetAsync` 能返回内容，
  字段所有权（manual > nfo > provider）、NFO/海报写回、`MetadataProvider="code"` 这些语义全不变。
- `MediaMetadata.Confidence`（新增可选字段）把链算出的置信度接到既有的 `MediaItem.MatchConfidence`，
  于是「低置信度 → 人工复核」这条 2026-12-01 就落地的能力直接生效。
- `Task` 控制、限流、`/items/{id}/scrape?provider=code` 端点、整库刮削（固定走 TMDB）都不受影响。

### 9.3 验收

- `dotnet build` 0 error；全量 TUnit 通过；新增 `MediaCodeSourceTests` 14 例（形态分类、两家站点的 HTML 解析、
  JavDB 两步查询、链的顺序/停法/置信度/韩国不查）。
- 受影响的 3 个旧用例按新语义改写：默认内置来源=已配置、`none` 才关闭、自定义 API 配置后仍排第一。
