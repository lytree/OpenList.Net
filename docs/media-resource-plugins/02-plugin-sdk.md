# 02 · .NET 插件宿主与七类 SDK 契约

> **规划稿 · 2027-01-01**　[返回总体设计](./README.md) · [文档索引](../README.md)

官方插件预装，可信第三方插件可独立安装，重启服务生效。本文是架构提案，接口名、清单字段和包名均为设计草案。首期发布存储和刮削契约，其他五类按阶段验证后再发布。

## 宿主与项目依赖

| 拟议位置 | 负责内容 | 引用边界 |
| --- | --- | --- |
| `OpenList.Plugin.Abstractions` | 插件标识、能力声明、配置描述、错误与宿主服务 | 仅依赖必要的公共类型，不引用 EF 或 Server。 |
| `OpenList.Plugin.<能力>` | 各类请求、结果和接口 | 引用公共契约。插件开发者只引入所需能力包。 |
| `OpenList.Plugin.Hosting` | 清单校验、依赖加载、注册表、运行状态与恢复 | 引用契约。通过适配器与现有应用服务衔接。 |
| `OpenList.Infrastructure` | 存储适配、挂载、下载任务、资源身份与持久化 | 依赖契约或抽象注册表，不引用第三方插件。 |
| `OpenList.Media` | 刮削策略、字幕、元数据及同步任务 | 由宿主选择提供方，不向插件暴露数据库上下文。 |
| `OpenList.Server` | 组合服务、管理 API、启动和健康检查 | 启动时组装注册表，避免引入反向项目依赖。 |
| `plugins/official/` | 独立构建的官方包和开发示例 | 与第三方共用 SDK，构建时随服务端和桌面端预装。 |

**适配现有实现。** 第一阶段允许宿主将旧 `DriverBase` 和 `IMetadataProvider` 包装成能力描述，保证旧配置继续解析。新插件按清单显式登记。按驱动逐步把公共能力下沉到 SDK，不要求第三方依赖整包 `OpenList.Drivers`。同一实现迁移后移除旧注册入口，避免重复发现。

## 包、安装与恢复

一个插件包包含 `plugin.json`、入口 DLL、依赖描述和私有依赖。预装包从应用目录读取，独立安装包与启停记录放在可配置的持久数据目录，避免随程序升级丢失。标识和版本共同决定实际加载位置。配置与凭据单独保存。

| 清单字段 | 含义与校验 |
| --- | --- |
| `id`、`version`、`displayName` | 稳定的插件 ID、发布版本和可翻译名称。升级不改变 ID。 |
| `sdkRange`、`targetFramework`、`runtimeIds` | 核对契约版本、目标框架和原生运行时支持。首期建议与仓库的 `net10.0` 对齐。 |
| `entryAssembly`、`entryType` | 入口必须位于当前包内。清单检查阶段不执行入口代码。 |
| `capabilities[]` | 每项声明能力类型、提供方 ID、契约版本和配置模式版本。支持一包多能力。 |
| `legacyAliases[]` | 官方迁移映射由宿主维护并校验，第三方不能占用现有驱动名或来源别名。 |

1. **安装预检。** 管理员上传后，检查包大小、展开限制、路径越界、重复路径、依赖缺失、目标平台和标识冲突。列出能力、版本、影响的挂载与媒体库。明确提示插件拥有服务进程权限，来源须可信。

2. **暂存与激活。** 确认后解包到独立版本目录，保存待生效清单。重启时先读取启用清单，再加载与注册，最后启动挂载和后台任务。已运行的程序继续使用原版本，界面并列显示当前版本和待生效版本。

3. **加载与运行。** 每个包使用独立 `AssemblyLoadContext` 和依赖解析器，SDK 契约由宿主共享。实现类型与清单逐一核对。重复能力、依赖异常或契约不兼容只阻止受影响插件注册。该机制只解决依赖问题，不能隔离恶意代码或进程级崩溃。

4. **更新与停用。** 先预览依赖者，再安排重启。停用后保留挂载配置、作品与关联，标记来源不可用，暂停相关写入。卸载默认保留配置。前一版本及其兼容配置可供回退，管理后台不可用时允许通过启动配置跳过外部插件。

5. **配置范围。** 插件级配置保存通用选项，账号与挂载凭据按实例保存，刮削优先级按媒体库保存。表单支持类型、必填项、选项、范围、敏感字段和多语言。敏感值只写，空值表示未改动。运行时令牌更新通过宿主凭据接口按实例与修订号提交。

## 共用调用约定

宿主按能力类型和提供方 ID 查找注册项，并按挂载、来源或任务创建实例。请求携带关联 ID、当前实例配置、取消信号和受限的业务上下文。宿主统一记录耗时、失败类型与可重试时间。插件不直接管理用户身份、库可见性或数据库事务。

错误至少区分未配置、鉴权过期、限流、暂时不可用、确认不存在、冲突、不支持和取消。超时与无权限不能解释为文件已删除。只有可安全重试的操作自动重试，提交结果未知时先查询回执。日志不记录凭据、带签名的链接或原始请求体。

## 七类能力的接口草案

### 首期 · 云盘与刮削

**`IStoragePlugin`。** `OpenMountAsync` 接收实例和根目录配置，返回挂载会话。`ListAsync` 接收父目录与分页游标，返回目录项、下一页标记和完整性。`StatAsync` 返回对象版本、大小、修改时间和可选稳定 ID。`OpenReadAsync` 支持范围、取消与流释放。

写入、移动、上传、直链和条件写入均通过可选能力声明。`MoveAsync` 返回实际目标和可验证的对象身份。`WriteAsync` 可声明只创建或匹配旧版本才更新，无法满足时返回不支持。宿主保管 ResourceId、路径校验、重试和回执。只读插件不显示写入入口。

**`IScraperPlugin`。** `SearchAsync` 接收标题、年份、类型、季集、语言与可选编号，返回候选来源编号、摘要、匹配理由和可选置信度。`GetDetailsAsync` 返回字段、人员、图片描述与来源。`OpenArtworkAsync` 按图片标识读取图片。无文件作品也能调用。

宿主决定来源优先级与是否采纳。不同插件的分数不能直接混用，来源无法给出可靠判断时进入复核。外部编号按来源保存，旧 `tmdb`、`code` 保留兼容映射。NFO 输出使用真实来源类型。未指定图片、人员等字段表示未知，不自动清空既有值。

### 第二期建议 · 字幕与离线下载

**`ISubtitlePlugin`。** `SearchAsync` 接收作品、版本、季集、语言和可选时长，返回候选 ID、格式及版本线索。`DownloadAsync` 返回受大小限制的内容流。宿主验证类型、编码和目标片源，管理字幕轨及同名冲突。无片源时可保留候选，不向任意目录写入。

**`IDownloadPlugin`。** `SubmitAsync` 接收去重请求号、来源和工具可访问的暂存位置，返回外部任务号。`GetStatusAsync`、`CancelAsync` 和可选 `FetchAsync` 支持恢复与取回。云盘自带下载可走挂载能力。宿主验证目标、执行转存、恢复中断任务，完成后仅登记资源候选。

### 第三期建议 · 文件预览与通知

**`IPreviewPlugin`。** `DescribeFormats` 声明格式、大小限制和输出类型。`CreatePreviewAsync` 接收经授权的只读流及生成参数，返回文本、图片或浏览器支持的媒体内容。由前端注册表决定展示顺序和回退。首版建议使用宿主渲染器，避免第三方脚本直接进入管理页面。

**`INotificationPlugin`。** `ValidateChannelAsync` 检查渠道配置。`SendAsync` 接收消息 ID、已脱敏内容和目标配置，返回渠道回执、失败分类与重试提示。宿主管理订阅、频率和去重。通知失败不撤销已完成的资源或媒体操作。

### 第四期建议 · 自动化事件

**`IEventHandlerPlugin`。** `Subscriptions` 声明关注的事件类型和版本，`HandleAsync` 接收事件 ID、发生时间、资源或作品 ID、修订号及因果链，返回希望执行的动作列表。初期只开放请求扫描、提交刮削任务与发送通知等受控动作。自动绑定资源、放开权限和强制覆盖文件不在动作清单内。

业务事务提交后由持久事件记录驱动分发。按事件和订阅者分别记账，支持重复投递和失败重放。为动作设置去重键、来源链和深度限制。一个处理程序故障不得覆盖或阻断现有搜索索引更新。

## 开发与交付验证

为每类能力提供契约测试与最小示例。首期用只读存储和离线假刮削器验证外部独立编译、安装、重启、调用、禁用和回退。再用一个现有官方驱动与一个刮削来源验证旧配置迁移。发布的 SDK 包、示例、兼容矩阵和预装清单按版本对应。

服务端与桌面包都要从实际发布目录加载插件。测试两个插件引用不同版本的同名依赖、缺少依赖、ID 冲突、旧版配置、一次不兼容更新、外部插件被跳过，以及禁用后旧挂载和候选依然保留。

## 仓库接入点

启动与挂载见 [`src/OpenList.Server/Program.cs:164`](../../src/OpenList.Server/Program.cs#L164)、[`L316`](../../src/OpenList.Server/Program.cs#L316)、[`L463`](../../src/OpenList.Server/Program.cs#L463)、[`L646`](../../src/OpenList.Server/Program.cs#L646)，存储发现见 [`src/OpenList.Infrastructure/Services/MountService.cs:84–115`](../../src/OpenList.Infrastructure/Services/MountService.cs#L84-L115)、[`StorageService.cs:268–277`](../../src/OpenList.Infrastructure/Services/StorageService.cs#L268-L277)。发布布局见 [`build/build.cs:785–797`](../../build/build.cs#L785-L797)。桌面工作目录见 [`src/OpenList.Desktop/Services/OpenListCoreService.cs:267–288`](../../src/OpenList.Desktop/Services/OpenListCoreService.cs#L267-L288)、[`L340–346`](../../src/OpenList.Desktop/Services/OpenListCoreService.cs#L340-L346)。

刮削和字幕见 [`src/OpenList.Media/MediaModule.cs:100–119`](../../src/OpenList.Media/MediaModule.cs#L100-L119)、[`src/OpenList.Media.Domain/Abstractions/IMetadataProvider.cs:10–30`](../../src/OpenList.Media.Domain/Abstractions/IMetadataProvider.cs#L10-L30)、[`ISubtitleService.cs:5–18`](../../src/OpenList.Media.Domain/Abstractions/ISubtitleService.cs#L5-L18)。下载见 [`src/OpenList.Core/Interfaces/IOfflineDownloadTool.cs:9–52`](../../src/OpenList.Core/Interfaces/IOfflineDownloadTool.cs#L9-L52)。预览、通知及事件入口见[总体设计的七类接口草案](./README.md#七类接口草案)。
