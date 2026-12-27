# OpenList.Net 项目审计与产品优化路线图

> **规划中 · 2026-12-26**　静态审计基线 `58bff0f`，复核至 `49bcf74`。本文记录已确定的产品范围和建议实施顺序。P0 尚未实施，成本为相对估计，未绑定发布版本。

开发时请参阅[文件与媒体协同开发手册](project-development-spec-2026-12.md)，按[任务依赖](project-development-spec-2026-12.md#work)拆分工作，并用[验收矩阵](project-development-spec-2026-12.md#qa)核对交付结果。

建议先保护媒体库中的收藏、进度和人工资料。当前扫描在目录读取失败后仍可能清理未读到的记录。随后打通文件与媒体入口，让管理员可以预览入库、手动补集，并避免连播时重复观看同一集。

[路线图](#roadmap) · [P0 数据保护](#p0) · [P1 日常体验](#p1) · [P2 候选能力](#p2) · [五项产品决定](#design) · [验证边界](#verification)

<a id="roadmap"></a>

## 审计范围与路线图

本次审计覆盖文件管理、媒体管理、播放体验、界面设计、自动化、工程质量和产品补充。沿用单管理员与只读访客的产品定位。下表按潜在数据损失、使用频率和前置依赖排序，01–14 对应下文审计项。

| 优先级 | 工作项 | 完成标志 | 成本 |
|---|---|---|---|
| P0 | 01 扫描完整性与个人数据保护、02 挂载实际状态 | 断连时能定位原因，扫描和批量清理均保护个人记录与手工资料，来源不明的旧记录待确认 | 中到大 |
| P1 | 03 网页搜索接入索引、04 大目录单次枚举、08 搜索分组状态 | 已建索引生效，大目录减少重复读取，慢查询不误报空结果 | 中 |
| P1 | 文件与媒体互通、手动预览入库 | 列表批量显示状态并可关闭，双向定位同名文件，确认后只处理选中范围 | 中到大 |
| P1 | 05 刮削队列、07 RSS 入库核验、手动补集 | 合格条目能被处理，管理员确认后才发起补集，重试不重放已完成步骤 | 中到大 |
| P1 | 06 播放列表重试、同集多清晰度连播 | 链接过期后继续原文件，切集不重复播放同一集的其他清晰度 | 小到中 |
| P1 | 09 缺失文件重新关联 | 外部移动后可找回原有个人记录，冲突需核对 | 中到大 |
| P1 | 10 工程回归与文档 | 故障复现、双数据库恢复和关键页面可以重复验证 | 中 |
| P2 候选 | 11 任务问题清单、12 外部播放进度、13 云存储扩展、14 标签建议 | 分别评估收益及接入成本，尚未确定实施 | 中到大 |

**实施顺序建议。** 第一批先补断连与过期清理预览的回归用例，保护不完整扫描和手动清理，展示挂载状态。搜索和连播可以独立推进。手动入库依赖准确的文件关联，补集依赖可靠的库存与任务核对。工程验证随每批交付。

### 参考项目与取舍

- [OpenList](https://github.com/OpenListTeam/OpenList) 重点参考挂载结果、目录缓存和并发请求合并。先复用现有 VFS、搜索索引和驱动扩展接口，按需新增驱动。
- [Peach](https://github.com/peach-mitao/peach) 重点参考离线来源保护、逐项问题清单和跨播放器续播。OpenList.Net 现有批量整理、RSS、任务恢复、S3 直传和实验性 Jellyfin 接口纳入回归范围。[CHANGELOG.md L3–52](../CHANGELOG.md#L3-L52)。

### 已确定的产品范围

文件页与媒体页可以双向定位，入库与补集均由管理员确认。已有定时扫描、下载及 RSS 仍按各自配置执行。

- **[仅优化现有连播](#design-1)。** 同一媒体条目内，跳过同季同集的其他清晰度版本，仍可手动切换版本。保留按文件记录的进度、已看规则和现有数据结构。本轮不增加分段管理、跨目录合并或跨存储切换。
- **[文件管理与媒体中心双向深度互通](#design-2)。** 文件列表批量显示入库状态，可查看对应媒体详情、预览入库。媒体详情可反向定位源文件。设置中可关闭文件页的媒体信息展示。
- **[仅提供手动预览入库](#design-3)。** 管理员选择文件或目录，预览新增、已入库、排除与冲突项，确认后只处理选定范围。沿用已有定时扫描、下载和 RSS 流程，不新增目录监听、自动入库策略或自动整理。
- **[缺集检测与手动补集](#design-4)。** 先核对库存、失联记录、下载任务和 RSS 候选。支持手动搜索资源、确认下载及失败重试，不增加自动补集。
- **[保持现有媒体首页](#design-5)。** 保留继续观看、稍后看、最近入库和最近收藏四个分区，以及现有的本地排序、隐藏设置。筛选预设继续留在媒体库，本轮不增加动态分区、跨设备同步或首页布局编辑。

<a id="p0"></a>

## P0 · 保护已有数据

### 01 目录没读完也可能进入清理

文件服务在目录不可达时可以返回 404。扫描器遇到非 200 或空响应体就正常返回，外层仍可能调用 FinalizeAsync，把未见路径当作已消失文件。失去全部文件的旧条目及关联 UserMediaStates 会被移除。影响包括收藏和续播信息，清理代码操作的是数据库记录。抛异常或取消走另一条路径。[FileSystemService.cs L109–113](../src/OpenList.Infrastructure/Services/FileSystemService.cs#L109-L113)、[MediaLibraryScanner.cs L90–130](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L90-L130)、[MediaScanService.cs L230–265](../src/OpenList.Media/Services/MediaScanService.cs#L230-L265)、[MediaLibraryScanner.cs L456–484](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L456-L484)。

**建议 · 中等成本。** 先让列目录失败进入现有失败处理。检测分页提前结束、根挂载丢失或扫描中被替换。保留已落库的新增批次，禁止本轮移除旧记录或更新成功时间。记录失败范围和原因，界面提示“本次扫描未完成，已保留旧记录”。

**验收。** 建立两个条目并记录原 ID、收藏、播放位置。让根目录、子目录和第二页分别失败，再模拟取消和正常空目录。失败场景移除数为零，重跑不重复入库。需补测驱动把异常折算成成功空列表的情形，单靠响应码无法识别。现有中断测试可扩展。[MediaCodeDomainTests.cs L296–325](../tests/OpenList.Tests/MediaCodeDomainTests.cs#L296-L325)。

#### 完整扫描后的保留规则

**仅保留有个人数据的失联条目。** 完整扫描确认缺失且确定无个人数据的记录，经确认后清理。读取失败、取消或来源离线时，本轮不执行移除。

**手工维护的资料全部受保护。** 手工修改、人工指定匹配、锁定字段、导入资料或自建标签，任一项都足以保留条目。即使从未收藏、观看，或手工填写后没有锁定，也保留。

**旧库来源不明的失联条目进入待确认列表。** 默认保留，排除在普通批量清理之外。用户可批量查看、确认保留或确认清理。已有个人记录或明确手工资料的条目直接保护，避免重复要求确认。

**判定顺序。** 先验证本轮扫描完整，再检查是否有明确保护依据，最后区分旧库来源不明和确定无个人数据两类。任一保护依据成立即可保留。下表中的跨路径重新关联由 P1 的 09 完成，P0 先确保原始记录可恢复。

| 扫描时发生什么 | 用户看到什么 | 系统如何处理 |
|---|---|---|
| 网盘离线或子目录读取失败 | 本轮未完成，可查看失败目录 | 保留旧索引和个人状态，不执行移除 |
| 盘已恢复，已确认为原文件 | 原条目可播放 | 沿用原 ID、收藏和进度 |
| 完整扫描确认缺失，有个人数据 | 标记失联，提供重新关联 | 保留原条目和受影响文件的个人数据 |
| 完整扫描确认缺失，确定无个人数据 | 显示待清理清单 | 用户确认后仅移除库内记录 |
| 剧集只缺一集 | 缺失集不可播放，其他集照常使用 | 单独检查该集的进度和播放标记 |
| 旧库失联条目缺乏人工维护证据且来源不明 | 进入待确认列表 | 默认保留，可批量查看、确认保留或清理 |
| 外部移动后出现多个同名文件 | 展示路径、大小、版本供选择 | 用户确认前不自动合并 |

#### 个人数据的判定依据

**条目依据。** 收藏、已看、稍后看、标记与备注、个人评分、实际进度和观看历史，以及播放列表成员关系。不要仅按状态行是否存在判定。自动刮削的影片评分和用户评分分开处理。[UserMediaState.cs L22–86](../src/OpenList.Media.Domain/Domain/UserMediaState.cs#L22-L86)、[MediaPlaylist.cs L35–49](../src/OpenList.Media.Domain/Domain/MediaPlaylist.cs#L35-L49)、[MediaWatchSession.cs L28–62](../src/OpenList.Media.Domain/Domain/MediaWatchSession.cs#L28-L62)、[MediaItem.cs L77](../src/OpenList.Media.Domain/Domain/MediaItem.cs#L77)。 已取消收藏且没有其他个人数据的空状态行不单独触发保留。

**文件依据。** 分集进度、音轨和字幕偏好、时间点标记及片头片尾设置可能只依赖文件 ID。重新关联前验证文件身份，同名不同版本要求人工选择。原路径复用时也要防止把旧记录赋给无关文件。[UserMediaFileState.cs L29–66](../src/OpenList.Media.Domain/Domain/UserMediaFileState.cs#L29-L66)、[MediaOperation.cs L19–26](../src/OpenList.Media.Domain/Domain/MediaOperation.cs#L19-L26)。播放标记随文件记录级联删除，需要在清理前完成分类。库内目录和文件路径的唯一约束也要求重联前先校验目标。[MediaModelConfiguration.cs L69–75](../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L69-L75)、[MediaModelConfiguration.cs L122–146](../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L122-L146)。

**手工资料。** 手填值可以未锁定，也可以是用户有意清空的值。标准字段检查 manual 标记，自定义字段同时检查来源与锁定状态，标签检查条目关联。[MediaReviewService.cs L76–105](../src/OpenList.Media/Services/MediaReviewService.cs#L76-L105)、[LibraryProfileEndpoints.cs L253–293](../src/OpenList.Media/Endpoints/LibraryProfileEndpoints.cs#L253-L293)、[MediaTagService.cs L155–170](../src/OpenList.Media/Services/MediaTagService.cs#L155-L170)。

**历史判断的限制。** 自动匹配与手工指定都可能将字段来源写为提供方、置信度写为 1。自定义资料的人工复核也可能保留原来源。建议新操作单独记录人工确认，区分字段值来源和确认人。历史来源不明且无其他保护依据的失联条目进入待确认列表，不按置信度推断。[MediaMetadataService.cs L394–397](../src/OpenList.Media/Services/MediaMetadataService.cs#L394-L397)、[MediaMetadataService.cs L488–491](../src/OpenList.Media/Services/MediaMetadataService.cs#L488-L491)、[LibraryProfileEndpoints.cs L118–143](../src/OpenList.Media/Endpoints/LibraryProfileEndpoints.cs#L118-L143)。

**保护时点。** 建议扫描和手动清理预览共用判定逻辑。先按条目、文件及人工资料汇总保留原因，再允许对确定无个人数据的失联记录执行确认清理。新增持久化标记需同步 SQLite、PostgreSQL 迁移和备份恢复验证。历史库升级时不批量改写原字段来源。

#### 待确认列表与批量清理

**当前批量清理行为。** 页面把列表内所有条目 ID 提交给孤儿清理接口，后端按 ID 和可见性筛选。现有单测要求磁盘文件存在且条目有收藏时仍删除数据库记录。新规则会改变这一约定。[MediaCleanup.tsx L161–185](../frontend/src/pages/manage/media/MediaCleanup.tsx#L161-L185)、[MediaCleanupService.cs L123–124](../src/OpenList.Media/Services/MediaCleanupService.cs#L123-L124)、[MediaCleanupService.cs L402–441](../src/OpenList.Media/Services/MediaCleanupService.cs#L402-L441)、[MediaCleanupTests.cs L90–109](../tests/OpenList.Tests/MediaCleanupTests.cs#L90-L109)。

在管理台「媒体清理」按“待确认、受保护、可清理”筛选，展示原路径、媒体库、上次扫描和判定原因。“确认保留”记住用户选择，重复扫描不再询问。“确认清理”只针对本次明确选中的记录，不触碰源文件。

**建议的接口行为。** 现有孤儿清理只接受当前仍可清理的记录，旧客户端按 ID 提交也应复核。待确认列表另行提交所选条目、保留或清理决定及预览版本。服务端重新读取来源状态、文件状态和个人数据，逐项返回已保留、已清理、已跳过及原因。保留决定不改写元数据来源。明确删除影片、重复文件处理、清空回收站仍是独立操作。

例如，选中 3 条后，其中一条文件恢复，另一条新增收藏。提交时服务端只清理仍符合条件的 1 条，逐条说明其余 2 条跳过的原因。来源不可读时暂停对应范围的清理。

**回归验收。** 将原测试拆成“确认缺失且无保护数据时仅删除库内记录”“文件已恢复时跳过”“新增收藏或手工字段时跳过”。另测旧客户端全选、重复提交、确认后重启、来源掉线与部分剧集缺失。普通清理不得覆盖待确认或受保护记录。

### 02 启用状态可能被误读为挂载成功

启动时单个驱动异常只记日志，未知驱动或没有文件系统的驱动可直接返回。列表读持久化状态，界面把非禁用项统一标绿。[MountService.cs L105–151](../src/OpenList.Infrastructure/Services/MountService.cs#L105-L151)、[StorageService.cs L35–49](../src/OpenList.Infrastructure/Services/StorageService.cs#L35-L49)、[Storages.tsx L128–148](../frontend/src/pages/manage/storages/Storages.tsx#L128-L148)。

**建议 · 中等成本。** 区分配置开关、最近挂载结果与最近访问结果。管理端展示失败原因、检查时间和“重试此挂载”，使用已有单挂载加载逻辑。只显示脱敏信息，容量不支持单独标注。启动成功也不能证明云盘一直在线。参考 [OpenList 的初始化结果处理](https://github.com/OpenListTeam/OpenList/blob/main/internal/op/storage.go#L96-L151)。

**验收。** 同时设置正常、禁用、未知驱动、初始化抛错、无文件系统五个挂载，只有成功项显示已挂载。恢复异常项后其他挂载不重连。运行中掉线时扫描仍受 01 保护。

### P0 交付检查表

以下均为待执行的验收项。建议先用隔离库记录条目 ID、文件 ID、个人数据和上次成功扫描时间，再分别注入故障。

- [ ] 根目录、子目录、分页中断、挂载替换和取消均不移除旧记录，不推进成功时间。可验证的空目录与无法确认的空响应分别覆盖。
- [ ] 分别构造仅收藏、仅分集进度、仅播放列表、仅文件书签、仅手工资料的样本，验证完整扫描和普通清理均保留原记录。其他分集仍可播放。
- [ ] 对确定仅有自动资料、旧库来源不明、明确人工维护三类样本，分别得到可清理、待确认、受保护。用户确认保留后重启并重扫，决定仍然生效。
- [ ] 从新旧客户端分别提交过期清理预览，逐条跳过已恢复或新增保护依据的记录。重复提交无重复副作用，源文件不变。
- [ ] 正常挂载、已禁用、未知驱动、初始化异常、未返回文件系统、挂载后离线均可区分。界面和诊断信息不显示凭据。
- [ ] 如引入持久化标记，SQLite 和 PostgreSQL 分别完成新建、旧库升级、备份还原和恢复后首次写入验证。

<a id="p1"></a>

## P1 · 修复日常使用中的断点

### 03 已建索引没有接到网页文件搜索

前端调用 `/fs/search`（完整路径 `/api/fs/search`），端点注入 IFileSystemService，直接递归收集结果再排序分页。另有 SearchService 按设置分发数据库查询，但此入口没有经过它。[fs.ts L301–325](../frontend/src/api/fs.ts#L301-L325)、[FsEndpoints.cs L156–165](../src/OpenList.Server/Endpoints/FsEndpoints.cs#L156-L165)、[FileSystemService.cs L1033–1068](../src/OpenList.Infrastructure/Services/FileSystemService.cs#L1033-L1068)、[SearchService.cs L188–200](../src/OpenList.Infrastructure/Services/SearchService.cs#L188-L200)。

**建议 · 中等成本。** 保留入口的目录访问检查，交给 ISearchService 分发。先判断索引是否可用及是否覆盖请求范围。未建成、范围不全和按修改时间排序时回退实时搜索。先统一默认排序、过滤和计数，再优化大量命中时的内存消耗。[SearchService.cs L218–267](../src/OpenList.Infrastructure/Services/SearchService.cs#L218-L267)。

**验收。** 通过真实 API 比较索引开关两侧的结果、父路径、顺序和总数。包含递归开关、同名前缀目录、受限目录、访客、图片筛选和修改时间排序。索引完整时普通查询不递归列盘，未覆盖范围仍能找到文件。

### 04 大目录每翻一页都重新枚举

扫描每页 500 项，文件服务先完整枚举、排序并在启用钩子时发布目录更新，最后才分页。静态推算 10,001 项需要 21 轮枚举，实际网盘请求数和耗时取决于驱动缓存。[MediaLibraryScanner.cs L49](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L49)、[MediaLibraryScanner.cs L90–130](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L90-L130)、[FileSystemService.cs L125–149](../src/OpenList.Infrastructure/Services/FileSystemService.cs#L125-L149)。

**建议 · 小至中等成本。** 先让扫描专用路径每目录读取一次，继续分批写库。避免递归期间长期保留多层大目录结果。测量后再决定是否引入跨请求缓存和并发合并。参考 [OpenList 列目录逻辑](https://github.com/OpenListTeam/OpenList/blob/main/internal/op/fs.go#L23-L79)。

**验收。** 对 0、500、501、10,001 项及多层目录统计枚举次数、索引通知数、峰值内存和耗时。稳定目录每次扫描只枚举一次，条目、NFO 和图片不漏不重。

### 05 刮削队列可能连续跳过同一批

仅配置编号源时，无可识别编号的条目可能落到未配置的 TMDB。整库任务每次按 ID 取前 2,000 条，未配置项保留 Pending，仅记说明。前 2,000 条都不适用时，后面的可处理条目可能一直排不到。[MediaMetadataService.cs L341–347](../src/OpenList.Media/Services/MediaMetadataService.cs#L341-L347)、[MediaMetadataService.cs L405–418](../src/OpenList.Media/Services/MediaMetadataService.cs#L405-L418)、[MediaMetadataService.cs L548–588](../src/OpenList.Media/Services/MediaMetadataService.cs#L548-L588)、[MediaScrapeCoordinator.cs L28](../src/OpenList.Media/Services/MediaScrapeCoordinator.cs#L28)。

**建议 · 中等成本。** 把每批上限用于可执行条目。按 ID 分段取候选，区分待配置、未匹配和请求失败，保留原有取消、限流和熔断。复用管理台复核页，允许按原因筛选和重试。参考 [Peach 的逐项问题清单](https://github.com/peach-mitao/peach/blob/master/docs/deploy/OPERATIONS.md#L187-L196)。

**验收。** 只启用编号源，准备 2,000 个无编号条目和第 2,001 个合法编号。首轮能尝试最后一项，其他项显示待配置。补齐来源后可重跑，人工锁定字段保持不变。

### 06 播放列表重试可能沿用过期链接

详情页处理 retry 并重取播放地址。播放列表首播会取链接，但播放器没有绑定同样的事件。播放器内部重载依赖已有来源，原画签名失效时可能重复请求旧地址。[ItemDetail.tsx L405–414](../frontend/src/pages/media/ItemDetail.tsx#L405-L414)、[PlaylistDetail.tsx L225–247](../frontend/src/pages/media/PlaylistDetail.tsx#L225-L247)、[PlaylistDetail.tsx L439–481](../frontend/src/pages/media/PlaylistDetail.tsx#L439-L481)、[MediaPlayer.tsx L174–178](../frontend/src/pages/media/MediaPlayer.tsx#L174-L178)、[VideoJsStage.tsx L400–408](../frontend/src/components/player/VideoJsStage.tsx#L400-L408)。

**建议 · 小至中等成本。** 详情和列表共用重新取址流程，保存文件 ID、队列位置和秒数，成功后只切换一次。请求间切集则丢弃旧响应。普通缓冲与地址失效分别处理。

**验收。** 第三集播放到 12 分 30 秒，让旧链接失效。两个入口都能从当前文件附近继续，不跳集、不重复计入观看会话。再测连续重试和重试途中切到第四集。

### 07 RSS 候选可能复用过早的扫描

扫描启动的 409 既可表示已有扫描，也可表示正在恢复数据库。RSS 把 409 视作已接入扫描，之后按库读进度。若旧扫描已经走过目标目录，后来下载的文件可能在本次核验中缺失。已有目标路径核验仍能阻止错误报成入库成功。[MediaScanService.cs L59–69](../src/OpenList.Media/Services/MediaScanService.cs#L59-L69)、[MediaRssService.cs L1086–1130](../src/OpenList.Media/Services/MediaRssService.cs#L1086-L1130)、[MediaRssService.cs L1348–1385](../src/OpenList.Media/Services/MediaRssService.cs#L1348-L1385)。

**建议 · 中等成本。** 区分维护冲突和已有扫描。记录候选就绪时间，只有覆盖就绪时点的完整扫描才用于确认。旧扫描结束后同库合并补扫一次，失败按原因退避，保留手动重试。

**验收。** 先扫过目标目录再放入两个候选，只补一次扫描，逐文件核验。维护期间等待，重启后不重复下载或移动。沿用已有测试替身。[MediaRssServiceTests.cs L732–766](../tests/OpenList.Tests/MediaRssServiceTests.cs#L732-L766)。

### 08 搜索页过早显示“无结果”

文件和媒体并行查询，媒体先结束时即可显示“无结果”。媒体请求返回非成功业务码时也会清空结果。文件已有独立失败提示，可沿用。[Search.tsx L54–92](../frontend/src/pages/media/Search.tsx#L54-L92)、[Search.tsx L134–144](../frontend/src/pages/media/Search.tsx#L134-L144)、[Search.tsx L205–211](../frontend/src/pages/media/Search.tsx#L205-L211)、[Search.tsx L364–366](../frontend/src/pages/media/Search.tsx#L364-L366)。

**建议 · 小成本。** 两组独立展示查询中、结果、失败及重试。全部允许访问的分组成功且为空时才显示全局空态。保留已有访客开关及旧请求隔离。

**验收。** 模拟媒体先空、文件延迟命中、媒体失败和快速换词。手机与桌面均不闪现错误空态，不显示过期结果。关闭文件访客访问后不发送相应请求。

### 09 外部移动后需要保留个人记录

扫描按目录和路径识别条目。外部移动整个目录后可能创建新条目并清掉原条目。现有孤儿检查在查询抛异常时保守处理，可以复用其界面。[MediaLibraryScanner.cs L322–324](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L322-L324)、[MediaLibraryScanner.cs L362–421](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L362-L421)、[MediaCleanupService.cs L513–525](../src/OpenList.Media/Services/MediaCleanupService.cs#L513-L525)。

**重联建议 · 中至大成本。** 复用 P0 保留的原条目 ID、文件 ID 和旧路径。按失联文件列出候选新路径和匹配依据。提交时复核来源、文件身份和目标占用。确认属于原文件后更新关联，保持原 ID 和个人数据。若目标已入库或有多个候选，先展示冲突，交由管理员处理。

**文件重现。** 当前扫描按路径命中后可直接更新大小。建议已失联文件回来时，先比较可验证的文件身份。路径、名称、大小或查重用的文件前缀均不足以排除同名替换。无法确定时保留旧关联，待用户核对新文件。[MediaLibraryScanner.cs L400–419](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L400-L419)、[MediaCleanupService.cs L577–591](../src/OpenList.Media/Services/MediaCleanupService.cs#L577-L591)。

**关联与验收。** 用仅收藏、仅分集进度、仅播放列表、仅手工资料、确认仅自动刮削、历史来源不明六类样本验证分类。手工样本拆成未锁定编辑、明确清空、导入、锁定、人工匹配、标签和人工复核，分别验证保留。另测清理预览后新增收藏、文件恢复、整目录改名和部分剧集丢失。独立想看记录和下载历史应保留，避免失效关联使想看项目被隐藏。[MediaWantService.cs L88–95](../src/OpenList.Media/Services/MediaWantService.cs#L88-L95)、[MediaCleanupService.cs L445–450](../src/OpenList.Media/Services/MediaCleanupService.cs#L445-L450)。

### 10 建立跨组件回归基线

CI 已有后端测试、前端类型检查及单测。现有脚本可执行端到端回归。备份测试明确区分 PostgreSQL 模型与实机验证。README 对 S3 直传和 Jellyfin 的描述已落后于实现。[ci.yml L70–105](../.github/workflows/ci.yml#L70-L105)、[run-regression.sh L1–18](../frontend/scripts/run-regression.sh#L1-L18)、[FullBackupTests.cs L652–655](../tests/OpenList.Tests/FullBackupTests.cs#L652-L655)、[README.md L233–241](../README.md#L233-L241)。

**建议 · 中等成本。** 随 01–09 补故障注入与浏览器用例。以隔离数据库验证 SQLite 和 PostgreSQL 升级、备份、还原及下一次写入。校正能力说明，明确实验开关及限制。[S3DirectUpload.cs L12–24](../src/OpenList.Drivers/S3/S3DirectUpload.cs#L12-L24)、[ClientMediaEndpoints.cs L216–230](../src/OpenList.Media/Endpoints/ClientMediaEndpoints.cs#L216-L230)。

**验收。** 每个问题都有可独立运行的失败场景，流水线保存测试结果与性能基线。真实网盘和电视客户端单列验证记录，未验证项保持标注。

<a id="p2"></a>

## P2 · 选择性增加能力

以下四项仅供后续评估，未纳入本轮实施范围。

### 11 任务问题清单

复用已有仪表盘、任务恢复状态和媒体复核页。按库、问题原因和受影响文件下钻，批量操作只处理选定失败项。验收时从仪表盘进入一个包含成功、待配置和失败的任务，只重试失败文件。依赖 02、05、07，成本中等。[Dashboard.tsx L93–113](../frontend/src/pages/manage/dashboard/Dashboard.tsx#L93-L113)、[Tasks.tsx L67–104](../frontend/src/pages/manage/tasks/Tasks.tsx#L67-L104)、[Peach 任务管理](https://github.com/peach-mitao/peach/blob/master/docs/deploy/OPERATIONS.md#L143-L196)。

### 12 外部播放进度回传

现有网页通过 URL 拉起外部播放器。建议先验证 Windows 桌面端托管 mpv 的可行性，回传文件级进度。无法跟踪的播放器明确提示，断连不写零进度。验收为外部播放后回到网页能续播。依赖 06，成本较大。[MediaPlayer.tsx L378–382](../frontend/src/pages/media/MediaPlayer.tsx#L378-L382)、[Peach 播放进度回传](https://github.com/peach-mitao/peach/blob/master/docs/guide/EXTERNAL_PLAYERS.md#L25-L35)。

### 13 云存储扩展

参考 [OpenList 的多存储支持](https://github.com/OpenListTeam/OpenList#features)，先按列目录、读取、Range、写入、容量和恢复列出驱动能力。按实际需求选一个新增来源，从只读挂载开始。验收时大文件拖动、断线重试可用，未支持能力在界面给出原因。依赖 02、04、10，新增驱动成本较大。[README.md L13–23](../README.md#L13-L23)、[PlaybackService.cs L65–85](../src/OpenList.Infrastructure/Transcode/PlaybackService.cs#L65-L85)。

### 14 媒体标签建议

参考 [Peach 的 AI 功能](https://github.com/peach-mitao/peach/blob/master/docs/guide/AI.md)，建议先做用户主动触发、预览后确认的标签建议。默认关闭，调用外部服务前明确发送字段。验收为取消无写入、已锁定字段不变、未启用时无外部调用。依赖 05，成本中等。

<a id="design"></a>

## 五项产品决定与验收场景

以示例剧集《海岸》为线索，记录五项产品决定及相应验收场景。单管理员、只读访客和已确定的失联保护规则继续适用。各节标明的实现建议保留给开发时评估。

<a id="design-1"></a>

### 1 · 仅优化现有连播

**当前行为。** 同一条目内，详情页按明确季集号合并版本。列表接口按路径返回文件，自动连播和手动上下集沿文件数组移动，播放列表也按文件数推进。一个版本的两个分段可能被当成两个备选版本。[mediaCatalog.ts L9–40](../frontend/src/utils/mediaCatalog.ts#L9-L40)、[ItemDetail.tsx L364–380](../frontend/src/pages/media/ItemDetail.tsx#L364-L380)、[ItemDetail.tsx L421–445](../frontend/src/pages/media/ItemDetail.tsx#L421-L445)、[PlaylistDetail.tsx L122–129](../frontend/src/pages/media/PlaylistDetail.tsx#L122-L129)、[MediaLibraryService.cs L458–470](../src/OpenList.Media/Services/MediaLibraryService.cs#L458-L470)。

**已确定的范围。** 现有连播跳过同一条目内同季同集的其他清晰度版本。继续允许手动选择版本，各文件保留独立进度。沿用现有数据结构，本轮不增加分段识别与管理、手动归组、跨条目合并或存储故障切换。

| 场景 | 建议的播放结果 |
|---|---|
| 第 1 集有 1080p、4K，第 2 集只有 1080p | 从第 1 集任一版本播完，都进入第 2 集 |
| 同集不同版本在列表里不相邻 | 该集只在连播顺序中出现一次，仍可手选其他版本 |
| 两个文件的季号不同，集号相同 | 各自保留，不跨季跳过 |
| 文件名出现 CD1、CD2 或无法确认是替代版本 | 保留原文件顺序，避免误跳下段 |
| 播放列表当前条目仅剩同集其他版本 | 沿用原队列逻辑进入下一条目，队尾正常结束 |

**实现建议。** 复用季集解析，只有可确认为同一集不同清晰度的文件才去重。显式分段、花絮及无法确定的版本保留。沿用文件顺序和当前选定的版本，不增加自动择优策略。详情页和播放列表共用前后项计算，下一集提示与实际跳转一致。[mediaCatalog.ts L9–40](../frontend/src/utils/mediaCatalog.ts#L9-L40)、[mediaCatalog.ts L121–143](../frontend/src/utils/mediaCatalog.ts#L121-L143)。

**状态边界。** 连播跳过某个版本不写入该文件的观看进度，也不触发整条目的手工“标记已看”。现有整条目自动完成仍依赖文件状态，可能出现已播完整集但整条目仍未显示已看的情况。[ItemDetail.tsx L364–380](../frontend/src/pages/media/ItemDetail.tsx#L364-L380)、[UserMediaStateService.cs L96–109](../src/OpenList.Media/Services/UserMediaStateService.cs#L96-L109)。

**验收建议。** 在详情页与播放列表中覆盖自动结束、手动上一集和下一集、显式切换版本、季号不同、文件名无法识别、分段及队尾。保留现有播放顺序测试，新增同集多版本用例。[mediaCatalog.spec.ts L14–24](../frontend/src/utils/mediaCatalog.spec.ts#L14-L24)、[mediaCatalog.spec.ts L64–86](../frontend/src/utils/mediaCatalog.spec.ts#L64-L86)。

<a id="design-2"></a>

### 2 · 文件管理与媒体中心双向互通

**当前行为。** 文件页可按名称搜索媒体，详情页能打开来源目录。两份同名视频可能需要二次辨认。视频预览已经按完整路径请求媒体条目和文件 ID，可以复用。[index.tsx L159–165](../frontend/src/pages/home/index.tsx#L159-L165)、[mediaLinks.ts L4–6](../frontend/src/utils/mediaLinks.ts#L4-L6)、[ItemDetail.tsx L1055–1062](../frontend/src/pages/media/ItemDetail.tsx#L1055-L1062)。[VideoPreview.tsx L106–124](../frontend/src/pages/home/previews/VideoPreview.tsx#L106-L124)、[ItemEndpoints.cs L44–83](../src/OpenList.Media/Endpoints/ItemEndpoints.cs#L44-L83)。

**已确定的功能。** 文件列表批量显示入库状态，支持查看媒体详情和预览入库。从媒体详情可定位源文件。用户可以在设置中关闭文件页的媒体信息展示。

**双向定位建议。** 本地盘和网盘各有一份《海岸》S01E02.mkv。点网盘文件的“查看媒体详情”，打开原条目并高亮该文件，保持暂停。点该文件的“定位源文件”，打开网盘父目录，定位对应页并高亮文件，不勾选、不触发预览。返回原列表时恢复搜索词、排序、页码和滚动位置。路径失效时提示重新定位，不自动打开其他文件。[ItemDetail.tsx L225–230](../frontend/src/pages/media/ItemDetail.tsx#L225-L230)、[index.tsx L424–445](../frontend/src/pages/home/index.tsx#L424-L445)。

**列表与开关建议。** 复用文件列表、网格和手机卡片，桌面端提供状态列，手机端显示简短文字，操作放入“更多”。普通打开仍走原预览。关闭“显示媒体信息”后隐藏列表状态和相关行操作，停止列表的关联查询。已有视频预览的续播与书签仍可使用，已有库数据和入库设置保持不变。[useViewLayout.ts L7–23](../frontend/src/composables/useViewLayout.ts#L7-L23)。

**建议的状态与操作。** 入库表示文件已与库内条目关联。是否匹配到资料另行显示，不将待刮削文件重复入库。[MediaItem.cs L9–19](../src/OpenList.Media.Domain/Domain/MediaItem.cs#L9-L19)。

| 查询结果 | 列表展示 | 建议操作 |
|---|---|---|
| 可见且已匹配 | 已入库 | 查看媒体详情 |
| 已入库，资料未齐 | 已入库 · 待刮削或未匹配 | 查看条目，管理员可复核 |
| 管理员确认无关联 | 未入库 | 预览入库 |
| 旧记录失联后原路径重现 | 待核对 | 查看原记录，确认文件身份 |
| 关联查询异常 | 状态暂不可用 | 重试，文件浏览照常 |
| 游客无可见匹配 | 不展示任何关联提示 | 保持原有文件操作 |

**批量查询建议。** 文件列表先渲染。按当前页视频的完整虚拟路径去重，向媒体模块批量请求路径、条目 ID、文件 ID 和资料状态。全量展示模式按可视区域分批加载。结果按路径关联，翻页、退出登录或关闭开关时丢弃旧响应。单文件预览沿用原定位接口，列表不请求播放进度。[useFileList.ts L122–135](../frontend/src/composables/useFileList.ts#L122-L135)、[useFileList.ts L361–368](../frontend/src/composables/useFileList.ts#L361-L368)。

**可见范围。** 后端同时校验文件访问条件、媒体访客开关和私有库可见性。访客只读，不展示管理操作。不可见与无匹配对访客表现一致，反向定位仍需通过文件门面的目录密码和隐藏规则。[MediaEndpoints.cs L36–49](../src/OpenList.Media/Endpoints/MediaEndpoints.cs#L36-L49)、[MediaLibraryService.cs L500–519](../src/OpenList.Media/Services/MediaLibraryService.cs#L500-L519)。

**验收。** 本地盘和网盘都有同名第 1 集时，两个入口各自定位到正确文件。快速翻页或切换目录不会展示上一页的状态。关闭开关后列表关联请求为零，开启时不按每个视频逐一查询。文件和媒体分别沿用现有可见范围，游客无权访问时不显示另一侧的命中数、路径和操作。参考 [OpenList 搜索结果过滤](https://github.com/OpenListTeam/OpenList/blob/main/server/handles/search.go#L27-L75)和 [Peach 的目录浏览](https://github.com/peach-mitao/peach/blob/master/docs/guide/DIRECTORY_BROWSING.md#L9-L22)。

<a id="design-3"></a>

### 3 · 手动预览入库

**当前行为。** 已有按媒体库发起扫描和定时扫描。新入口只在管理员操作时预览，继续沿用已有调度。[LibraryEndpoints.cs L40–53](../src/OpenList.Media/Endpoints/LibraryEndpoints.cs#L40-L53)、[MediaAutoScanHostedService.cs L83–99](../src/OpenList.Media/Hosting/MediaAutoScanHostedService.cs#L83-L99)、[FileSystemService.cs L140–142](../src/OpenList.Infrastructure/Services/FileSystemService.cs#L140-L142)、[FileSystemService.cs L1232–1257](../src/OpenList.Infrastructure/Services/FileSystemService.cs#L1232-L1257)。

**已确定的流程。** 管理员手动选择视频文件或目录，预览后确认入库。支持批量选择。建议预览时按完整路径核对目标库、文件类型、库规则和实际库存，分成可新增、已入库、已排除、需处理四类。确认前不改动文件与媒体库。

**预览示例。** 选择《海岸》第一季目录，共 6 个视频。第 1、2 集已入库，第 3、4 集可新增，花絮被库规则排除，第 5 集仍在写入。确认按钮显示“入库 2 个视频”。其余文件保持原样。已入库但待刮削的文件不计入新增。

**归属建议。** 单一匹配库自动带出，多个嵌套库匹配时要求管理员选定归属。库外视频提供配置媒体库入口，避免自动建库或移动文件。目录边界按完整路径段判断。确认时重新读取文件并检查库规则与路径占用。[MediaLibraryFilter.cs L75–84](../src/OpenList.Media/Services/MediaLibraryFilter.cs#L75-L84)、[MediaModelConfiguration.cs L141–146](../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L141-L146)。

**局部入库建议。** 以库根作为归组依据，仅新增已确认且稳定的文件，补齐相关条目的本地资料，遵守手工保护规则。与整库扫描和数据库恢复互斥，不执行整库清理，不更新整库上次扫描时间。中断恢复仍限定为原选择范围。[MediaLibraryScanner.cs L357–424](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L357-L424)、[MediaLibraryScanner.cs L435–495](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L435-L495)、[MediaAutoScanHostedService.cs L83–97](../src/OpenList.Media/Hosting/MediaAutoScanHostedService.cs#L83-L97)。

**后续新增文件。** 本次选择不保存为自动规则。后续新增视频可再次手动预览，原有定时扫描、下载和 RSS 流程仍按各自配置执行。本功能不新增自动检测、目录标签策略或自动移动、改名。

**验收。** 预览后取消不产生库内记录。确认时重查文件与库规则，跳过发生变化的项目并说明原因。若定时扫描已将某文件入库，则显示已入库，避免重复添加。重复确认不新增重复记录，局部操作不影响未选目录、个人资料和源文件。

<a id="design-4"></a>

### 4 · 缺集检测与手动补集

**当前行为。** 播放器会提示已知最大集号之前的缺口。想看页已有资源搜索，RSS 已按季集和版本核对库存。[mediaCatalog.ts L14–27](../frontend/src/utils/mediaCatalog.ts#L14-L27)、[MediaPlayer.tsx L214–216](../frontend/src/pages/media/MediaPlayer.tsx#L214-L216)、[Wants.tsx L153–180](../frontend/src/pages/media/Wants.tsx#L153-L180)、[MediaRssMatcher.cs L304–328](../src/OpenList.Media/Services/MediaRssMatcher.cs#L304-L328)。

**已确定的范围。** 按季提示可能缺失的剧集，核对库存、失联记录、下载任务及 RSS 候选。管理员可手动搜索资源、确认下载并重试失败步骤。不新增自动订阅或自动补集，现有订阅设置保持原样。

| 第 2 集的核对结果 | 建议显示 | 可用操作 |
|---|---|---|
| 同库其他条目已收录且可见 | 已入库 | 定位文件 |
| 已有记录，来源离线 | 暂时不可用 | 查看存储状态 |
| 文件确认失联 | 需要重新关联 | 转到失联记录 |
| RSS 候选正在下载、整理或扫描 | 处理中 | 打开已有任务 |
| 下载或入库失败 | 显示失败环节 | 核对后重试失败步骤 |
| 只有匹配的待确认候选 | 有候选 | 查看候选 |
| 标题或季集号无法可靠匹配 | 待核对 | 人工核对后搜索 |
| 未找到可用文件、任务或候选 | 可能缺集 | 手动搜索资源 |

**数据限制。** 播放器当前按文件名推断季集，最多展示 20 个缺口。RSS 候选可按标题、季集和版本核对，现有候选接口按订阅分页且仅限管理员。普通下载记录缺少独立的季集字段，不能仅凭片名认定同一集在下载。[MediaRss.cs L212–231](../src/OpenList.Media.Domain/Domain/MediaRss.cs#L212-L231)、[MediaRssService.cs L463–479](../src/OpenList.Media/Services/MediaRssService.cs#L463-L479)、[MediaDownload.cs L32–58](../src/OpenList.Media.Domain/Domain/MediaDownload.cs#L32-L58)。

**手动操作示例。** 《海岸》第一季已收录第 1、3 集。点击第 2 集先查关联任务和可用候选。没有可用结果时，预填“海岸 S01E02”供管理员编辑。选择资源后核对剧名、季集、版本、目标库和下载工具。仅点击“确认下载”才创建任务。没有配置搜索来源时允许复制关键词。

**下载与重试建议。** 复用现有资源搜索与离线下载服务，以条目、季集、资源和目标库关联任务。想看下载接口要求未入库的想看记录，不能直接用于已入库剧集。已有 RSS 候选的确认操作可能直接下载，入口应明确标注。[MediaDownloadService.cs L72–99](../src/OpenList.Media/Services/MediaDownloadService.cs#L72-L99)、[MediaRssService.cs L499–517](../src/OpenList.Media/Services/MediaRssService.cs#L499-L517)。

**防止重复下载。** 确认时复查库存和在途任务，发现同一目标已有任务则定位该任务。仅标题相似的普通任务供人工核对。提交结果不明先对账，下载已完成但扫描失败时只重试扫描。确认目标季集已在对应库中可用，才将补集标记为完成。

**验收建议。** 不推测未知总集数，不把缺少某种清晰度当缺集。第 2 集仅有下载任务时显示处理中，入库核验通过后移除提示。两次确认、提交超时后重试、下载完成后扫描失败三种场景均不重复投递同一补集任务。游客不展示私人任务及订阅资料。

<a id="design-5"></a>

### 5 · 保持现有媒体首页

**当前行为。** 媒体库支持浏览器本地保存筛选。首页有四组固定内容，可以调整顺序或隐藏。[index.tsx L211–244](../frontend/src/pages/media/index.tsx#L211-L244)、[Home.tsx L268–279](../frontend/src/pages/media/Home.tsx#L268-L279)。

**已确定的范围。** 保留继续观看、稍后看、最近入库、最近收藏四个分区和现有操作。筛选预设仅用于媒体库，不提供固定到首页、动态分区、跨设备同步或自定义布局。

**显示行为。** 延续当前按浏览器保存的排序与隐藏设置。隐藏的分区或没有内容的分区保持不显示，不要求四个分区同时可见。[Home.tsx L268–288](../frontend/src/pages/media/Home.tsx#L268-L288)。

**导航与访问。** 保留已有“查看全部”的目标页面与过滤条件。新增加的文件定位、手动预览入库和补集入口放在各自场景内，首页不增加管理入口。[Home.tsx L501–508](../frontend/src/pages/media/Home.tsx#L501-L508)。

**回归验收建议。** 升级后原排序、隐藏偏好和媒体库筛选仍可使用。复核游客、空库、请求失败重试、继续观看和“查看全部”跳转。[Home.spec.ts L71–151](../frontend/src/pages/media/Home.spec.ts#L71-L151)。

<a id="verification"></a>

## 验证边界与复核方法

本次对照了源代码、现有测试、发布记录和参考项目公开文档。两次本地提交之间的变化仅涉及桌面端与 README，文中仓库相对链接使用 `49bcf74` 的行号。外部链接指向上游分支，后续内容可能变化。

本文中的故障场景、枚举次数和性能目标来自代码推演或验收设计。本次未运行项目构建、应用测试、真实网盘故障注入、性能基准或双数据库恢复。

以同一份媒体库样本核对三件事。存储离线时个人资料完整，两个同名文件从任一入口都能定位正确，补集下载成功后即使扫描失败也不会重复下载。首页用原有分区和导航做回归验证。
