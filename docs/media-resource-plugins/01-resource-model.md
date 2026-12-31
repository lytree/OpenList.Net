# 01 · 资源身份、作品关系与跨库权限

> **规划稿 · 2027-01-01**　[返回总体设计](./README.md) · [文档索引](../README.md)

目标是让同一文件改名后仍能续播，同一作品收录到多个库后仍只有一份资料。以下为建议的数据模型和操作规则，表名为逻辑名，实施时沿用项目的 EF 映射和表前缀。

## 用一个例子检查关系

| 数据 | 示例 | 发生变化时 |
| --- | --- | --- |
| 作品 | W7《星际穿越》 | 修改标题后，电影库和家庭库同时更新。 |
| 库收录 | 电影库 A 主管，家庭库 B 收录 | 转交给 B 后，只有 B 的规则可以触发下一次更新。 |
| 播放内容 | U1 剧场版，U2 另一剪辑版 | 同一用户在 U1 看到 35 分钟，U2 进度独立。 |
| 片源关联 | F1 指向本地 R1，F2 指向云盘 R2，都属于 U1 | 切到 F2 时沿用 U1 的 35 分钟。 |
| 库内片源 | A 允许 F1、F2，B 只允许 F1 | R1 离线时 B 仍有海报，访客无法获知 R2 的存在。 |

W、U、F、R 是示例标记。对外保留现有 itemId 和 fileId 深链。ResourceId 表示资源身份，fileId 表示播放源关联，二者生命周期不同。

## 数据归属与约束

### 资源和发现

| 逻辑模型 | 键与关键字段 | 写入规则 |
| --- | --- | --- |
| Resource | ResourceId、StorageId、账号与盘身份、当前路径、类型、可用性、Revision | 由资源服务写入。当前有效资源在同一存储身份内的规范路径唯一，保留丢失记录时释放旧路径占用需有明确证据。 |
| ResourceIdentity | ResourceId、驱动、账号、盘、对象 ID | 仅驱动声明稳定的组合键才建唯一映射。没有原生 ID 的存储仍能使用宿主 ID。 |
| ResourceLocationHistory | ResourceId、操作 ID、旧址、新址、时间和结果 | 成功操作幂等记录。历史地址用于审计，不用于直接授权播放。 |
| DiscoveryCandidate | 扫描范围、库、ResourceId、观察版本、状态 | 同一库同一资源只显示一个有效候选。忽略、重新提示及已处理状态不创建作品。 |

文件浏览仍从 VFS 获取实时目录。建议只为扫描范围、已选择或已有绑定的资源建立持久身份。搜索索引可重建，不用索引行号代替 ResourceId。扫描候选与刮削候选分开，避免一次“通过匹配”错误地把文件加入作品。

### 作品、播放源与用户状态

| 逻辑模型 | 键与关键字段 | 写入规则 |
| --- | --- | --- |
| MediaItem | 保留 ItemId，增加主管库与归属版本 | 每个收录中的作品恰有一个主管库。目录改为可选来源线索，允许无文件建作品。 |
| LibraryItem | LibraryId + ItemId、展示状态、排序 | 组合键唯一。禁止按片名、番号或外部 ID 自动合并。 |
| PlaybackUnit | UnitId、ItemId、剪辑版本、季、集、分段 | 同一内容的多路片源指向一个单元。普通电影可直接使用默认版本。未确认的集数或版本保持独立。 |
| MediaFile | 保留 FileId，关联 UnitId 和 ResourceId | 同一单元与资源不能重复绑定。旧路径仅用于过渡，由资源服务解析当前位置。 |
| LibrarySource | LibraryId、ItemId、FileId、展示状态 | 必须同时属于对应库收录与作品。新片源不会自动扩大其他库的可见范围。 |
| UserMediaState | UserId + ItemId | 收藏、评分和汇总状态跨库共享，不跨用户共享。 |
| UnitProgress | UserId + UnitId、位置、时长、已看、最后活动、Revision | 同版跨源续播。保留原文件级音轨、字幕与播放会话，过期会话不能覆盖当前播放。 |

**兼容旧 ID。** 升级时先一对一保留作品、文件和历史进度。未确认属于同一版本的旧文件分别建立播放单元。管理员后续明确合并时，预览进度差异，建议采用最近有效会话，保留原记录供纠错。不会只凭时长或文件名共享进度。

### 刮削与同步

| 逻辑模型 | 用途与约束 |
| --- | --- |
| WorkExternalId | 保存作品、插件标识、来源及外部编号，区分来自不同插件的同名 ID。检索可命中多个旧作品。 |
| WorkAsset | 记录作品、图片种类、版本、来源、内容摘要和持久存储位置。原图随数据备份，派生缩略图可重建。 |
| LibraryScrapePolicy | 保存模式、有序来源、语言、更新规则与版本。主管库决定实际生效的策略。 |
| SyncTarget | 关联作品、资源、存储身份和目标命名规则。仅向明确启用的目标写入。 |
| SyncReceipt | 目标身份、相对文件名、作品、上次成功摘要或可靠版本、写入时间和结果。冲突不更新成功凭据。 |
| PendingOperation | 持久保存任务类型、目标、去重键、配置版本、重试进度和错误分类。可复用现有任务系统，避免另设并行调度器。 |

## 一次变更如何完成

**入库。** 文件选择、先建作品选片源和扫描候选共用预览。预览列出目标库、作品、版本或单集、资源标识、现有归属和可见范围。提交时重新验证挂载、权限与版本。在单个数据库事务内写收录、播放单元、关联、操作回执和待执行任务。网络刮削在事务提交后进行。

**移动。** 站内成功改名或同存储移动保留 ResourceId。目录移动按完整路径段更新子项，不能把 `/电影2` 当作 `/电影` 的子目录。跨挂载操作记录复制、校验和源移除阶段，只有确认为完整移动才沿用身份。普通复制创建新身份。操作中断则暂停相关同步并提示核对。

**外部变化。** 同一驱动、账号和盘内原生稳定 ID 一致时跟随。路径被替换、同名重现或挂载更换账号均要求核验。分页不全、授权失效或超时只说明来源不可读。只有完整扫描或明确删除结果可标记缺失，不能据此清理作品。

**主管库转交。** 目标必须已收录作品。提交时比较归属版本，在事务内切换主管库并递增版本。旧任务在保存资料和写目录前再检查版本。正在写入的任务与转交共用作品级互斥机制。若旧写入结果不明，先核验回执，不能直接重放。

**移出与删除。** 删除收录关系不触碰原始资源。主管库仍有其他收录库时先指定接任库。最后一个库移除时建议保留管理员可见的未归档作品，暂停自动任务，另设显式清理入口。删除片源与删除作品分别预览影响，不隐式删除对方。

## 授权与兼容

按“获准浏览的库 → 当前收录与作品发布状态 → 当前库允许的片源 → 存储与内容限制”逐层校验。原有受保护内容、附加只读来源和审核机制继续生效。不能用主管库权限代表另一个库。元数据可见不代表获准使用文件管理 API。

列表、详情、搜索、播放、图片、字幕、下载、兼容客户端及旧深链共用同一权限判定。指定库不可见时不回退到别的库。无库参数的旧链接只在获准范围内解析。聚合首页按作品去重，不能混入其他库私有片源、路径、来源数量或缩略图。按访问范围和发布修订区分缓存。

## 实施依据

数据映射见 [`src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs:328–391`](../../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L328-L391)。路径、季集和用户状态见 [`src/OpenList.Media.Domain/Domain/MediaItem.cs:174–210`](../../src/OpenList.Media.Domain/Domain/MediaItem.cs#L174-L210)、[`UserMediaFileState.cs:8–19`](../../src/OpenList.Media.Domain/Domain/UserMediaFileState.cs#L8-L19)。删除和可见性见 [`src/OpenList.Media/Services/MediaLibraryService.cs:136–167`](../../src/OpenList.Media/Services/MediaLibraryService.cs#L136-L167)、[`L578–611`](../../src/OpenList.Media/Services/MediaLibraryService.cs#L578-L611)。

资源操作见 [`src/OpenList.Infrastructure/Services/FileSystemService.cs:364–463`](../../src/OpenList.Infrastructure/Services/FileSystemService.cs#L364-L463)、[`src/OpenList.Core/Vfs/MountFileSystem.cs:252–272`](../../src/OpenList.Core/Vfs/MountFileSystem.cs#L252-L272) 和 [`src/OpenList.Infrastructure/TaskRecovery/FileTaskExecutor.cs:216–238`](../../src/OpenList.Infrastructure/TaskRecovery/FileTaskExecutor.cs#L216-L238)。候选确认见 [`src/OpenList.Media/Endpoints/MediaBridge.Association.cs:280–343`](../../src/OpenList.Media/Endpoints/MediaBridge.Association.cs#L280-L343)。
