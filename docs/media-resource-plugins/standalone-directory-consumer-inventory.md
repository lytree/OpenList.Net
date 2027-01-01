# S0-c：目录型消费者清单与分片兼容设计

基线精确 `de6aae3dfaf8b5400093b0c1867fb8a915081821` / tree `0579d114bcdc85adb81f8da28e88c2253fa351ce`。仅静态仓库源码核对。S0-b 的数据库仍 `DirectoryPath NOT NULL`、`WorkOrigin=0`、原唯一目录索引；本清单不是开启独立作品、放宽读取权限、增加 API 或执行正式 DB 迁移的许可。

## 精确清点与口径

- `git grep -n DirectoryPath HEAD -- src ':!src/OpenList.Migrations*'`：136 命中行 / 40 文件（旧 39 + 新增 S0-b `MediaWorkOriginSchema`）。
- `git grep -n IgnoreQueryFilters HEAD -- src ':!src/OpenList.Migrations*'`：所有实体 130 命中行 / 38 文件，其中 `MediaItems.IgnoreQueryFilters` 精确 73 命中行。旧方案的 69 不能与不同口径/提交的数量直接比较。
- `git grep -n directory_path HEAD -- ':!src/OpenList.Migrations*' ':!docs/*' ':!tests/*'`：39 命中行 / 19 文件，包含验证脚本和兼容 DTO；不能只统计后端 C# 名称。

以下是对 40 个文件的互斥功能分组；路径应按目录型实体明确判断，不要把空路径或无文件等同 standalone。

| 分组 | 文件数量 | 文件名 / 职责 |
|---|---:|---|
| schema/domain/search | 6 | `MediaModelConfiguration`, `MediaWorkOriginSchema`, `OpenListDbContext`, `MediaItem`, `MediaTextIndex`, `MediaKeywords` |
| 扫描、root、目录整理 | 19 | `AdditionalRenameSuccessfulReconciliationLedger`, `IMediaCleanupService`, `LibraryRootAdditional{Intake,Metadata,Rename,RenameResolution,Scrape,SuccessfulReconciliation}Endpoints`, `LibraryRoot{Canonical,Reservation}Endpoints`, `Resource{DirectoryIdentity,Identity,IntakeDecision}Endpoints`, `MediaLibraryScanner`, `MediaCleanupService`, `MissingReview`, `PhysicalCleanupReview`, `SeriesFolderRules`, `SeriesFolders` |
| 内容分级/发布 | 5 | `ContentGradeProjectionEndpoints`, `ContentPublication{Artwork,LifecycleSource,PersonArtwork,Runtime}`（仅列入消费者矩阵；本片不做受阻播放/HLS相关改动或新测试） |
| ACL/业务读 | 4 | `ResourceGraphManagementEndpoints`, `MediaCatalogService`, `MediaGraphConsumerAccess`, `MediaLibraryService` |
| 元数据与旧兼容入口 | 6 | `MixedScrapeRule`, `EpisodeDownloadService`, `MediaMetadataService`, `MediaBridge.{Association,Episodes,Governance}` |

130 条忽略过滤器的实际命中分组：`Data/MediaTextIndex` + `OpenListDbContext` 7行/2文件；两 `AdditionalRename` ledger 5/2；内容分级及发布 29/9；Root治理 37/9；Plugin landing 2/2；Resource identity/Graph管理、membership/ownership/candidate/decision及 `MediaBridge.Association` 33/8；scanner、LibraryService、PrimaryMetadata、GraphFoundation、SeriesFolderRules、WatchSession 17/6。**不能全部替换成目录型查询**：物理冲突检测及全域历史/审计需要保有原始跨类型记录；正式业务允许的查询需明确类型及现有 authority，不能把历史 raw 读取当作授权。

前端 TSX：`api/media/types.ts:115` `directory_path: string`；`MediaActions.tsx:176–178` 与 `ItemDetail.tsx:1348–1355` 已有非空守卫，不过未来需单独说明 metadata-only、隐藏无能力的打开目录/复制路径等操作；管理 `MediaItems.tsx:768,814`、`MediaReview.tsx:127,137` 当前直接显示路径。现 Graph DTO 的空字符串是有意掩码，不是判断真实 WorkOrigin 的方法。旧 DTO/客户端行为必须兼容，不能让空路径回退为库根。

## 分片顺序和验收边界

- **c1 普通目录型扫描、series、missing**：`MediaLibraryScanner:464` 建目录字典，:669–703 终态提取、retention 和 Missing；`SeriesFolderRules` 目录键和 raw file 冲突证据；`MissingReview` 目录项 Path 与确认阶段。引入明确的目录来源 typed projection；保留原路径值、不虚构目录、不以有没有文件判型；现有 root/ownership 验证、ordinal key、raw 跨边界冲突查询、retention、历史与归档不变。用真实合成普通 VFS 文件扫描/series 预览确认/missing 读、真实普通无文件和历史 Missing/个人状态/邻接，以及 raw 跨根冲突回归。S0-b 仍 DB 禁止其他 origin，不能构造 pseudo standalone。额外 root canonical dictionary、一般 physical cleanup 与未适配的其他扫描旁路不在 c1 当前窄范围，不宣称全部目录型消费者迁移。
- **c2 读取/ACL/兼容 DTO**：`OpenListDbContext` 全局过滤（尤其 `/` 及 library root 条件）；`MediaLibraryService:748–784` 与 `MediaCatalogService:593–609`。`IsPathVisible` 当前返回 true，不得用空路径或库根替代未来 standalone 的 metadata-only 权限。`MediaGraphConsumerAccess:38,101` 仍依赖真实 owned metadata 及目录包含关系。明确普通旧 no-file 仍能见、Missing 历史仍保有，未来 standalone 的 metadata-only authority 必须专用；首页/统计/收藏/历史/列表/详情/搜索不得因此默认纳入，所有 path/file 入口显式隔离；同步前端与兼容 API 状态。
- **c3 管理及元数据、Graph 创建/绑定**：`ResourceIntakeDecision:85` `item?.DirectoryPath??...` 对已存在无路径作品有误作新路径回退风险，必须取消这一混义；现 ResourceIdentity/DirectoryIdentity、MediaBridge.Association/Graph Capture 目录工作流必须明确目录型。Membership/Ownership/GraphFoundation 的 raw 查询仍有审计责任；不能用它们扩大来源权。`PrimaryMetadataService` 的 Eligible/Context/Fingerprint 将纯 metadata-only 与 legacy NFO/本地路径、EpisodeDownload、MixedScrapeRule、series、旧 scrape 区分开。当前只允许既有目录型实体；独立候选创建/元数据权限待后续审查。
- **c4 Delete/backup/旧客户端**：`MediaLibraryService` 全库删除 raw items 必须核实依赖，不可静默隐藏 standalone 后留下孤儿，不可自动物理删除。`BackupSchema`、`ResourceGraphRestoreGuard` 等保留完整 ID、receipt、ownership 与旧权限；不放松现有旧版本备份拒绝逻辑，另行验证迁移。将旧兼容读写/路径动作隔离，普通目录历史仍原样。

各片保留原可见目录型业务、真实无文件历史、Missing、邻接和既有保护。SQLite/PG 优先测试实际 provider；无真实 PG 时只标明 provider SQL 或 SQLite、不冒称实测。等 c1–c4 的明确消费者测试覆盖和剩余清单审查后才考虑另一个 nullable schema 的真实独立合成验收；完成 schema 准备也不自动允许创建、外部发起或正式迁移。禁止假目录或伪造 MediaFile 作为测试绕行，不在尚未有安全证明的 HLS 分支中开展新验证。
