# 无文件作品：真实独立身份与迁移方案（仅设计提案）

- 状态：待实施评审。本文不新增路由、数据库字段、测试 fixture 或产品功能；不代表正式功能已开启。
- 核对基线：`63d64c6023515b8a034b5a8c83a6a4e05171c3a3` / tree `e34d7d090a4bef576f8127e577fcf0884118219d`（2027-01-01）。
- 对应 [接口与界面设计](03-api-and-ui.md) 中 `/@manage/media-items` 的无文件创建和 `POST /api/media/manage/works`。本批仅讨论**普通库的作品级元数据**，不改变既有目录、播放授权、分级及发布、候选隔离、物理执行。

## 1. 当前模型与实际阻塞

| 位置 | 基线行为 | 无文件作品不能直接套用的原因 |
|---|---|---|
| `src/OpenList.Media.Domain/Domain/MediaItem.cs` | `Id` 是 long 主键，`DirectoryPath` 是非空字符串，含 VFS 目录语义。 | 空目录不能代表独立业务身份。 |
| `src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs`（约336行） | `(LibraryId, DirectoryPath)` 唯一索引。 | 同一库内反复填空串只能存一条；库根、随机伪路径则冒充物理位置。 |
| `src/OpenList.Media.Domain/Domain/ResourceWorkGraph.cs` & `Data/ResourceWorkGraphConfiguration.cs` | `MediaWorkOwnership.ItemId` 已明确沿用旧 ItemId；会员关系按 LibraryId/ItemId，`ResourceGraphReceipt.RequestId` 唯一。 | 不需要另造一个与作品主键竞争的公开 ID；但现 ownership 没有指向旧 MediaItem 的 FK（明确等待旧删除迁移），不能仅靠 receipt 判断身份存在。 |
| `Data/OpenListDbContext.cs`（约209–237行） | 普通目录从库根、预留保留范围、可见文件/global query filter 证明可见；无文件的旧目录作品也有目录。 | 真正无路径不能沿用“目录在库根下”的授权，也不能把旧无文件记录自动认成独立作品。 |
| `Services/MediaGraphConsumerAccess.cs`（约38/101行）、`MediaLibraryService.cs`（约675/771行） | graph 会员及文件查询检查源库目录；图像也要求可验证当前片源及目录隶属。 | 独立图片不是 VFS 文件，没片源不能得到既有图像、播放或下载权限。 |
| `Services/MediaLibraryScanner.cs`（约464/485行） | 从 IgnoreQueryFilters 全库普通记录按 DirectoryPath 建字典，后续扫描按目录归并/修复。 | NULL 可能使字典失败；伪路径可能被误配、误标缺失或删除。必须先排除独立作品。 |
| `Services/PrimaryMetadataService.cs`（基线新增 EligibleItems） | 普通候选集合与分页同步工作台共享，使用原 global filter，核验主管库、会员、policy、非保护/非离线。现有无文件 fixture 仍是具有真实目录字段的作品。 | 不能把独立作品塞进旧 global filter 或同步队列。独立创建后需要单独、可证明的管理捕获；普通集合不变。 |
| `Services/MediaLibraryService.cs:274` | 库删除从 IgnoreQueryFilters 删除该库所有旧 MediaItems，图谱 ownership 无旧 Item FK。 | 现有删除可能删掉独立主键但留下权限/receipt，因此第一阶段须禁止删除包含独立作品的库，不能仅隐藏列表。 |

基线搜索得到 39 个非迁移源文件引用 DirectoryPath，`src/OpenList.Media` 内约 69 个 `MediaItems.IgnoreQueryFilters` 使用点。数量只是审计范围，不代表每处都有漏洞，也不代表已改造。以下新方案是前置设计，不是已执行安全迁移。

## 2. 方案比较与取舍

| 方案 | 优势 | 代价与结论 |
|---|---|---|
| A. 独立草稿卡片表（DraftWorkId GUID、无 MediaItem） | 完全不碰旧路径约束，快速提供临时准备列表；旧客户端完全隔离。 | 草稿 ID 不是已有 ItemId。刮削、图谱、历史、收藏、同步需要平行模型或发布转换；不能兑现当前设计的“无文件作品即真实作品 ItemId”。可作为范围缩减的可选过渡，不冒充正式作品。 |
| B. 统一 MediaItem；显式 WorkOrigin + nullable DirectoryPath | 同一个 ItemId 贯穿主管库、人工字段、元数据版本和后续播放源；不造路径，旧目录记录保留。 | 真迁移：数据库、扫描、删除、旧消费者及备份均须分阶段验证。**推荐目标模型，先进行兼容基础，后再开启隔离管理入口。** |
| C. 空串、库根、`/`、随机或保留名称的“虚拟目录” | 表面无需改 schema。 | 唯一冲突或伪造 VFS 身份，可能参与扫描、下载、重命名、路径校验、归属和权限判断。禁止；也不能把 ItemId 拼成路径以绕过唯一键。 |
| D. 另建永远独立的站点作品表、所有旧消费者双模型联合 | 可以避开旧 path NOT NULL。 | 需建立跨表权威 ID、重写全部旧消费者，长期维护两套元数据、图谱和历史；不是最小可审计实施。 |

选择 B，不要求全域兼容在第一阶段启用，不用 A 模拟 B 的验收。若旧库无法证实安全迁移，停在前置审查或使用明确标注的 A 草稿功能另行评审，不能降级为 C。

## 3. 目标身份、数据及迁移合同

- 逻辑模型：现有 `MediaItem.Id` 对所有作品唯一、保持不变；增加非空 `WorkOrigin`（Directory=0, Standalone=1），`DirectoryPath: string?`。Directory 原有业务语义（仍需真实规则验证）；Standalone 必须为数据库 NULL，不能有任意伪 VFS path。禁止从标题、零文件、空串或缺失目录推导种类。不新增面向用户的第二个作品 ID。
- 逻辑检查约束：`(WorkOrigin=0 AND DirectoryPath IS NOT NULL) OR (WorkOrigin=1 AND DirectoryPath IS NULL)`。未知枚举拒绝。原 `(LibraryId, DirectoryPath)` 唯一键继续约束旧真实目录；SQLite、PostgreSQL 的通常 NULL-distinct 语义允许同库多条独立作品，需验收本项目生成 DDL 的实际行为，若需明确部分索引只接受等价 `WHERE DirectoryPath IS NOT NULL`，不能降低旧路径唯一性。
- 旧所有记录（包括没有 MediaFile、路径异常、根预留、已缺失、额外来源/分级历史等）默认 WorkOrigin=Directory，原路径/ID/归属/历史原封保存。不修复旧目录字符串、不批量改变 reference、不补建虚构图谱、无新 reader grants。预检若发现旧库违反原非空合同或数据无法解释，记录阻断，不能静默迁移。新独立作品初期要求零 MediaFile、零播放 Unit、零 Resource/片源 link、零 directory sync target；不是“已缺失”记录。
- `MediaWorkOwnership` 及同一主库 included membership 是权威关系，`MediaItem.LibraryId` 与主库初期一致。保持 revision 1、未归档；当前所有身份关联合同不因“无文件”变宽。原 `ResourceGraphReceipt` 唯一 requestId 可复用为创建 receipt；使用独立 operation 前缀和规范化输入指纹，生成稳定真实 ItemId，事务写入。不要为同标题建全局唯一限制或推测已有作品；同请求重放仅返回同一已提交业务结果，同键不同 actor/请求内容/操作一律 409。
- 管理端 DTO 显式 `workOrigin` / 无路径显示“未添加片源”，不将 NULL 转成库根、位置链接、可复制路径或播放器 URL。历史普通 Web/兼容客户端 DTO 对旧目录作品不变；初期 standalone 不返回给旧路径依赖 API，更不把被遮蔽的 `directory_path:""` 当作数据库身份。

### 3.1 SQLite 与 PostgreSQL

1. 精确迁移前取**合成**升级库，确认 schema version、实际 nullable 属性、主键、索引、约束、引用及库内可见性。先有零业务写的兼容基础：EF 双程序集 `src/OpenList.Migrations.Sqlite`、`src/OpenList.Migrations.Postgres` 各自 migration/designer/`OpenListDbContextModelSnapshot.cs`，同时更新模型映射。
2. 旧数据统一填默认 WorkOrigin=0；DirectoryPath 不做回填或重写；创建/恢复读取必须检查实际列和约束而非只看 migration 名称。PostgreSQL 预期 ALTER 增列/去 NOT NULL/增加 CHECK，须验证实际数据库和索引定义，保留 sequence、FK、现有唯一约束及已有记录。
3. SQLite nullable 修改需要原 `x_media_items` 表重建或等价迁移。用 EF 真实 SQLite migration 的实际生成脚本核验，不写未经审查的手工删表 SQL。验证 ID、sqlite_sequence、索引、FK、外部表关联、原业务历史、表/列及行数；完成后 `PRAGMA integrity_check`、`foreign_key_check` 无问题，旧重复路径仍失败、同库多个 NULL 独立作品成功、非法 kind/path 组合 SQL 级拒绝。任何失败都不保留半完成版本或打开创建。
4. 重要现有阻塞：`LegacySchemaAdopter.cs` 根据当前模型补新表，并只补白名单旧 migration 的 AddColumn，然后将**所有** migration history 登记为已应用（约70–159行）。仅添加 EF migration 不能使历史 EnsureCreated 旧库的 DirectoryPath 变 nullable；还要设计采用同一经过验证的转换/预检，覆盖 `DbInitializer.MigrateSchemaAsync` 兼容补丁与跨库 `DatabaseMigrator.MigrateAsync`。若结构不满足，必须阻断启动该能力/拒绝盖章；SQLite 重建/约束不能靠静默吞异常的补列逻辑。评审决定事务、备份点及恢复方式后才能实现。新库、历史有迁移库、无迁移史旧库、局部失败样本分别验证，不改用户真实库。
5. 不提供“降级时 NULL 改空串/伪路径”的 Down。若曾创建真实 standalone，旧 schema 无法表示，降级应明确拒绝并使用同版本备份/人工迁移方案；允许无 standalone 的合成旧库回归验证。版本升级/回滚 gate 不得因配置恢复而打开。

### 3.2 备份、恢复与持久化权威

- `BackupSchema.cs` 依赖顺序已有 media_items 20、ownership 42、membership 43、receipt 46、primary metadata 47/48。现 `ResourceGraphRestoreGuard` 保护 receipt/ownership/membership/资源关系，但未验证 MediaItem 本身的身份类型和路径；新增 standalone 的不可降级证据（stable ItemId、WorkOrigin、DirectoryPath NULL、主库、创建关系/receipt 一致）。早期备份或被篡改 backup 若保留 receipt 却丢弃/替换 item、恢复成 Directory、恢复伪路径或新片源，应拒绝；不凭 receipt 恢复身份、权限、资源链接。普通历史恢复保持旧合同。
- 旧备份缺少新增列只可按原 Directory 语义解释，全等兼容性需真实 SQLite/PG 恢复/跨 provider 转换验证；已有真实 standalone 时旧备份不得清除已成立的身份与操作证据。正常备份/恢复时 gate 默认关闭，恢复不触发自动刮削/播放。Archive/取消/删除另行设计，不允许借用旧删库/清理路径绕过 receipt。
- `PrimaryMetadataService.Fingerprint` 原 fingerprint 是普通作品元数据字段集合。第一阶段保留目录作品现有版本化 hash/已保存 preview 语义；新增独立身份的 fingerprint 单独带类型/NULL 合同、owner/policy/item revision。不能直接改所有 legacy hash 导致已发出普通候选无故失效，也不许新的 kind 变更复用旧候选。

## 4. 分期与界面

### S0：兼容基础（创建始终关闭）

- 只完成双数据库迁移、模型/DTO 约束、现有普通目录/额外来源/旧无文件记录的原行为回归及明确 standalone 排除。Global filter 增加显式类型路径分支，第一阶段普通所有客户端/查询不返回 standalone（包括缺失/所有权空等错误状态）。旧 `IgnoreQueryFilters` 调用按下表分类，不能假定 global filter 即能保护。
- 清理、库删除、自动扫描/抓取、同步及记录维护显式排除新 kind；若删库将丢失 standalone 权威则以 409 阻止，显示待人工处理。不开放创建、角色授权、reader grants 或任何正式使用。先完成合成 DB 升级/回滚/备份验证。

### S1：隔离管理-only 创建和元数据

- 计划路由 `POST /api/media/manage/works`（对应03），以及有界分页读取 standalone 列表/单项管理详情；明确 admin+loopback+独立 StandaloneWorkRuntime gate（默认 false，真实隔离注入启用，PrimaryMetadataRuntime/ResourceGraphRuntime 既有控制独立保留）。已有普通工作 API 不混入新 kind；实际列表仅管理可见，不能因为创建而影响媒体库公开卡片数量与历史。
- 请求最小 `{ libraryId, title, type, year?, requestId }`。后端独立验证：已存在、ordinary、当前非保护/非任何出版历史/非offline、合适库类型且合法，title 正常非空长度上限及控制字符检查，具体作品类型 Movie/TvShow/Code，混合库必须明确具体类型（不自动从路径猜测 Mixed），可选年份合理整数，UUID requestId。初期不接收目录、文件名、路径、外部 ID/URL、资源 ID、ACL、图片字节或任意 provider 配置。需要 root config 关系时仅检查库自身当前合法配置，不把其 Path 赋给作品或用它证明独立作品有素材；无有效普通库/当前权限时拒绝。
- 采用现有 maintenance permit + library lease/version 检查（按既有锁次序）、事务写入新 MediaItem、归属及主库会员、标准 receipt；返回真实 itemId、primaryLibraryId、revision 与 no-files 状态。初始题名和人工年份标记 manual field owner；未提供年份保持 NULL；不生成播放 Unit、File、Resource、目录/NFO、同步目标、收藏/观看/片源 grants；不自动查 provider。未知网络响应只允许同 requestId 精确重放并读取权威结果，禁止自动生成新键或盲重试。
- 复用现有主控 metadata policy/owner/revision、SDK preview/apply/history/独立图片内容路由，但为 standalone 新增明确的**管理捕获**，只在 S1 独立 gate + admin 经授权且 ItemId、NULL kind、主库关系真实、当前无片源时进入。普通 `EligibleItems` 集合（含同步工作台）原样，不通过 receipt 或任意 IgnoreQueryFilters 放行；独立详情以精确受控查询替代，身份校验覆盖 provider、history 及应用事务前后。仅手动搜索/选择/比较/确认；自动 worker（当前从所有 ownership + policy 拉候选）、侧写 sync、legacy scraper、外部源图直链一概不得自动运行或创建目标。手工标题/年份不被首次刮削默认覆盖。
- UI 位置：`/@manage/media-items` 现有作品管理页，单独的“无文件作品”管理视图及“新建无文件作品”按钮。Apple HIG/管理紧凑布局，深浅双主题：主库（显式选择）、标题、类型、可选年份；弹窗确认只写业务记录，明示不会访问文件；保存中禁重复、服务拒绝/版本冲突清晰、未知请求按原 ID 查回。列表卡/行显示“未添加片源”，管理详情正常展示元数据及历史；隐藏打开资源目录、复制路径、播放、下载、删除磁盘；独立图仅通过当前既有管理授权读取，不能渲染原 provider 路径。未启用/旧 server 不显示新建能力。没有凭证、真实外部服务或生产图像的验收。
- 退出、关闭 gate 后所有 standalone 的管理写/消费仍关闭；已经存在的数据保持，有清晰阻断信息但不自动删除。暂不提供删除、转主管库、公共预览或上传附着；旧库删除受 S0 阻断。

### S2：普通客户端元数据可见性（独立评审）

- 仅在已证明当前普通 graph library+work 精确 ACL、有明确有效 membership、主库和库配置合法且非保护范围时，standalone 可见于新明确元数据 DTO；Graph gate 关时继续 deny。物理 root 查验只能说明库配置，不作为作品来源。普通 legacy CanSeeItem 不得把 NULL 或空路径映射到 library.Path 继承权限；现 `IsPathVisible` 实现甚至是恒真兼容路径，不能作为 standalone grant。检验匿名、其他账户、跨库目标未授予、原权威变更和失效旧 ID 均不泄露 metadata；旧普通目录 ACL 不变。
- 当前 no-file 列表结果为空而非假 FileId；播放器/播放信息/文件状态/播放标记/观看历史或资源链接不得从 ItemId 推导物理权限。可单独规划作品级收藏/待看（不写 file history），但初期不改变个人聚合、首页/统计和 Jellyfin 兼容列表/卡片；这些消费端以新的无片源语义逐项验收后才开放。图片独立 BLOB 按 metadata 对象权限，不暴露路径、不走旧直接文件路由。

### S3：首次真实片源与后续版本（另行设计）

- 本期**不实现**。旧 `ResourceGraphManagementEndpoints.CaptureAsync` 要求已存在的 ItemId/FileId、真实 owner directory/path、root/claim/storage/NTFS版本证据；standalone 没这条目录证明。不可把新 kind 当成免检入口，不自动造 MediaFile 或使用旧 path fallback。未来必须显式选择真实 ResourceId、完成当前证据/权限/适用根/既有读取门禁，由真实确认创建关联，保留作品 ItemId 并证明无隐式路径占有。
- 推荐未来继续以 standalone 身份表达作品，真实 VFS 路径存在于显式资源/片源对象中，而不是“有片即变回目录身份”。如果评审选择转换为 Directory，必须明确真实唯一目录、不可复用历史权威、原 ID 稳定、版本/并发/索引冲突、所有旧路径消费者的重新验收；两种模式不可在 S1 混用。

## 5. 旧消费者迁移清单（逐入口验证，不是盲改所有调用）

| 类别/基线文件 | S0/S1 处理边界 | 后续验收 |
|---|---|---|
| Scanner、`MediaLibraryScanner.cs`（LoadItemDictionary/scan scope）、`MediaMetadataService.cs`（路径判别、旧抓取、出生地图片）、`MediaKeywords`/SeriesFolders/Rules | 扫描原普通范围，IgnoreQueryFilters 查询在进入目录字典、归并、缺失、路径规则前过滤 kind；worker 候选排除 standalone；禁 legacy WriteNfo/artwork | 同库两个独立作品+真实目录作品，完整扫/增量扫/空扫后独立身份不变，原普通扫描更新一致。 |
| 库配置和删除 `MediaLibraryService.DeleteAsync`、路径调整 `MediaBridge.Association.cs` | 删库若含 standalone 409，路径规则仅真实目录；旧 Legacy delete 不得留 orphan ownership/receipt | 拒绝后完整 DB 原状态；非关联普通库的旧删除行为通过回归。 |
| 清理 `MediaCleanupService.cs` / `PhysicalCleanupReview.cs` / `MissingReview.cs` | standalone 永远不是“零文件的可清理目录”；退出全部物理 preview/confirm、目录路径和 orphan 文件 cleanup | 不生成任何删除/移除/改名/写盘计划，不把旧正常 Missing 或零文件目录误分类。 |
| Intake、资源身份与 Additional-root `ResourceIdentityEndpoints` / `ResourceIntakeDecisionEndpoints` / `ResourceDirectoryIdentityEndpoints` / `LibraryRootAdditional*Endpoints` | 既有真实 owner/alias/claim/NTFS 证据一字不放宽，当前不接受新 kind | 对独立 ItemId+真实隔离文件尝试不会获得关联/写操作，旧合法邻接保持。 |
| 分级与发布 `ContentGradeProjectionEndpoints` / `ContentPublicationRuntime` / `ContentPublicationLifecycleSource` | standalone 新模型仅普通非保护库；既有路径型发布明确排除新 kind | 旧发版/撤销/备份证据不受影响；没有新发布许可、内容读取或传输切换。 |
| 下载 `EpisodeDownloadService` / `MediaBridge.Episodes.cs`、目录/资源关联 `MediaBridge.Association.cs` | 现有下载 target 绑定 DirectoryPath，不能把 standalone 写进根目录；禁止新 kind 的旧下载目标/资源库跳转/目录移动 | 真实目标不可生成、无新任务/文件，普通下载既有锁/证据保留。 |
| 普通用户 `MediaCatalogService`、`MediaLibraryService.CanSeeItem[Async]`、`MediaGraphConsumerAccess`、个人状态/首页/收藏/统计/playlist | 旧普通集合不返回 standalone；普通 path/null compat 不推导 ACL；新作品不产生旧文件/聚合记录 | S2 后另证分页、计数、仅作品级收藏、no-file 不冒充已看、真实 Missing 和历史不回退。 |
| 客户端兼容 `ClientMediaEndpoints.cs`（Browse/Card/MovieCard/SeriesCard/LegacyFiles/Resolve）、所有旧 ItemId / FileId 钩子 | S1 管理专用、旧 DTO 不混入 NULL 路径对象，不假造 MediaSource/总时长/播放位置；旧 ID 不变 | S2 需要逐个真实请求验证 Jellyfin/兼容列表、详情、无片源、文件 URL 404、旧合法播放不受影响。 |
| 资源/Web `frontend/src/api/media/types.ts`、`MediaActions.tsx`、`MediaItems.tsx`、`ItemDetail.tsx`、`MediaReview.tsx`、`MediaCleanup.tsx` | 管理 standalone DTO 区分 kind/no source，现有旧目录类型/路由行为不变；无打开资源位置/复制路径/播放或清理动作 | 1440/390 深浅响应式、交互明确、旧字段/历史与相邻作品同原样。 |

## 6. 计划验收及发布阻断（均未执行）

| 编号 | 可重现合成场景 | 必须结果 |
|---|---|---|
| SW-01 | 双 provider 新库、有迁移旧库、未登记迁移的历史库、失败恢复/重试；普通记录含两个不同真实目录、两条同名不同 ItemId 和合法零文件历史 | 新 kind 默认 Directory，旧路径/ID/图谱/字段/个人记录不改；无旧库部分登记/无丢索引/无FK问题；实际迁移+完整 rollback 能力按状态限制。 |
| SW-02 | 同库创建 2+ 个标题相同的 standalone，另尝试重复旧 LibraryId/DirectoryPath 和非法 origin/path | 同库独立多个 ID、NULL，两次不互吞；原目录唯一性不放松；非法 kind/path、伪路径、空 root 拒绝数据库/服务约束。 |
| SW-03 | 隔离真实 Kestrel/SQLite + 临时真实 PostgreSQL，门关/admin+非admin/远程/保护/离线/无主库/错误类型及请求参数 | 门关闭/越权拒绝；无作品、receipt、图谱、外部调用；普通有效库显式创建一次。 |
| SW-04 | true concurrency、短暂断网/未知响应、相同 requestId、异 actor/输入、前后 authority/版本变化、事务故障注入 | 原 ID 同请求结果、只产生一条创建 receipt/owner/membership；拒绝错配；中断不留无主 ID 或孤立 receipt；无 reader grant/片源/NFO。 |
| SW-05 | 管理 work "no file" 手动搜索、比较、应用、历史、独立 PNG；合成官方 resolver/transport 请求计数 | 创建不调用 provider；只显式搜索/确认才通过当前 authority；保护标题/年份、保持候选与实际 history；原字段/图片 token/路径不泄露，旧 ordinary 候选 fingerprint 不变。 |
| SW-06 | 真实 Window Edge 1440/390 双主题、管理无文件视图入口、旧API/门关闭、重复/未知错误/回读、无片源详情 | 管理按钮与可视状态对应；实际服务器 ID、NULL、0 files、原库和标题准确；旧服务器无法新建；无路径/播放/下载/磁盘删除入口，无横溢出、无 fake API。 |
| SW-07 | 普通扫描/完整/增量/空扫描、旧路径匹配、旧清理/缺失/重命名/下载/自动刮削/同步、分级发布、删库 | 所有新 standalone 只保留管理身份、不污染旧目录字典/任务/权限；删含 standalone 库拒绝；旧真实 Missing/普通无文件/邻接正常；原门禁不放宽。 |
| SW-08 | 备份/恢复：当前同版本、旧备份、删除 item 但保留 ownership+receipt、替换类型/伪路径、跨 SQLite/PG | 正确备份保留新身份与原旧目录关系；不复活旧权限、不接受孤立/替换身份，不以 restore 启用创建/自动任务；真实双库验证后方可继续。 |
| SW-09 | S2 前任意普通用户/Web/兼容设备/首页/总数/收藏/文件状态/路径接口 | 独立记录不见，无 MediaSource/FileId/播放/猜测来源；旧真实目录及原历史保持原结果。S2 另立同库/跨库 work+library 授权矩阵和 metadata-only 浏览、个人统计合同。 |

S0 及 S1 任一必需项未证实，不可宣称完成无文件创建，更不能开放正式功能。S2、S3 独立评审；默认关闭所有新的业务入口，保护原正式服务、真实媒体/数据库、外部源和全部相关安全隔离。本文不含账号、真实路径、私人数据、运行结果（除基线源码观察外），不产生生产迁移、正式操作或远端发布。


> S0 可行性补充：[真实 SQLite / PostgreSQL 隔离 schema 演练记录](standalone-work-schema-rehearsal.md)。正常模型迁移 SQL 已在合成数据库验证，尚未注册或实现任何产品迁移、adoption 修正或旧消费者迁移；新建业务继续关闭。


> S0-b 已实现严格目录型来源字段及双提供方加法迁移/接管；实际 Windows 93/93 + 独立 PostgreSQL 8/8。`DirectoryPath` 仍非空、无独立作品业务入口：[S0-b 实施与验收](standalone-work-origin-foundation.md)。


> S0-c 精确消费者盘点和四分片：[目录型消费者清单](standalone-directory-consumer-inventory.md)。
