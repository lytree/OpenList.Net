# OpenList.Net 资源库与媒体库联动及插件设计

> **规划稿 · 2027-01-01**　[文档索引](../README.md) · [现行媒体后端架构](../media-backend-architecture.md) · [文件与媒体协同开发手册](../project-development-spec-2026-12.md)

资源库管理文件身份与位置，媒体库通过手动关联把多个播放源组织成一部作品。作品可以跨库共享，只有主管媒体库负责刮削和同步。七类插件共用一套 .NET SDK 与管理机制，首期先接入云盘和刮削。

下方「规划范围」记录已确定的需求。数据表、接口名称、迁移方式和阶段安排为待评审的设计建议。

## 设计文档

- [01 · 资源身份、作品关系与跨库权限](./01-resource-model.md)
- [02 · .NET 插件宿主与七类 SDK 契约](./02-plugin-sdk.md)
- [03 · 管理界面、API 与同步流程](./03-api-and-ui.md)
- [04 · 分阶段实施、数据迁移与验收](./04-implementation-plan.md)
- [05 · 首期插件宿主与 SDK 落地记录](./05-implementation-status.md)

## 作品、媒体库与资源的关系

一个作品可被多个媒体库收录。每个版本或单集可关联多个资源，某个库可以只开放其中一部分播放源。

```text
电影库（主管） ──┐
                 ├── 作品 ──┬── 剧场版 ───┬── 本地 1080p
家庭库（收录） ──┘          │             └── 云盘 4K
                            └── 其他剪辑版 ─── 本地 4K
```

电影库负责更新共享资料。假设家庭库只开放本地 1080p，文件离线时，家庭库仍展示作品详情，播放按钮禁用。

## 规划范围

### 作品与跨库共享

- **一部作品，多个资源。** 资源库管理各份文件。媒体库用一个作品条目展示多个播放源，共享刮削信息和收藏。用户可以切换云盘、清晰度或版本。
- **跨库复用同一作品。** 多个媒体库可收录同一作品并引用相同资源。全局共享作品资料，同一用户的收藏和观看进度跨库一致，各库独立控制展示与访问权限。
- **为作品指定主管媒体库。** 默认由创建作品的库负责刮削和元数据同步。其他库共享结果，管理员可以手动转移管理权。
- **按版本和剧集共享进度。** 电影的同一剪辑版本、剧集的同一季同一集且同一版本，切换播放源时沿用进度。不同剪辑版或不同集各自记录。

### 资源发现与手动关联

- **由用户决定资源归属。** 系统只推荐候选作品。即使外部作品 ID 或文件哈希完全相同，也要等用户确认后才能关联。重新扫描和刮削不能自动改挂到其他作品。
- **从资源库添加。** 选择文件后，可以将它们关联到已有作品，也可以新建作品。
- **从媒体库添加。** 可以先创建作品并刮削，暂时没有播放源，之后再从资源库选择文件。
- **按目录发现新资源。** 用户可指定扫描目录。新文件进入待确认列表，由用户决定是否创建作品或关联已有作品。
- **用资源 ID 跟踪已关联文件。** 资源库维护 `ResourceId` 与当前位置。站内改名、移动成功后沿用关联。外部变更仅在可靠的云盘文件 ID 能证明是同一文件时自动跟随，否则交由用户确认。

### 刮削、展示与同步

- **按媒体库配置刮削。** 每个媒体库独立选择刮削模式、插件、调用优先级和更新规则。所有模式都保留人工确认资源归属的要求。
- **媒体库独立保存刮削结果。** 即使作品尚未绑定文件，或播放源所在云盘离线，仍可查看已保存的作品资料和图片。
- **没有播放源也展示作品。** 所有原本有权浏览作品的人都能看到作品和详情，包括获准访问的访客。没有可播放来源时禁用播放按钮。
- **可配置自动同步。** 媒体库保留主副本，可将 NFO、海报和背景图自动同步到资源目录。
- **智能保护已有文件。** 自动同步只更新由 OpenList.Net 生成且此后未经修改的文件。其他已有文件原样保留并提示冲突。

### 插件管理与范围

- **独立安装可信的 .NET 插件。** 提供官方 SDK，第三方可独立开发。管理员通过管理后台安装插件包，重启服务后生效。插件在服务进程内运行，拥有与服务相同的系统权限，只适用于可信代码。
- **官方插件随程序预装。** 现有云盘驱动和刮削器逐步迁移到同一套 SDK。官方插件与第三方插件使用相同的管理机制，用户安装 OpenList.Net 后即可使用预装能力。
- **七类插件统一设计，分期实现。** 首期支持云盘存储和元数据刮削，后续分阶段接入字幕、离线下载、文件预览、消息通知和自动化事件。

## 跨库共享与作品归属

详见[01 · 资源身份、作品关系与跨库权限](./01-resource-model.md)。

以《星际穿越》为例，用户把已收录的作品加入「家庭共享」库后，两个库引用同一条作品记录。在「电影」库看到第 35 分钟，同一用户从「家庭共享」打开同一版本可继续播放。

| 对象 | 负责保存的内容 | 关联方式提议 |
| --- | --- | --- |
| 资源 | 稳定 ID、存储身份、路径、可用性 | 每个文件保留一份记录，位置可更新。 |
| 作品 | 标题、演员、海报、来源编号 | 作品可加入多个媒体库，收藏按用户和作品保存。 |
| 版本或单集 | 剪辑版、季集、分段、对应片源 | 通过用户确认的关联引用资源，进度按用户与版本或单集保存。 |
| 媒体库 | 作品清单、展示、访问权限和刮削策略 | 通过库与作品的关联记录控制可见性，不复制作品。 |

**权限建议。** 作品加入公开库时，用户明确选择允许该库使用的片源。访问时分别校验库、作品和片源权限。无可用来源时仍可在获准的库中浏览作品。移出某个库只解除该库的收录关系，不删除其他库仍使用的资料、文件或进度。

**主管媒体库决定更新规则。** 例如作品在「电影」库创建并自动刮削，「家庭共享」库采用手动模式。加入「家庭共享」后仍由「电影」库负责更新。管理员将主管库转为「家庭共享」后，后续更新遵循手动模式，两库仍共享资料。

**转交建议。** 从主管库移出仍由其他库收录的作品前，先选定新的主管库。转交时保留资料、关联和进度，旧任务写入前重新核对主管库和配置版本。转交本身不触发覆盖或新增同步目标。

**迁移与验收建议。** 当前删库会连同作品、媒体文件记录、演职员关联和用户状态一起清理。升级时建议保留原作品 ID，新增库与作品的关联。删除收录库后，验证另一库仍能打开作品、播放和续播，私有片源不随之公开。保留原播放记录，无法确定版本的条目先由用户核对。见 [`src/OpenList.Media/Services/MediaLibraryService.cs:152–167`](../../src/OpenList.Media/Services/MediaLibraryService.cs#L152-L167)、[`L578–611`](../../src/OpenList.Media/Services/MediaLibraryService.cs#L578-L611) 和 [`src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs:378–391`](../../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L378-L391)。

## 切换播放源的例子

| 操作 | 预期结果 |
| --- | --- |
| 收藏《星际穿越》，本地 1080p 看到第 35 分钟。 | 作品保留收藏和进度。 |
| 系统发现同版本的云盘 4K 文件，作品 ID 一致。 | 只提示候选作品，详情页仍只有本地播放源。 |
| 用户确认将 4K 文件关联到《星际穿越》。 | 同一详情页可切换到 4K，沿用收藏，从第 35 分钟继续。 |

现有资源页已支持选中文件后进入导入流程，见 [`frontend/src/pages/home/index.tsx:154–163`](../../frontend/src/pages/home/index.tsx#L154-L163)。现有扫描按目录或库根散文件划分条目，需要将发现文件和创建作品分开，见 [`docs/media-library-guide.md:57–58`](../../docs/media-library-guide.md#L57-L58)。

**切换版本和剧集。** 如果用户在第一季第 2 集看到第 18 分钟，切换到该集同一版本的另一个来源时从第 18 分钟继续。第 3 集和第 2 集的另一剪辑版都保留各自的进度。

**实现建议。** 进度按用户和具体版本或单集保存。分段影片另记分段序号。文件仍可分别保存音轨、字幕偏好和播放记录。关联时保存用户确认的版本、季和集，避免改名影响进度。现有文件级进度与路径解析见 [`src/OpenList.Media.Domain/Domain/UserMediaFileState.cs:8–19`](../../src/OpenList.Media.Domain/Domain/UserMediaFileState.cs#L8-L19)、[`src/OpenList.Media.Domain/Domain/MediaItem.cs:181–184`](../../src/OpenList.Media.Domain/Domain/MediaItem.cs#L181-L184) 和 [`src/OpenList.Media/Services/SeriesFolders.cs:66–74`](../../src/OpenList.Media/Services/SeriesFolders.cs#L66-L74)。

## 插件设计

详见[02 · .NET 插件宿主与七类 SDK 契约](./02-plugin-sdk.md)。

**已确定的安装流程。** 开发者用 SDK 打包，管理员在后台安装，界面提示待重启。服务重启后加载插件。

### 共用插件宿主的设计建议

**插件包与加载。** 每个包用 `plugin.json` 声明稳定标识、版本、SDK 兼容范围、入口程序集和能力列表。安装时验证包内容和版本，下一次服务启动时按启用清单注册。一个包可提供多种能力，各实现分别注册。

**配置与升级。** 宿主管理每个插件的版本和启停，挂载账号、刮削来源和通知渠道单独配置。插件声明配置字段，宿主生成表单并脱敏。保留上一可用版本。遇到不兼容、重复标识或加载异常时标记不可用，保留关联与配置并提示恢复办法。

**依赖和信任。** 宿主与插件共享 SDK 契约，每包单独加载私有依赖。进程内加载不能隔离恶意代码或进程崩溃，管理后台应提示信任风险，并提供跳过外部插件的恢复方式。

### 七类接口草案

以下为拟议 SDK 名称与能力边界。通用接口负责注册、配置和生命周期，业务接口只描述各自需要交换的数据。

| 能力与拟议接口 | 插件输入与返回值 | 宿主职责 |
| --- | --- | --- |
| 云盘 `IStoragePlugin` | 挂载配置和路径 → 目录项、文件流、读写结果，可选稳定对象 ID | 维护资源 ID、访问校验、挂载和移动记录 |
| 刮削 `IScraperPlugin` | 片名、年份或来源编号 → 候选、详情、图片和匹配依据 | 选择来源、应用每库策略、保存主副本和同步 |
| 字幕 `ISubtitlePlugin` | 版本、季集及语言 → 候选和字幕内容 | 校验格式与目标，绑定对应版本或单集 |
| 下载 `IDownloadPlugin` | 下载请求 → 任务编号、进度、取消结果和产物 | 调度、恢复、转存至资源库，完成后等待人工关联 |
| 预览 `IPreviewPlugin` | 文件类型和授权读取流 → 可渲染的文本、图片或媒体流 | 限制读取范围和大小，选择前端渲染器，失败时回退 |
| 通知 `INotificationPlugin` | 已脱敏的消息与渠道配置 → 投递回执 | 管理订阅、去重、重试和投递记录 |
| 自动化 `IEventHandlerPlugin` | 已提交的业务事件和事件 ID → 建议执行的动作 | 校验动作和权限、排队、去重并阻止循环触发 |

**跨插件示例。** 下载完成后，宿主登记资源并发布事件。自动化插件可以请求发送待确认通知，通知插件负责投递。只有用户确认后才建立作品关联。任何刮削模式都不能跳过这一步。

**可复用的接口。** 字幕检索与写回已有分工，下载器已有任务和产物接口。预览器当前由前端选择，建议 .NET 插件只提供受支持的预览数据，沿用现有前端渲染逻辑。见 [`src/OpenList.Media.Domain/Abstractions/ISubtitleService.cs:5–18`](../../src/OpenList.Media.Domain/Abstractions/ISubtitleService.cs#L5-L18)、[`src/OpenList.Core/Interfaces/IOfflineDownloadTool.cs:9–52`](../../src/OpenList.Core/Interfaces/IOfflineDownloadTool.cs#L9-L52)、[`frontend/src/pages/home/previews/registry.ts:388–420`](../../frontend/src/pages/home/previews/registry.ts#L388-L420)。

**事件分发建议。** 桌面通知目前处理本机提示。服务端应单独分发任务完成等事件，让索引更新与自动化订阅互不覆盖。见 [`src/OpenList.Desktop/Services/NotificationService.cs:44–108`](../../src/OpenList.Desktop/Services/NotificationService.cs#L44-L108)、[`src/OpenList.Infrastructure/Services/ObjsUpdateHooks.cs:17–25`](../../src/OpenList.Infrastructure/Services/ObjsUpdateHooks.cs#L17-L25) 和 [`src/OpenList.Infrastructure/Services/SearchService.cs:52`](../../src/OpenList.Infrastructure/Services/SearchService.cs#L52)。

### 现有实现与迁移

**现有接入方式。** `MountService` 从已加载的 `OpenList*` 程序集发现 `DriverBase` 子类。刮削器通过 `IMetadataProvider` 注册，部分逻辑直接按 `tmdb` 和 `code` 选取。参见 [`src/OpenList.Infrastructure/Services/MountService.cs:84–110`](../../src/OpenList.Infrastructure/Services/MountService.cs#L84-L110)、[`src/OpenList.Media/MediaModule.cs:100–119`](../../src/OpenList.Media/MediaModule.cs#L100-L119)、[`src/OpenList.Media/Services/MediaMetadataService.cs:65–66`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L65-L66)、[`L387–407`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L387-L407)。

**预装与升级。** 官方插件随服务端和桌面端的服务程序一起发布。建议单独保管用户安装的插件和启停设置，升级时保留原有挂载名称、凭据与刮削配置。宿主通过统一注册表解析驱动和刮削器，拒绝重复标识，防止插件覆盖已有来源。

**刮削来源兼容。** 现有混合规则限定 `tmdb`、`code`、`none`，部分逻辑把非 `code` 的外部编号写入 `TmdbId`。建议为每个来源分别保存作品编号，兼容原有字段。参见 [`src/OpenList.Media.Domain/Domain/MixedScrapeRule.cs:67–68`](../../src/OpenList.Media.Domain/Domain/MixedScrapeRule.cs#L67-L68) 和 [`src/OpenList.Media/Services/MediaMetadataService.cs:1051–1072`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L1051-L1072)。

## 刮削结果与自动同步

详见[03 · 管理界面、API 与同步流程](./03-api-and-ui.md)。

### 按媒体库选择刮削策略

| 刮削模式 | 首次获取资料 | 后续更新 |
| --- | --- | --- |
| 首次确认，自动补缺 | 用户选择来源和对应作品后获取详情与图片。 | 自动补充缺失字段，保护人工编辑。 |
| 全自动刮削 | 创建作品后自动搜索，高置信度结果自动应用，其他结果等待确认。 | 按本库规则刷新。 |
| 完全手动 | 用户主动搜索、预览并确认写入。 | 每次由用户触发和确认。 |

**关联边界。** 扫描发现的文件先进入待确认列表。即使选择全自动刮削，插件也不能擅自把文件绑定到作品。给已有作品添加另一个播放源时，建议直接复用作品资料。

**兼容建议。** 延续现有每库语言、混合库匹配规则、候选审批与字段保护逻辑。候选来源有冲突或缺少可靠分数时，建议等待用户确认。见 [`src/OpenList.Media.Domain/Domain/MediaLibrary.cs:28–38`](../../src/OpenList.Media.Domain/Domain/MediaLibrary.cs#L28-L38)、[`L76`](../../src/OpenList.Media.Domain/Domain/MediaLibrary.cs#L76) 和 [`src/OpenList.Media/Services/MediaMetadataService.cs:485–506`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L485-L506)、[`L616–647`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L616-L647)、[`L988–1038`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L988-L1038)。

### 主副本与目录同步

**存储方案提议。** 按作品 ID 在数据库中保存元数据，在独立目录持久保存原图。复用现有图片接口和权限检查。根据已保存的作品信息生成 NFO，避免读取某个播放源才能展示作品。

**同步方案提议。** 先保存主副本，再由后台任务向已启用同步的关联目录写入。各目标分别记录结果。只读目录跳过，离线目录恢复后重试，重试前重新核对关联与最新版本。扫描器不把自身同步的文件当作新修改。

| 目标文件情况 | 智能保护规则 |
| --- | --- |
| 文件不存在 | 创建副本。 |
| 上次由 OpenList.Net 为同一作品写入，内容未变 | 自动更新到最新版本。 |
| 文件原来就有、被其他工具改过或无法核实归属 | 保留现有文件，提示冲突，等待用户决定。 |

**实现建议。** 按作品、目标存储和文件记录上次成功写入的内容摘要或可靠版本号。写入前重新核对，优先使用有版本条件的写入。无法确认文件未变时跳过该文件并提示，继续同步其他文件。

**现有实现。** 整条自动刮削要求已有可刮削文件，图片与 NFO 依赖作品目录。NFO 已区分覆盖和只补缺两种写法。需将主副本保存与写入资源目录分开。参见 [`src/OpenList.Media/Services/MediaMetadataService.cs:87–98`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L87-L98)、[`L1082–1116`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L1082-L1116)、[`L1127–1195`](../../src/OpenList.Media/Services/MediaMetadataService.cs#L1127-L1195)。

## 资源身份与路径变化

**现有结构与迁移建议。** 当前作品按库和目录设唯一约束，媒体文件路径全局唯一。建议将资源、作品和库的收录关系拆开。升级时保留原有作品与文件的映射，不按片名或外部编号自动合并历史记录。见 [`src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs:328–359`](../../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L328-L359)。

**首次关联与后续跟踪。** 首次将资源添加到作品必须由用户确认。随后文件位置变化时，媒体库继续引用同一个 `ResourceId`。更新位置不会为作品添加新资源。

| 已关联文件的变化 | 处理方式 |
| --- | --- |
| 在资源库把文件从 `下载` 移到 `电影` | 操作成功后更新位置，保留原关联、收藏和进度。 |
| 用云盘客户端在同一账号内改名，驱动返回可靠且不变的文件 ID | 自动更新路径。 |
| 旧文件消失，只有同名文件或无法核对身份 | 保留原记录，提示用户重新关联。不得自动绑定。 |

**实现建议。** 云盘 ID 要限定在对应存储和账号的范围内。驱动无法提供可靠 ID 时，不根据路径、片名或哈希推断新关联。资源离线或身份不明时暂停该来源的写入，重试前再核对目标，避免把海报写到旧路径。

现有资源库改名和移动在 [`src/OpenList.Infrastructure/Services/FileSystemService.cs:364–463`](../../src/OpenList.Infrastructure/Services/FileSystemService.cs#L364-L463)，媒体整理另外更新路径，见 [`src/OpenList.Media/Services/MediaOrganizeService.cs:816`](../../src/OpenList.Media/Services/MediaOrganizeService.cs#L816)。缺失文件已有重新关联候选接口，见 [`src/OpenList.Media/Endpoints/MediaBridge.Association.cs:170–179`](../../src/OpenList.Media/Endpoints/MediaBridge.Association.cs#L170-L179)。

**跨挂载移动。** 建议仅在完整迁移成功且能够验证时保留原 ID。复制使用新 ID，操作中断或目标冲突时保留原记录供用户核对。现有 VFS 对跨挂载移动有限制，见 [`src/OpenList.Core/Vfs/MountFileSystem.cs:252–272`](../../src/OpenList.Core/Vfs/MountFileSystem.cs#L252-L272) 和 [`src/OpenList.Infrastructure/TaskRecovery/FileTaskExecutor.cs:216–238`](../../src/OpenList.Infrastructure/TaskRecovery/FileTaskExecutor.cs#L216-L238)。

### 无播放源作品的展示

**可见性与播放分开判断。** 新建作品尚未绑定文件、最后一个播放源被移除或所有来源暂时离线时，作品仍保留在目录中。收藏和观看记录保留。每次播放仍须校验来源权限与可用性。

**展示建议。** 管理员可按「待绑定」「资源缺失」「暂时离线」筛选。访客在没有获准播放的来源时看到「暂无可用片源」，不展示私有来源的名称、路径或数量。未绑定或暂时离线本身不构成删除理由。现有清理和可见性检查见 [`src/OpenList.Media/Services/MediaCleanupService.cs:87–110`](../../src/OpenList.Media/Services/MediaCleanupService.cs#L87-L110)、[`src/OpenList.Media/Services/MediaLibraryService.cs:578–608`](../../src/OpenList.Media/Services/MediaLibraryService.cs#L578-L608)。

## 实施顺序建议

首期先验证跨库播放和独立插件加载，再并行建设资源与作品模型、插件宿主。三种入库入口共用确认流程。接通主管库刮削、独立存储和智能同步后，在旧库副本上演练迁移和回退。

| 阶段 | 交付目标 | 进入下一阶段前要证明的结果 |
| --- | --- | --- |
| 首期 | 双库联动、宿主与 SDK、云盘和刮削 | 跨库播放权限正确，旧数据可对账，两种发布包均可加载、停用和回退插件。 |
| 第二期 | 字幕与离线下载 | 字幕按版本和单集匹配。下载可恢复且不会自动绑定作品。 |
| 第三期 | 文件预览和消息通知 | 预览失败可回退，通知失败不影响业务任务。 |
| 第四期 | 自动化事件 | 事件可重放且不重复执行，能阻止循环，始终保留人工确认。 |

## 建议的验收场景

详见[04 · 分阶段实施、数据迁移与验收](./04-implementation-plan.md)。

- 同一作品加入两个库，两个库采用不同刮削规则。只有主管库发起更新，转交后旧任务不能覆盖新结果。
- 在资源库手动添加、在媒体库先建作品后选文件、在扫描列表确认入库，三条路径都能选择已有作品，扫描和插件均不能自动建立关联。
- 同一集换源续播，切换到另一集或剪辑版时进度独立。站内改名后仍能续播，身份不明的同名文件等待确认。
- 最后一个片源离线时，原本获准浏览的访客仍能查看海报和详情，无法播放，也看不到私有来源信息。
- 同步前手动编辑一个 NFO。同步跳过该文件并报告冲突，其他未改动的副本正常更新。
- 在服务端和桌面发布包中分别安装可信云盘和刮削插件，重启验证可用。预装插件保留原有挂载与配置，不兼容的插件给出可恢复的错误。
