# 05 · 首期插件宿主与 SDK 落地记录

> **实施记录 · 2027-01-01**　[返回总体设计](./README.md) · [文档索引](../README.md)

本页记录 `02-plugin-sdk.md` 中「2B 插件宿主与基础 SDK」在仓库中的实际落地范围，以及尚未实施的部分。规划稿仍为设计建议，实现以本页与代码为准。

## 已交付

### SDK 契约项目

| 项目 | 内容 |
| --- | --- |
| `src/OpenList.Plugin.Abstractions` | 插件标识、清单模型（`plugin.json`）、配置字段描述、错误分类（未配置 / 鉴权过期 / 限流 / 暂时不可用 / 确认不存在 / 冲突 / 不支持 / 取消）、调用上下文与宿主服务；不引用 EF / Server。 |
| `src/OpenList.Plugin.Storage` | `IStoragePlugin` 与挂载会话：列目录（游标与完整性标记）、`Stat`（版本与可选稳定 ID）、范围读取；写入 / 条件写入与移动通过可选接口 `IStorageWriteSession`、`IStorageMoveSession` 声明，只读插件无需实现。 |
| `src/OpenList.Plugin.Scraper` | `IScraperPlugin`：搜索候选（来源、编号、匹配理由、置信度）、详情（字段 / 类型 / 人员 / 图片描述，缺省字段表示未知）、按图片标识读取图片流；无文件作品也能调用。 |

### 宿主 `src/OpenList.Plugin.Hosting`

- **清单校验**：id / SemVer / SDK 兼容范围（`>=`、`<`、`^`、`~`、`x`、`||`）/ `net10.0` / 运行时标识 / 入口程序集与入口类型 / 能力声明（首期仅放行 `storage`、`scraper`，其余能力类型为保留未发布）/ 配置字段模式校验。第三方声明 `legacyAliases` 或占用宿主保留驱动名 / 来源别名会被拒绝。
- **包安全预检**：zip 大小、条目数、展开体积上限，拒绝路径越界、重复路径、符号链接、缺失 `plugin.json` 或入口程序集；清单检查阶段不执行入口代码。预检结果与包 SHA-256 绑定。
- **安装与版本切换**：确认后展开到独立版本目录 `<dataDir>/packages/<id>/<version>/` 并登记待生效版本，重启服务后生效；升级保留上一版本用于回退；预装包从 `<baseDir>/plugins/**` 读取，外部包与状态记录保存在数据库同目录的 `plugins/` 下（可由 `OpenList__Plugins__DataDirectory` 覆盖）。
- **启用 / 停用 / 回退 / 卸载**：先返回影响预览，凭预览确认提交；相同 `requestId` 与相同操作内容返回第一次结果，不同内容返回冲突。停用与卸载默认保留配置和业务数据；Windows 上已加载程序集占用包目录时进入 `pending-deletions.txt` 待下次启动清理。
- **隔离加载**：每个插件使用独立可回收 `AssemblyLoadContext` 与依赖解析器，SDK 契约程序集由宿主共享；清单能力与实现类型逐一核对；不兼容、缺依赖、加载异常、提供方重复只阻止受影响插件，其余插件与主程序继续工作。
- **注册表**：`PluginHost.StorageProviders` / `ScraperProviders` 按能力类型与提供方 ID 查找，调用方不依赖具体插件类型；调用上下文携带实例配置、修订号与取消信号。
- **配置存储**：实例配置保存在 `<dataDir>/settings/<pluginId>/<instanceId>.json`；按声明类型 / 必填 / 范围 / 选项校验，敏感字段只写、读取时脱敏且空值表示未改动，保存带修订号并发检查并返回是否需要重启。
- **恢复入口**：`OpenList__Plugins__SkipExternal=true` 跳过全部外部安装插件，仅加载预装插件，保留其配置与安装文件。

### 管理 API 与界面

- `GET /api/admin/plugins`：运行版本、待生效版本、可回退版本、兼容性、脱敏错误、能力、配置字段、信任提示。
- `POST /api/admin/plugins/install/preview`：上传 zip（multipart 字段 `package`）返回预检结果、能力、冲突与警告；`POST /api/admin/plugins/install/confirm` 确认安装（`previewId` + `requestId`）。
- `POST /api/admin/plugins/{id}/actions`：`enable` / `disable` / `rollback` / `uninstall`；不带 `previewId` 返回影响预览，带 `previewId` 确认提交。
- `GET/POST /api/admin/plugins/{id}/instances/{instanceId}/settings`：读取脱敏表单 / 按修订号保存。
- 管理台新增 `/@manage/plugins` 页面（侧栏「系统 → 插件」）：查看状态与错误、上传预检安装、操作预览确认、实例配置表单；新增中文 / 英文语言包。

### 官方示例预装插件

- `plugins/official/ReadOnlyStorage`（`official.readonly-storage` / `readonly-sample`）：只读云盘示例，实现列目录、`Stat`、范围读取，不实现写 / 移动可选能力。
- `plugins/official/OfflineScraper`（`official.offline-scraper` / `offline-sample`）：离线假刮削器，内置固定作品、人员与 SVG 图片，不访问网络。
- 两者与服务端共用同一套 SDK 与清单格式；服务端构建 / 发布目标会把入口 DLL 与 `plugin.json` 复制到输出目录的 `plugins/official/<包>/`，桌面端复用服务端程序集目录因此同样可加载。

## 尚未实施（按规划稿后续推进）

- 资源身份与作品模型（`01-resource-model.md`）：`Resource` / `ResourceIdentity` / `LocationHistory` / `DiscoveryCandidate`、跨库收录与主管库、`PlaybackUnit` 与跨源续播、片源级权限与迁移。目前媒体仍沿用现有 `MediaItem.LibraryId` 单库模型。
- 现有官方云盘驱动与刮削器迁移到插件 SDK：当前仍走 `DriverBase` 自动发现与 `IMetadataProvider` 注册；宿主已预留 `ReservedProviderIds` 防止第三方占用现有驱动名。
- 入库三入口统一预览确认、资源目录发现候选、每库三种刮削策略、独立资料存储、目录智能同步与迁移演练。
- 第二至四期能力契约：字幕、离线下载、文件预览、消息通知、自动化事件（当前清单校验会把保留能力类型判为未发布）。


## 第一批加固验证（2027-01-01，隔离候选）

基线为主线 `00d69dc`，独立保留了原 Codex 会话相关 48 个源码文件；原工作目录和当前发版候选都不参与本次开发。此批只完成 2B 宿主基础设施的真实安全修正，不表示资源模型、业务入库或七类插件全部实现。

- 包路径：严格 SemVer（含预发布、构建元数据），阻止版本携带路径及 Windows 设备名、ZIP 文件/目录父子碰撞、异常空字段；展开时复核原包摘要；外部上传不得凭空宣称官方身份或占用已保留提供方。
- 生命周期：确认预览使用不可作为路径的 UUID，绑定账户及当前 JWT 会话、获准动作、请求号及插件状态；同时提交串行化，原请求回执可重放，旧状态/异会话/错路由/错动作拒绝。启用操作实际使用经确认的兼容版本。
- 记录与加载：包清单必须与外部安装登记 ID、版本对应；状态、回执、配置损坏不按空记录覆盖，启动时状态不可读则全部插件保持未加载，待删除队列不执行；目标已重装/仍登记不清理。配置值与修订使用同一快照。
- 仅限可信进程内插件：并非安全沙箱，已运行代码不能被即时撤回。状态与回执仍是独立文件，跨文件崩溃的原子恢复与配置敏感值加密/平台密钥保管仍需单独验收；当前不得据此启用新正式云盘、刮削、挂载/资源业务写入。

Windows Release：完整编译 0 错误；既有插件基线 10/10，新增拒绝、生命周期与实际第二 JWT 会话测试后 13/13（0 失败、0 跳过）。测试通过不等同多端发布包或真实第三方云盘验证。

## 第二批 · 可执行发布布局与管理确认回执（2027-01-01，独立候选）

- Cake 服务端、桌面发布步骤和 GitHub Actions 明确保留 `plugins/official` 目录中的独立入口 DLL 与清单；Docker 的分层恢复图及运行层包含官方示例项目与产物。新增 `scripts/verify-plugin-bundle.mjs` 校验已发布的两个官方样例清单、DLL 与独立 PE 文件。
- 实测同一源码先后发布 AppRelative 父目录与桌面根目录布局，原 SDK 增量生成会错误复用同一个 apphost。分别保存父目录 / 根目录 apphost 的中间产物，连续两次发布后 EXE 摘要确实不同。此验证针对 Windows x64 桌面包中的真实服务核心，不等同于完整桌面 GUI 安装或其他 RID。
- 管理台确认使用可本地化的明确操作；确认响应不确定时保留原预览 ID、请求 ID 和发起会话，只允许同请求重试，读取权威列表；拒绝跨会话重发，未确认前阻止新插件修改及保存，避免重复提交。
- 独立发布入口验收：实际 Windows x64 单文件 apphost、临时 SQLite、随机回环端口，两个 SDK-only 外部合成插件独立编译并使用同名不同版本私依赖、另一外部插件缺失其私依赖，实际安装/重启/禁用/安全模式检查。两个真实发布布局各成功加载官方插件；桌面根目录核心也独立安装外部包、重启并加载。实际 Edge 1440/390 双主题、配置脱敏、真实服务器已提交但浏览器响应丢失以及原请求重放。44/44，0 失败；6 张真实截图。Windows Release 插件/API 13/13，前端完整 101 文件 / 693 测试全部通过，类型检查与生产构建通过。
- 限制：本机 Cake 全部 runtime-pack 缓存缺失，测试发布布局只使用机器上已安装且匹配的 .NET 10.0.16 runtime 文件复制到独立目录；实际 apphost 与插件 DLL 不是模拟。Docker、其他 RID 与完整桌面 GUI 尚未独立验收；此批没有接入真实存储/刮削提供方、资源写入或正式服务。
