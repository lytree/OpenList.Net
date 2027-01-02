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

- 资源身份与作品模型（`01-resource-model.md`）：2A-1 已开始添加独立影子关系和一次性合成显式确认事务（见下节）；实际资源发现、路径移动稳定身份、跨库消费者、片源 ACL/续播和历史数据受控迁移尚未切换。目前产品媒体仍沿用现有 `MediaItem.LibraryId` 单库模型。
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

## 第三批 · 2A-1 资源与作品关系基础（隔离影子模型）

- SQLite 与 PostgreSQL 分别生成纯加法迁移，共 11 张新表；原表无 AlterColumn/AddColumn。稳定宿主资源 UUID、作用域/当前路径唯一索引、原生身份键（只留模型）、位置历史、发现候选、主管归属与库收录、明确版本/单集 PlayUnit、旧 FileId 与资源/单元链接、每库明确片源关系、按用户和单元的进度、请求回执。库-作品-片源使用复合外键禁止跨作品混入；现有 ItemId/FileId 不重新编号，无自动按名称/番号/外部 ID 合并。
- 只在未注册到产品入口的内部事务中验证显式命令：检查旧 Item/File 修订与来源、Local 存储配置摘要、当前最深挂载边界与路径唯一，明确选择另一资源属同版或独立单元；首个源仅一对一复制旧用户进度的影子值，未确认的另一个有旧进度的源拒绝合并。收录第二库时只记录操作者明确选入的片源；原收藏、旧文件状态及音轨字幕偏好不修改。服务尚未获得实际 VFS 扫描证据与正式 JWT 人工确认适配，任何此类记录不代表访问授权。
- 备份依赖顺序覆盖新表、原位置及操作回执在 EF 常规写入中仅追加；全备份恢复不可删除/改写已知历史或回执，校验失败在事务内回滚。影子证据恢复有 10000 条每类及字段长度限制，正式大规模迁移前需要基于实测重新制定可分批恢复策略。
- 尚未实现真实稳定原生身份、改名后延续资源 ID、目录/跨挂载操作、主管库转交及业务刮削与同步执行、源权限检查器、旧链接迁移、用户可见续播和新增 API/UI。没有自动建库/迁移、读写媒体、扩大权限或启用开关。后续 2A-2 接入经过实测的只读 VFS 观察和现有审核入口之前，保持本模块无 DI/HTTP 注册。
Windows Release 0 错误；真实 SQLite 3/3（两种独立 Local 存储配置合成观察、旧库数据、共享/独立进度、库片源矩阵、关系约束及全备份恢复/拒绝旧回执），FullBackup 17/17、SchemaAdoption 8/8、PluginHost/API 13/13，共 41/41，0 失败、0 跳过。PostgreSQL 迁移及快照已审核，使用精确提交 99574d1 的 Git archive（SHA256 2C3D0914DD1F019464A0511298A328807BF424C7738D6D045432D486CB4B5C88）在独立 Linux 云工作区验证：官方 SDK 10.0.405 SHA512 与发布元数据一致，PostgreSQL 17.12 Debian 签名索引及两个 deb 摘要复核通过；Linux Release 0 错误、26 既有警告，真实 PostgreSQL ResourceWorkGraphTests 3/3、配置 PG 的 SchemaAdoptionTests 8/8，0 失败 / 0 跳过。全部仅使用新建临时数据库、127.0.0.1:55438，验证后快速关停并确认端口关闭，未访问真实数据库。Windows 41 + Linux/PG 配置 11 = 52 项通过。

## 第四批 · 2A-2a 管理台人工资源关联（实验门默认关闭）

- 在原作品管理页 /@manage/media-items 操作列新增链接图标，进入基于现有 Vue UI 的紧凑关系对话框（中文、英文），展示真实主管归属、已明确选入的库/片源、现有文件记录、独立或同版播放单元；正式默认仅可查看。当前关系与实际用户播放权限分开标示，隐藏文件不显示，受保护或附加只读作品不给出原文件列表。
- 管理员 GET /api/media/manage/works/{id}/resource-graph 返回当前影子关系、实际旧库和当前主管库、启用/阻断原因；新增同组 POST /association/preview、POST /association/confirm，不替换既有入库 HTTP 路由。影子写门通过内置 DI 默认 false；仅隔离测试显式替换且真实 loopback、有效同 JWT 会话才能进入，公开配置不能开启。禁止使用附加源、受保护库（含分级草案）、隐藏源、冲突根、无效或改变的挂载。
- 预览只接受当前作品内明确选择的旧 FileId 和可选已有 UnitId；服务器独立读取当前 Local NTFS 文件及最深挂载身份和根租约，保存有界五分钟预览，提交再次比较原生文件版本、根/挂载摘要和旧 Item/File 与主管/单元修订。Windows 读共享句柄持有到影子事务完成，写入仅新关系及回执，零 physical write。任何原生版本/别名/作用域无法证实的来源拒绝。确认保存当时实际观察版本摘要，仅作为后续人工复核证据，不当作可跨改名重用的原生稳定 ID；物理路径和令牌原文不入库。
- 确认回执绑定原 PreviewId、RequestId、账户、同认证令牌摘要、动作和作品；相同原请求可恢复。确认不明时只允许重试原请求，页面锁关闭和其他操作。若保护边界变化，旧回执不公开详情，保留供后续人工核对。旧文件进度只按 2A-1 的规则复制到新独立单元影子值、仍不迁移任何用户入口/状态。
- 下一批仍需跨库收录的受控预览/确认（每一源再次核验已保存的原生观察摘要、目标库权威范围与来源 ACL 设计）、主管库转交及真正的刮削/目录同步；所有真实播放、图片、兼容客户端和资源创建/移动仍使用旧权限路径。当前不是生产启用或自动迁移，Linux 和其他不具有当前 NTFS 证明的名称空间仅只读。

实际 Windows Release 编译 0 错误；真实随机 Kestrel 管理 API / Edge opt-in 3/3，原资源图和备份3/3；完整前端102文件696/696、TypeScript与生产构建通过。最终真实 Edge 1440/390宽窄及双主题27/27，包括管理员实际页面、初始预览、真实服务确认但浏览器主动丢响应、同原请求重放、隐藏文件未出现、无JS错误、稳定后的不透明对话框无横向滚动；7张合成界面截图。正式默认关门、匿名401、异JWT/同名同大小同mtime替换及受保护后旧回执均拒绝；旧进度保持且持久确认摘要为64位十六进制。

## 第五批 · 2A-2b 明确跨库收录（影子关系）

- 作品关系对话框新增「收录到其他库」独立确认窗口。先选目标库，再明确选择仅作品资料（零片源）或选择已人工关联的具体片源（最多16，不预选）；预览显示原主管库、目标库公私属性和实际选择，确认后只更新影子收录矩阵。状态重新读取实际库名、选入片源数及阻断原因，显示为计划关系而非播放权限。
- 新增同一实验组 GET /membership-targets、POST /memberships/preview、POST /memberships/confirm。仅隔离注入写门且同 loopback JWT，结合主管归属修订、源/目标根租约、Local 挂载配置与运行摘要。每个已选源的当前 NTFS 原生观察版本再次与初次确认不可擦除回执里的摘要逐一比对；尚未关联、缺证据、同名同大小同时间被替换、隐藏/保护来源均拒绝。持 Windows 只读共享句柄到新关系事务完成，零 file I/O 写入。
- 目标库受保护/根不可核验、私有源到公开目标、已经收录等请求阻断；确认后若现有库边界变化，状态隐藏原计划片源详情、旧回执要求人工复核。回执采用原 PreviewId + RequestId + JWT 摘要，原请求可重放，未知结果只复用原请求；原主管、旧 Item/File ID、收藏、原用户播放状态与文件内容不改变。
- 当前未提供已收录库移出/范围修改、主管库转交、实际刮削与同步归属迁移、正式跨库播放 ACL 和资源库文件选择入口；所有普通浏览及用户历史继续运行旧模型。公开配置仍不能打开实验写门。无真实网盘或外部刮削调用。

Windows Release 0 错误；真实管理员随机 Kestrel / Edge 组3/3、资源图及恢复3/3，完整前端103文件698/698、类型检查及生产构建通过。最终实际 Edge 42/42（四组双主题宽窄原关联、实收录目标/明确片源、两种真实确认响应丢失后原ID重放、移动端双主题零片源预览取消且无新收录、无横向溢出），12张合成截图。私有到公开的后续可见性变化隐藏旧计划片源矩阵且阻断旧回执详情，主管与既有播放记录仍不改。

## 第六批 · 2A-2c1 明确范围调整、逻辑移出及重新收录

- 原跨库确认 API 新增明确 action（include、replace_sources、remove），原 include 兼容；重新收录沿历史 excluded 关系。不同动作的 preview、requestId 与 JWT 回执不可互换。作用域调整要求目标库现时根证明、明确选定片源再次核验原生观察证据，精确核验旧收录修订与各源状态/修订；相同范围拒绝。只有目标库计划矩阵变更，其他库、主管、旧文件/资源/单元均不变。
- 非主管库移出为逻辑 excluded，保留同一收录及片源关系行/修订并记录不可擦除回执；目标库暂时不可用也可撤销其计划关系，操作不访问或修改目标物理路径。主库直接移出拒绝，必须先按独立主管转交流程核验。重新收录必须重新选目标与范围，已改变或未核验的资源不会凭旧路径自动恢复；旧 excluded 关系不返回计划片源。
- 作品关系窗口提供非主管收录库的调整/移出图标，历史状态明确显示；移出预览显示影响片源数、保留资源及历史警告，确认响应未知时只按原动作和请求重试。私有/受保护变化的目标仍拒绝新增权限，已有计划被阻断时仅允许逻辑撤回。
- 无真实文件删除、移动、刮削调度或用户状态迁移。正式写门仍关闭。主管转交与正式刮削/同步消费者分离，见下一批。

最终 Windows 编译0错误，真实管理员 Kestrel / Edge opt-in 组3/3、原资源图及备份3/3、完整前端103文件701/701、类型/生产构建通过。真实 Edge 49/49（含实际范围修改、目标库不可用时逻辑移出、同动作未知回执重试、保留同一资源ID及重新收录），16张合成截图。实际 API 确认两用户独立文件进度8/3、原收藏/评分、音轨/字幕偏好及两次旧播放会话均保留，主管/其他库关系不变。

## 补充批次 · 2A-2c2 影子主管库显式转交与回退（隔离验收）

- 独立管理员 POST /api/media/manage/works/{id}/resource-graph/ownership/transfer/preview 和 /confirm。只允许当前已纳入的另一库，准确核对原主管库、目标库、原正式库、影子所有权修订、两侧成员及片源状态/修订、根身份/配置/挂载作用域、权限与保护状态。五分钟预览绑定同实际管理员 JWT 和精确请求，确认前重复取证；同原请求可恢复回执，过期、版本变化、未纳入的目标、不同会话拒绝。
- 确认仅修改 MediaWorkOwnership.PrimaryLibraryId 与 Revision、追加不可变回执。旧 MediaItem.LibraryId、MediaFile、资源UUID、两侧成员及片源、原收藏/评分、两个用户续播及历史会话均不变；没有调用文件写入或正式刮削、同步消费者。影子主管库与正式主管库不一致时禁止关联/纳入等其他影子写入，只允许显式回到原正式主管库；禁止继续转交第三库。现有正式消费者仍以旧库为权威，不自动切换。
- 真实资源图管理页独立转交对话，明确区分影子/正式主管库、预览原与目标、影响范围，未知确认只允许原请求重试。390px两主题预览取消不写入、无横向溢出。正式功能开关仍为默认 false，必须隔离 DI、loopback、真实管理员及 Windows 才能操作；未迁移现有产品用户入口或真实资源。
- 实际 Windows Release 0 错误；Kestrel 管理 API 4/4（含真实 Edge）、旧图/恢复3/3，前端103文件701/701、类型/构建通过。Edge 58/58、21张合成截图：实际原主管库转交、丢失确认响应后原请求精确回执、冻结、人工转回、两主题390px预览取消；实证原资源ID和用户进度保留。仅当前 Windows/SQLite 隔离主机验证实际管理入口，2A-1 的 PostgreSQL 迁移验收不冒充本批 PG 管理 API 实测。
- 下一步：2B 插件契约、实际能力/运行状态、宿主调度安全停用；主管库真正接管刮削与同步须另有消费者迁移准入（全消费路径清点、已有任务冻结/排空、按影子版本双读对照、原任务及元数据不丢、可审计切换/回滚、授权与真实隔离验收）。未通过前不改正式链路、不开放门。

## 补充批次 · 2B-1 SDK 宿主调度健康、真实能力和安全停用

- 不变更 SDK 1.0.0 外部接口或实际存储/刮削消费者。宿主对已加载的 storage / scraper 提供器统一做持久状态准入；读取与准入计数在插件独立锁中完成。管理员确认停用后立即阻止新调用，已持有提供器、刮削接口、挂载会话也不能再调用列表、查询、范围读或可选写/移动接口。被阻止调用返回不可自动重试的 TemporarilyUnavailable，不得当作资源确实不存在。外部插件只是 CLR 进程内代码，未宣称 OS 沙箱或能终止恶意背景线程。
- 已接收的调用和已打开的只读流可以自然完成；不强制打断，不热强卸载。显式重新启用只记录下次启动状态，旧进程闩锁及旧引用不能复活；运行中的程序集不得卸载，须先停用并重启。旧业务、配置、作品与资源关系没有被移除。宿主实例设置以只读独立快照提供。真实可选接口按底层会话能力保留，不将只读插件伪装成可写/移动。
- 管理状态区分已实现、仅声明、当前可调度和已阻止；单进程工作计数仅含已经接收的 SDK 调用（进行中、完成、异常），不是外部服务连通性探针、既有流计数或正式业务消费指标。管理页面同时展示旧加载版本与重启待生效，不误导为已经重新启用；浅/深主题使用共享次级文本色，390px不横向溢出。
- Windows 最终 Release 0 错误；宿主13/13（真实独立预装示例 DLL、同名提供器隔离旧回归、停用旧引用、合成内存写/移动未进入底层、已接受任务/流自然完成、另一插件不受影响、重启恢复、损坏状态拒绝）；管理 API1/1（opt-in 实际随机 loopback Kestrel + Edge）；前端103文件701/701，类型/构建通过；Edge22/22、5张合成截图，验证真状态、真实重新启用仍等待重启、独立插件可调度、四组次级文本实际 WCAG 对比度≥4.5、无横向溢出及 JS 错误。此批是独立 Windows 宿主实测，不冒充重新发布所有 RID / Desktop 或远程提供器。
- 仍未完成：现有 MountService/真实刮削消费者的适配与迁移、字幕/下载/预览/通知/自动化独立 SDK 契约和发布、外部来源网络准入、真实用户业务数据迁移。主管库消费者真正接管仍须 2A-2c2 的独立准入与回退证明；不把本批运行计数或管理展示当作实际刮削能力。

## 补充批次 · 3A 三来源真实候选预览与逐项只读复核（隔离）

- 复用现有管理入库工作台，默认状态查询隐藏实验入口；在隔离允许时可切换「只读入库候选」和原正式入库，不新建页面、既有资源库传入路径保留。一个工作台统一手动VFS路径（可包含受控目录）、当前主根扫描预览和服务器已完成下载三来源。下载只选指定目标媒体库完成记录及实际存在的目录，返回安全目录/完成时间/是否曾入库，不接受客户端伪造URL、状态、物理路径或执行工具。
- /api/media/manage/resource-intake/status、/libraries/{id}/completed-downloads、/preview、/review 均为独立管理员实验路径，正式 ResourceGraphRuntime 仍默认 false；只有隔离配置、loopback及Windows允许。扫描预览复用既有分页 WalkAsync，不调用 PersistAsync 或一般扫描任务；保守限 20秒、2000遍历项、32层、最多100真实视频候选，人工每次最多16项。当前仅固定本地 NTFS；大库需后续分页/候选流水线，非本地驱动和正式调度未开放。
- 当前根、过滤设置、根/挂载身份与修订、旧索引范围、来源目录、Meta保护、实际NTFS文件版本重复核验。匹配旧资源/旧索引仅表示路径待核对，不能据此自动声明同一资源；隐藏、附加根、无法证明和越根项不得成为候选。既有原生单硬链接策略拒绝 NumberOfLinks!=1，真实两个硬链接均归为不可用，零可选；任何候选身份不确定不授权。预览五分钟同 JWT/管理员、随机候选ID；人工逐项选择后重复当前实证，旧/伪造/交换目录、替换文件、变更下载记录拒绝。读结果不是落库凭证，不新建 ResourceDiscoveryCandidate/ResourceCatalogEntry/MediaItem/MediaFile/回执，也不移动/复制/删除、修改旧记录或创建 ACL、播放授权。候选遍历不是覆盖/丢失证明，不对外部障碍或敌对文件系统竞态作无条件安全声明。
- 当前没有定时扫描回调或下载工具接入（schedulerHook=false、downloadHook=false）。完成下载记录是服务端已有状态的只读候选来源，不证明新的下载提交或内容入库。正式用户播放/刮削/同步消费者独立迁移和 3B 耐久候选队列、候选逐项确认、稳定资源身份及 ACL 准入未完成。
- 实测 Windows Release 0 错误；完整真实管理 API 6/6（含两组真实 Edge）；原 MediaBridge API 3/3、资源图/恢复3/3；Web 103文件702/702、类型/构建通过，原不相关任务中心异步确认测试首次并发未通过，独立复测3/3和低并行全量702/702通过，无修改该任务代码。新 Edge 27/27（6图：三来源实观和逐项复核、桌面双列、390px双主题、原正式入库恢复）；旧资源图Edge58/58（21图）。测试确认0新增候选/目录/回执/正式扫描日志、原资源UUID和原Item/File、两用户历史和收藏保留；同名同大小同mtime替换、硬链接、非完成/已变更下载、受保护Meta、跨源、越根和不同JWT均拒绝。仅合成资源和随机隔离本地 API，未使用真实媒体、下载工具、正式数据库或外部服务。

## 2027-01-01 · 3B-1 持久候选待确认队列（隔离、未放开正式入口）

- 3A 三入口仍共用只读观察计划。新增显式保存待确认队列（/libraries/{id}/queue/enqueue）和游标分页列表（/queue）；以同一库 + 存储配置身份 + 当前路径摘要去重，不当作稳定资源身份；新观察或来源范围证据改变需原用户重新明确选择，并提升候选修订。已处理记录不能由扫描重新激活。每次确认保留原 PreviewId + RequestId + 同JWT/管理员摘要的不可变回执；准确重放原结果，不自动绑定作品或片源。
- 队列写在可串行化事务内，持有当前NTFS只读句柄重新核实原生完整观察证据，禁止链接/越权/受保护库。查询仅返回当前重新验证通过的路径；删除、同大小替换、Meta或根范围变更后旧候选路径不再返回。候选、资源、ACL和授权票据相互独立；不复制、移动、删真实文件，不新增正式作品或进度。
- SQLite/PostgreSQL各自加法迁移仅增加一张候选队列表及索引；完整备份纳入候选表和恢复防回退护栏，拒绝丢失或改变当前候选记录的旧备份。已有库和资源历史不变。标准导入入口、旧服务能力缺失时只读模式兼容。
- Windows Release 0错误；真实Kestrel/NTFS持久队列1/1，资源图/含新增备份回退3/3，管理路由4/4（179/181），真实 Edge 35/35、10截图（桌面和390px双主题、明确选择、相同路径去重、三来源仍可读取复核且无权限、原入口保留）。Web 103文件702/702，类型和生产构建通过；真实 Linux 官方 SDK10.0.405 精确源码 Release 26 个既有警告/0错误；Debian PG17.12（官方签名及软件包SHA256核验）全新独立合成库，资源图含候选备份回退3/3、保护迁移升级2/2，5/5、0失败/跳过；随机资源图schema清理为0、pg_ctl停止成功且55438端口关闭。NTFS API仍仅在Windows实测。第二次真实Edge发现候选列表/预览锁争用，已禁止并行操作且最末次通过。以上不代表正式切换。
- 下一批：持久候选单项归属确认（新作品/现有作品、明确版本集数与拒绝原因），定时/下载发现回调、稳定资源移动连续性、真实 ACL/共享进度消费者和主管库同步工作流；不能视为已经完成。
## 2027-01-01 · 3B-2 持久候选人工归属、版本与拒绝（隔离）

- 管理端新增候选 /queue/{queueId}/targets、/queue/decision/preview、/queue/decision/confirm；仅隔离Windows+loopback管理员JWT启用。可选择新作品（真实当前目录未被占用）、已有主管库作品、已有明确播放单元、另建版本/季集/分段、核验已经关联的片源或明确原因拒绝。禁止把近似名称和相同路径当作自动归属。旧服务能力缺失保持普通导入和只读发现。当前一目录一作品的旧约束仍有效，不能为无文件作品伪造路径；主管库无源作品与独立资料后续另行实现。
- 精确预览绑定候选修订、当前NTFS版本/路径、范围、JWT、作品/主管库修订、所选单元；确认前在真实句柄下重核。新作品/文件与ResourceId、版本单元、主管/收录、候选状态和不可变回执在同一可串行化事务中；已关联的旧FileId保持，旧进度仅按既有一对一逻辑映射，选择已有单元时拒绝有冲突的旧进度。不同集、版本不自动合并；相同语义单元必须明确选择。拒绝不创建资源、文件或进度。已确认和未知回包都仅原请求精确重放；新入库后只在隔离测试环境产生旧索引作品，未启用正式。这不是新的播放授权或公共ACL迁移。
- 实际Windows Kestrel/NTFS决策1/1（新作品、相同单元多片源、旧文件/进度映射、已关联核验、拒绝、不同JWT拒绝、精确重放、TV季集独立和重复语义拒绝）；原有资源图管理组9/9（含opt-in入口，不含此次单独Edge计数）、基础资源图3/3、额外SQLite加入外层事务回滚/提交1/1、精确管理路由4/4（182/184）。真实Edge四尺寸主题20/20、4张截图，四个独立合成实际创建的作品及原用户状态不变，无横向溢出、JS错误。TypeScript/生产构建通过；全前端初轮高并发700/702，两个未改动模块超时/异步时序用例独立10/10，低并发全量103文件702/702通过；精确源码 182f95b 的 Linux/PostgreSQL17.12 独立真实库新增事务回滚1/1（全 ResourceWorkGraphTests 4/4），0失败、0残留QA schema，55494端口关闭。
- 剩余：可信ResourceId连续性、实际资源操作跟踪、定时/下载候选队列、全量历史回填并核对旧ID/进度；ACL多入口和主管库独立数据/任务已按不同工作分支并行推进，不能视为正式切换。
## 2027-01-01 · 3C-1 可信原生资源身份和外部同目录重命名复绑（隔离）

- 新人工归属或原旧索引关联时，NTFS固定本地、独立句柄观察所得的存储/卷/文件ID摘要纳入既有 ResourceNativeIdentity 表；已知同一物理对象不能经新路径重复注册资源UUID。当前512MiB、20秒有界完整SHA256封印；超预算仍可登记原生对象，但没有内容连续性封印不得做外部路径重绑。原对象ID/路径/大小/mtime/强ETag均不能单独视作完整内容证据。旧版资源须仍有实际原片源和原始版本回执才允许人工封印，旧路径已失而没有封印不能自动恢复。
- 四个隔离管理API：/works/{id}/resource-graph/identity/seal/{preview,confirm}、/identity/rebind/{preview,confirm}。明示确切新路径，核对原路径真实不存在而父目录仍可验证、同目录/同存储配置、相同NTFS文件对象及完整内容、主管库/ACL边界、原文件/资源/关系修订及同JWT；事务内保持读取句柄，更新旧ResourceId/FileId的路径和修订、保留UnitId、原用户状态、挂接关系，写不可变位置历史和确认回执；应用不物理重命名、不移动真实文件或授予额外播放权限。外部相同字节复制、同对象改内容、旧路径重现、旧账户范围和不可信对象均不自动继承。最新有效路径回执供后续收录/ACL消费者重新核验；完整备份追加原生身份不可逆防回退。
- 管理UI新增资源身份与重绑入口、明确封印/重绑预览、准确回执重试。Windows Release 0错误；真实Kestrel/NTFS 2/2（同ID重绑、不同对象复制拒绝、同对象内容改动拒绝、已有历史图的明示封印后复绑）；其中首次 SQLite DateTimeOffset ORDER BY不支持、旧路径误要求存在已修正并复验通过。真实 Edge 21/21、4截图（桌面及390px双主题、实际同ID重绑、丢失确认回包后严格重放、无横向溢出或JS错误）。原管理UI组件8/8，TypeScript/生产构建通过；最终资源图管理12/12、基础图/备份4/4、精确路由4/4（186/188），0失败。无新DB迁移、沿用既有身份表。正式入口仍关闭。
- 下一段：整目录完整原生证据批次复绑；站内实际移动/跨挂载任务需真实操作前后证据，不能凭同名同大小或路径猜测；扫描和下载候选回调、旧资源批次回填。远程Ali官方原生ID已具可信账户/drive对象契约但暂无版本，S3强ETag不是稳定对象ID，合并后仅在有完整内容或真实操作前后证据时扩展重绑；不自动授予访问。主管库和ACL独立分支仍在实施。
## 2027-01-01 · 3C-2 整目录外部移动原资源身份复绑（隔离）

- /works/{id}/resource-graph/identity/directory-rebind/{preview,confirm} 为明确整目录重新绑定命令：原作品路径须真实缺失、旧父目录和当前新目录均可核验、同主管库和存储范围、没有嵌套保留根、目标目录无其他作品占用；全部当前旧FileId必须完整映射原相对路径、已关联同一原生对象和完整内容封印，任何隐藏/缺证/新对象/替换/部分目录移动/碰撞都拒绝整批。当前安全边界16片源及总512MiB，超预算不自动降级为弱证据。
- 所有新片源句柄持续保持，确认时再次验证同JWT、主管库/作品/文件/资源/关联修订和整批原生证据；同一事务更新真实作品目录路径及所有旧FileId/ResourceId路径和修订，保持UnitId、收录范围、旧进度/收藏不变。每项不可变位置历史共用同一原请求且独立证据，原回执精确重放；新收录/ACL消费者读到最新路径证据。非整目录的单文件在原作品目录范围内移动也可走同资源ID核验，不移动源文件。站内/跨挂载实际写操作仍须独立持久预备、已执行结果及不自动重试证据。
- Windows Release 0错误；真实Kestrel/NTFS 1/1（先移单文件拒绝、整目录移动预览、其中一个内容改动拒绝且所有旧路径未写、重新验证后2文件原子复绑、原FileId/ResourceId/UnitId/19秒旧进度不变，收录预览成功、原请求重放）。实际Edge 20/20、4截图，四个目录八个真实片源，全批数据库结果原ID与位置历史核对，双主题桌面和390px无溢出/JS错误。首次Edge脚本用桌面表格定位移动端卡片未通过，改正确移动组件定位后同构建最终通过。TypeScript和Web生产构建通过，无新迁移，正式开关关闭。
- 下一段：统一定时/手动扫描与已核验完成下载候选回调，明确系统发现与管理员确认分离，旧资源回填；跨挂载或无稳定对象的文件操作不得以弱证据冒充连续性。
## 2027-01-01 · 综合恢复批次：资源目录身份、实际主管刮削与插件下载

- 综合本地 commit d401b70 保留整目录移动3C-2及主管库十条管理路由，修复原主元数据路径未参与旧别名断言。精确管理路由198（含可选 Jellyfin 配对2则200），全部管理员门禁/旧别名 4/4、资源图管理14/14，合计18/18；Release 0错误。原业务权限与实验开关不变。
- 可信官方 SDK 生产 DI 已接入主管元数据消费者（88ea500、f28e625），仅当前主管库策略授权的 tmdb / code 允许通过官方宿主调用；无 resolver、源停用/未配置、指纹/权限改变即拒绝，无回退旧路径。每次确认都重新核对完整元数据和稳定图像描述、以新 scope 票据取艺术资源，既有设置和凭据不迁出 provider。真实 TMDB/Code 的合成 HTTP、临时 SQLite 与实际 Kestrel API 1/1；原手工字段保留，原片源0增；官方适配17/17。
- 合入主管分支 abc55fd（综合28594aa），十项组合 Windows API 通过（PrimaryMetadataApiTests 9/9 + actual OfficialPrimaryMetadataResolverTests 1/1；未启用浏览器 opt-in；Release 0错误/28警告）。独立 abc55fd 的真实 Linux SDK10.0.405 + PostgreSQL17.12 临时库验收 9/9（真实PG迁移/修订1、同合同SQLite1、其余7合成；0失败/跳过），Release 0错误/26警告，归档SHA256 8827eb78a566c3000dd63313c74ace4c40540e40d6a91b4dcc38bf971cdd4bc8、PG临时端口55453停止/连接拒绝。该证据不包含Edge；主管界面最新独立实际Edge在确认弹窗 footer 遮住 Apply candidate 时未通过（证据 openlist-primary-metadata-edge-N8EBSH/preview.png），真实UI须继续整改，不能宣称已全部验收。
- 实际 Edge 插件管理28/28（1440/390深浅；11可信内置桥、停用立即封锁/等待重启、其他能力保持、清楚作用域、无横向溢出及JS错误），测试程序相对dist造成的HTTP404已经明确修正为相邻独立构建绝对路径（0e4d541），再次执行实际 Kestrel 测试1/1。综合当时Web全量105文件706/706、类型与生产构建通过。
- 原下载消费者 WIP 在独立分支完整完成后合入综合6af6d84（独立0309e89）。新插件实际下载仅显式选择，凭据/原始链接加密、同操作键持久任务/回包丢失查询、独立暂存校验完整长度与SHA256、候选回执只读。任务中心显示候选摘要、明确无自动入库，错误/更换账号或任务/迟到回执不泄露旧证据。独立 Windows Release 0错、实际API3/3、局部前端7/7、TypeScript/production build、真实 Edge20/20（1440/390浅深、四图、无链接/溢出/JS错误）。参见 [插件下载消费者实施记录](./plugin-download-consumer-implementation.md)；综合构建及全量回归继续，不将暂存当作已落地/已收录。
- 仍未完成：主管实际Edge遮挡修复与同截图回归、资源扫描/完成下载的候选回调与旧ID持续回填、授权消费者/恢复约束及跨库回归、插件通知与自动化实际业务接缝、插件暂存候选向资源队列的明确授权落地、最终完整双库迁移/备份恢复/发布包实证。所有正式服务、真实数据、供应商账号和插件生产开关均未改变；本批只本地独立提交，没有主分支、远端、版本或部署变更。
## 2027-01-01 · 3C-3 统一后台候选和旧资源分批补录（隔离）

- `ResourceGraphRuntime.IsolatedEnabled` 与新增 `BackgroundDiscoveryEnabled` 同时显式启用、Windows NTFS 实际原生观察时，既有管理台扫描和定时扫描共用候选持久入口。默认均为 false；仅在隔离 DI 测试替换开启。候选扫描只写 `intake_queue / candidate_only` 日志、候选及独立系统回执（ActorId=0），不更新规范媒体文件/失联/库文件统计，不把候选覆盖当完整扫描。管理台中英提示“仅候选 · 待核对（未入库）”。
- 下载后台路径仅由原有 `MediaDownloadService.RefreshAsync` 的完成检查进入；再次读取已完成 transfer child、每个文件 Completed checkpoint、目标文件大小、当前真实目标许可和租约，所声明的授权与当前租约严格相符，拒绝状态标记伪造和同目录额外文件。不自动关联作品或回填下载已入库、播放权限。定时、手动发现和下载共用候选 upsert/幂等逻辑，已处理记录不重开，当前版本不同必须重观察，候选/回执上限保留全备恢复边界。系统回执不是管理员 JWT 预览确认，不可重放成管理员命令。
- 旧资源 `legacy_backfill` 按既有 FileId keyset 每批最多16、可分页，排除抑制、附加只读、折叠、已挂接行；只允许能以现存 NTFS 证明精确旧文件路径、旧 FileId 的条目进入候选。工作台新来源及下一批操作，仍须管理员明确选中、入队、逐项挂接既有作品/单元或拒绝，保持原 FileId/用户状态，不凭路径制造原生连续性。未证实、同内容复制/弱证据、跨挂载实际重绑以及站内原生执行需要更强证据时仍关闭，不自动执行真实文件移动/授权。
- Windows Release 构建通过，初始真实 Kestrel/SQLite ResourceGraphManagementApiTests 16/16；新增旧资源分页/抑制/原 FileId/ItemId/原用户进度联合测试复验后，综合17用例中16通过，唯一失败为实际 Edge 测试宿主静态 SPA 路径未配置引起404，已补显式独立前端目录另行复跑。前端 TypeScript/生产构建通过。Linux PostgreSQL 后台 NTFS 原生执行未验（Linux明确关闭），不将模型回归视为真实原生写入成功；待独立 PostgreSQL 模型和备份守护复验及真实 Edge 最终报告。未使用真实媒体、正式5244、正式数据库；未推送、发布或启用正式门。
- 补充最终验收：显式把隔离 Kestrel 的 OpenList__DistDir 绑定本次构建后，先前 SPA 404 消除；实际 Edge 1/1、43 项断言全部通过、14 张实际截图（1440/390px × 深浅色，旧资源来源/原索引只读复核及原三来源流程）。整组真实 Windows Kestrel/SQLite API 原16项及该 Edge 各自完成，共17项通过，非单次同进程全绿；最后精确已提交代码重新 Release 编译成功，0错误26既有警告。真实 PostgreSQL NTFS 回调未执行，Linux 默认关闭；备份/模型复验交综合阶段。

## 2027-01-01 · 4A 隔离跨库 ACL 消费者与版本续播（实验，默认关闭）

- SQLite/PostgreSQL 双库新增显式用户×库×作品×单元×文件授权（撤销保留修订号）；无授权、祖先授权缺失、库范围不一致、已撤销、禁用、过期源证据或不受当前库/挂载所有权保护时不返回来源。原拥有库、来源路径及管理候选字段不通过作品详情泄露。只允许已显式确认的 NTFS 源，原未受图管理入口不变。
- 实际详情/清单、库范围、资源定位、图片原始字节、精确同名字幕（不允许目录兜底）、原始流、旧 Jellyfin 直接播放、继续观看/未看/收藏接入同一权限。图片和原始流持有源对象并重新检查；图源不使用无作用域遗留转码/修复/截图缓存。播放单元进度由修订号控制；同确认单元共享进度，文件音轨偏好独立，旧文件历史原值不改写。旧 Jellyfin 来自同账户/同令牌/同文件单元及库范围的服务端会话才可更新，过期修订返回 409。
- Windows SQLite 实际临时 Kestrel + Jellyfin 合成账户 1/1（含迁移实际运行、匿名/跨库拒绝、原始字节、字幕、图片、旧会话迟到拒绝）；生产前端构建成功；真实 Edge 24/24（1440/390px、浅/深色、8 截图，无横向溢出/运行错误）。未启用正式门禁、未使用真实媒体或正式数据库。PG migration 已生成，实际 PG 独立联验待补；完整备份撤销守卫、复杂公开发布/HLS 和其他受保护客户端不能据此视为已完成。

### 4A-2 完整备份的 ACL 撤销恢复守卫（续）

- 完整备份发现并导出授权实体；恢复事务内对每个现有授权/撤销键、允许状态、修订号、操作者和UTC时间核对。遗漏/改写/回退拒绝并回滚。恢复中所有允许项强制禁用并递增修订号，连空目标导入也不授予权限，只保留证据；重新授权须重新使用明确管理员流程。默认实验门依旧关闭。
- Windows SQLite 实际迁移与备份全组 18/18（含旧归档二次恢复拒绝、空目标导入不复活授权）；跨数据库复用用例 ResourceWorkGraphTests.Reader_Grant_Migration_And_Backup_Rejects_Revision_Rollback_And_Disables_Imported_Allow 支持真实 PostgreSQL 隔离 schema，实际 PG 结果由综合验收另记。

### 4A-3 双库独立证据与综合接收

- 独立 ACL 精确代码 446e2bb（归档 SHA256 5f119be06cc2ad9afee6004b59747a067e6fa6b3d97fe028f99210e70e613833）：Linux SDK10.0.405，真实 PostgreSQL17.12 的 ResourceWorkGraphTests 5/5 + 指定同 ACL 合同重复1/1，SQLite graph 5/5 及 FullBackup2/2，共13次/12独立合同，0失败/跳过；Release 0错误27警告，临时PG随机40857已停止并确认拒绝连接。此项不含真实 Windows NTFS/Edge，仅证明两个数据库和恢复语义。
- 综合 f569870/64aea49 合入后，保存两库合并模型、主管/ACL两套迁移和备份守卫；管理员授权入口增加显式站点 admin policy，仍需配置指定管理员及 loopback。Windows Release 0错误29警告，综合 ResourceGraphManagementApiTests18/18（不含浏览器 opt-in）、ResourceWorkGraphTests6/6、SchemaAdoptionTests8/8、FullBackupTests18/18。已通过主管源路径/大小/可用性与固定收录相符的新拒绝用例（ae0d799，PrimaryMetadataApiTests9/9）；确认 stale FileId 路径不再构成主管目录写权限。综合实际浏览器及全量补测继续。
- 综合第一次12组 Windows 回归中 110执行、109通过，唯一失败为新增 reader-grants 组根的路由库存尾斜杠未按真实 EndpointDataSource 记录。修正后精确200条管理路由（含可选配对时202）4/4通过；其余11组共106/106（资源/迁移/备份、SDK、原宿主、实际插件消费者、可信桥、官方驱动、主管API）。
- 前端首次106文件709/710，仅旧磁力链接自动选择回归失败：可选插件可用性查询阻塞 qBittorrent。改为旧工具先选择、插件可用性只在当前账户和同打开状态异步回填，默认不选插件。字幕插件额外绑定当次库范围，换库兑换409；前端换账号/库即清除，迟到响应不下载原账户候选。对应 TypeScript、下载/字幕组件12/12，实际 PluginConsumerApiTests3/3（含跨库兑换）和读者管理合同4/4通过，最终全量Web重跑及合成实际Edge继续。

## 2027-01-01 · 综合实测复核（前后端与真实浏览器）

- 综合 d507066：前端106文件712/712，TypeScript与生产构建成功。真实 Kestrel/Edge 跨库读端24/24、资源入库默认候选复核35/35（独立队列/分页模式43/43另计）、插件管理32/32（含明确停用/重启前拒绝等4项；先前28为未计全部生命周期断言）、插件下载候选20/20。对应资源图管理API18/18、插件管理1/1、插件消费者3/3，全部在同一综合源码及隔离静态构建实际运行。未启用其他 Edge opt-in 的方法不计实际浏览器断言。
- 主管弹窗独立修复8d2e587，合成实际 Edge 21/21、8截图（1440/390浅深色，独立可滚动body和固定footer）。合入综合35d70dc 后再建 TypeScript/production build及 Windows Release 0错误29警告，PrimaryMetadataApiTests 9/9（此轮包含真实Edge），Edge 21/21：实际点击390暗色应用并保留人工标题，四尺寸无运行错误/横向溢出，原 footer 遮挡已关闭。证据目录 openlist-primary-metadata-edge-MptpWc。本次调整只涉及前端样式/验收脚本，后端模型与 d507066 一致；前轮全量Web712/712和最新独立实际页面复验需区分。
- 保留所有新业务启用门禁默认关闭。资源图模型、真实Windows NTFS证据、主管官方SDK、条件同步约束、现有三入口候选与插件暂存候选的实际测试均不能代替正式数据迁移。已完成管理读者授权API，但仍缺完整管理配置界面；通知/自动化实际业务接缝与插件暂存候选明确授权落地仍需补齐。主机插件包/密钥设置/journal/暂存文件夹的独立完整备份与跨机器恢复尚无统一导出验收；DB完整备份守卫不等于包含这些主机文件。复杂发布/HLS、跨挂载真实连续性、非S3条件写、真实供应商和正式发布包最终实证尚有明确限制。当前没有正式开关/实际数据/远端/版本变更。

- 综合后端精确 d507066 云端真实验收：归档 SHA256 c5941e62768873eaad47ae7afa08351a7691c07002a1240bdd2fa7507ca8eaa8，Linux SDK10.0.405 Release 0错误29警告，实际 PostgreSQL17.12 9次、SQLite/合成39次，共48/48（42不同 provider 合同，0失败/跳过），临时PG端口55101已停止并确认拒绝连接。后续35d70dc仅纯前端主管弹窗修复/脚本与文档，61dc6d4仅实施记录，二者不改变此次验收的后端。无正式数据库、真实供应商或部署。
### 4A-3 跨库 ACL 管理端（实验，正式默认关闭）

- 资源图管理面板提供库、账号、作品、播放单元、片源四级显式授权及保留修订的撤销列表；默认无选中账号/范围，不给匿名或下级自动扩授。每次写入复核具体范围并人工确认，使用服务端 expectedRevision 和唯一 RequestId；未知响应锁定当前及父对话框、仅允许精确重放，账号/token 变化丢弃旧选择、请求及迟到结果。
- 管理列表复用消费者 ACL 导致未获读权的管理员无法直接看到图作品；新增独立、同 runtime/admin/回环/JWT 门禁的 GET /api/media/manage/resource-graph/reader-grants/works（100条键集分页，仅已确认、未归档、未受发布保护的作品 ID/标题，不带路径、片源、账号，不授任何消费者权限）。成功读取指定库的授权后才读取管理账号；正式默认关闭时隐藏入口且不查询账号。
- Windows 合成账户真实 Kestrel 1/1，管理员仍无消费者读权；真实 Edge 28/28（1440与390、浅/深色，6截图），四个独立授权实际入库、片源真实响应丢失后同 RequestId/修订重放、撤销留 rev2 且其它范围不变、窄屏独立正文滚动及操作栏无重叠。前端组件四组18/18，TypeScript/生产构建通过；管理员路由库存组4/4、默认关闭单测1/1。未触正式5244、真实媒体数据库、远程或生产门禁。

### 2027-01-01 · 插件已人工确认的通知 / 自动化订阅者安全重试（隔离、默认关闭）

- 管理后台任务中心原完成事件的预览与手工确认继续使用同一 `TaskId`、完成摘要、候选清单摘要、确切订阅者插件/版本/实例/配置修订。若管理员显式配置重试权限，预览附带不可替换的 `RetryPolicyEpoch`，界面明确披露从首次确认起最多三次尝试、15 分钟限制；未启用则不附带。篡改策略版本、旧任务 ID、未完成或非同 owner 任务不产生真实调用。原审核再次确认仅核对已有 durable journal 回执：无原始尝试不发起新请求，`Unknown`/已完成/撤销/耗尽不重试。
- `OpenList:Plugins:Consumers:Retry` 的 `Enabled`、`Notification`、`Event` 均默认 false；还须配置明确正数 `OwnerId` 和非空 GUID `PolicyEpoch`，以及原有 Notification/Event provider 与实例配置已启用。首次实际人工确认且 journal 回执确证通知 `DefinitelyNotDelivered` 或无副作用的事件建议计算 `RetryLater` 时，才写入独立的不可续期权限记录；后开门不能补授权。管理政策变更或停用时必须轮换 `PolicyEpoch`，不得停用后复用旧 epoch；已观察到的撤销以不可逆标记保留，过期不会复活。
- 后台有限分页每次 20 个任务，沿用 `EventCapture:PollSeconds`（5–300 秒，默认 60）；在备份恢复维护门的读租约内，对当前完整任务/owner、候选摘要、原审核与授权、版本、设置修订、owner身份戳和宿主持久生命周期记录重新校验。执行前再次核对；journal 在文件锁内原子承接已存在、到期应重试且可证明未送达的原记录，不能自动形成首次尝试，并发也不会重复起新调用。通知频率限制及最多3次总尝试仍生效；每次调用10秒上限，取消、未知或异常保持保守拒绝，不自动复活；仅执行原已确认脱敏通知或纯事件建议计算，不执行任何建议动作，不接控制权限/文件/真实媒体写入。
- Windows Release 构建 0 错误（既有警告）；SDK 实际离线合成程序集 13/13；真实 loopback Kestrel PluginConsumerApiTests 5/5（含合成下载、预览/字幕、手工通知/事件、已确认安全重试、未确认/未知/初始默认关闭/观察到撤销，任务均维持成功且 MediaItem/MediaFile 零新增）。先前由于复核遗漏可选策略版本导致合法授权被保守拒绝，已修正并通过全类测试；最终专项另覆盖篡改 epoch 不派发。前端最终全量 110 文件/727 用例全部通过、0 失败，管理端组件 6/6，TypeScript/生产构建通过。曾有未改动 PreviewHost 共享控制用例因并行机器负载 5 秒超时；仅以测试命令限制 maxWorkers=4、testTimeout=15000 复跑通过，未改业务或项目默认测试配置。
- 边界：尚不称完整第三方真实通知渠道、通用工作流、所有控制面的持久撤销统一或跨设备故障排除已完成；正式配置无本例自动启用。普通进程重新构建 runtime 可读取同一 durable journal，SDK 验证新实例与并发领取；未做跨真实主机/整机崩溃重启及正式数据库/外部通知/媒体操作。配置在离线期间以相同 epoch 回滚或在两次轮询之间停用并复用原 epoch不可证明，必须按上述 epoch 轮换约束执行。已获准并开始的插件调用不能以撤销保证对任意第三方传输的物理中止，因此未知始终保持不重试。未推送、发布、替换正式 5244。

## 2027-01-01 综合阶段补充：管理端、插件消费者与隔离落地（源码 d46c18a）

本节刷新此前“待补”描述：ACL 管理入口、人工通知/自动化事件、受控完成事件捕获、安全重试、已核验下载落地授权与专用只读管理均已有独立实现和实测；**正式消费者、正式转存、自动入库、跨机恢复仍未开放**。独立全部提交已合并到当前综合候选（无推送/替换）：`b8ee11b` ACL、`b02f616/afd241d` 人工派发/内部事件捕获、`5ecb3bf` 目标授权、`c16d5ff` 备份只读审计、`da273ff` 原生原语、`d0ee77b` durable intent/outcome、`a49fd51` 专用隔离 pending、`cf9e083` 安全重试、`d46c18a` 只读管理状态。保留候选卡的三种独立板块与主管弹窗滚动；站点管理路由预期 205 个（可选协议配对另 2 个），所有相关实验门默认关闭。

- ACL 专用管理台能从未获得消费者权限的管理员页面定位作品并显式管理库/作品/单元/文件级授权，严格当前JWT、版本及撤销；综合真实 Edge 28/28（六图），各级业务权限不因管理能力而自动开启。
- 插件已验证完成下载候选支持人工预览/确认通知和自动化事件，提供内部 `DownloadCompleted` 待审核事件的分页、再次捕获幂等与安全重试；实际只选中人工确认的 provider/instance/policy，外部渠道默认关闭；只在明确未送达/已知可重试证据、原15分钟/3次、同原 ID/epoch及当前权限内允许同一绑定再试，Unknown/重复/已完成不重放，不触发现有真实通知或建议动作。详见 [业务派发实施记录](plugin-download-business-delivery.md) 与本文件上段安全重试记录。
- 已验证暂存文件的目标授权、耐久全局路径隔离、三键 intent、实际 NTFS 相对目录原子 no-replace 与 `.olpart`/完整 SHA、真实 VFS 同对象后置观察、专用人工两阶段审核仅隔离 pending、只读任务中心状态五批已完成。仅内部合成 fixture 可调用真实转存与候选审核；当前用户可见实验路由仅“授权不转存”及只读状态（均默认关闭）。普通资源候选/决策/旧扫描不会吞入隔离路径。失败竞态保持对方文件与自己的 `.olpart`，未知/崩溃不再执行；后置成功亦不创造普通队列、媒体、资源或播放授权。独立实际 Kestrel 6/6 加两组 Edge 21/24 与 SQLite 7/7，原生4/4+旧9/9；详见 [下载落地五批实施及验收](plugin-download-landing-authorization.md)。目前原 JWT/挂载 epoch 改变须保守重新复核，后续需真正的专用业务授权和入库事务、安全解除隔离、明确管理端写入口与恢复策略后才能开放正式消费。
- 主机插件备份提供只读脱敏元数据、完整摘要/清单及恢复防回退合同（独立 Windows 和Linux各5/5），不是可恢复备份，也不读取真实配置/凭据。详见 [主机备份审计合同](plugin-backup-audit-contract.md)。真实包目录、实例配置、密钥/journal、暂存文件跨机恢复及真实外部渠道、其他非原子远端写、受保护发布/设备HLS等仍缺独立生产安全证据；正式配置/数据、真实供应商、远程及版本均未触碰。
- 综合源码精确 `d46c18a1ea4b607a22e5c3378232944656bfbf3c`：Windows Release 0 错误/29 既有警告，基础 11 类 122/122（管理路由4、资源图7、官方驱动17、可信桥1、插件SDK13、备份审计5、原生落地4、旧NTFS rename9、schema8、完整备份18、扫描保护36）；前端111文件730/730、TypeScript和生产构建通过。Linux 独立精确归档 SHA256 `6ec7e62d2780fefad30b561117b2443596d69c59bd9aed63ebc6c9734ca69609`，86/86（80不同合同/provider，10次真实 PostgreSQL17.12：资源图7、schema2、主管1，另76次 SQLite/合成/loopback），0失败/跳过，Release 0错误29旧警告；临时PG49941已停止，复查connect_ex111。覆盖新增隔离pending数据库/不可逆收据及旧备份回退拒绝。Linux不宣称执行Windows原生/Edge合同。
- 待再补齐的直接关联边界：普通候选/扫描已验证不能消费路径 claim，但既有直接资源选择/重关联、旧图关联及附加根canonical投影尚需额外核查并测试，正式落地执行入口保持关闭，不将内部隔离pending等同于正式入库。- 同一精确d46源码 Windows 四类真实 Kestrel+Edge 39/39（落地6、插件消费者5、资源图19、主管9），加11类基础共161/161、0失败；真实浏览器126项断言按授权21、只读审核24、业务插件32、ACL28、主管21全部成功，截图分别 `openlist-plugin-landing-edge-fhXfgU`（5）、`openlist-plugin-landing-review-edge-WiKKhB`（4）、`openlist-plugin-download-edge-Vi6lIq`（4）、`openlist-reader-grants-ui-CLtsyx`（6）、`openlist-primary-metadata-edge-ksDkpi`（8），均为绝不访问正式服务/用户媒体的隔离临时测试。独立实际状态验证含原JWT logout、任务owner与即时ACL撤销；综合前端111文件730/730/生产构建全部成功。下一直接关联隔离与资源发现事件另行提供源代码批次及回归，不将其计入此d46验收。
### 2027-01-01 · 人工已确认的资源发现事件（隔离、默认关闭）

- 新增真实 `ResourceDiscovered` 待审核事件捕获，不把普通扫描或仅入队视为已确认资源。仅处理 `manual_selection` / `scan_preview` 中人工 create/attach 已提交且状态仍为 `admitted` 的候选，绑定原 `intake_decision` 与 `initial-observation/association` 两份数据库不可变回执、同 preview ID/actor/会话摘要、队列 ID/版本以及真实 Item/File/Resource/Unit ID。初始资源版本必须仍为 1，且原路径版本和完整 SHA256 均可重新验证；缺失、超出完整哈希边界、重绑定、替换、待决、拒绝、仅确认已存在（acknowledged）、来源未经确认均拒绝。
- `OpenList:Plugins:Consumers:ResourceAdmissionCapture:Enabled` 默认 false，还须指定正数 `OwnerId`，并且资源图和消费授权两个隔离 runtime 明确开启。原确认者当前账号/原 actor digest、已知撤销 token、所属库、作品、播放单元、文件四项明确 Allowed ACL 均重新核对（管理身份不代替读授权）。现有 admission receipt 未持久化四层 ACL 历史修订快照，因此保守要求当前四项初次有效 revision=1；曾撤回再恢复、或先修改ACL再入库的正常场景也暂不捕获，不能仅从当前 Allowed 推断原授权。后续必须扩展原审批证据后才可放宽这一限制。在 maintenance→root read→library lease 持有期间重复验证目标根/Mount配置和运行域、Meta/保护库、资源原生NTFS对象和内容；文件只读句柄保持到journal提交。每批20条，按队列主键keyset循环，20秒文件核验限时，轮询默认60秒、5至300秒边界。
- `ResourceDiscovered` 仅含稳定原回执派生的事件 ID、已确认资源 UUID、opaque work ID、原提交时间/版本；不含原标题、路径、文件名、账号、原始 JWT、内容或其他源数据。没有可证的直接父事件，因此记录 root correlation=EventId、CausationId=null，不从时间相近或假定下载关系拼接因果。重复捕获由既有 journal 相同 ID / digest 完全去重；目前事件只留存，不加入现有 DownloadCompleted 任务派发入口，不投递订阅者、不执行 action proposal、不给予任何文件/播放/管理授权。
- ACL 写入口按同样 maintenance→root read→library lease 顺序于原 SQL 事务前取得租约；同进程捕获持锁时并发变更返回冲突且不落回执，待捕获完成原请求可安全重试。已撤销后观察不新建事件；历史事件不可变保留，不是继续读取或自动行动的授权。真实测试在实际 journal 文件锁阻塞期间并发调用实际 ACL 撤销 HTTP，确认冲突、释放后单一事件及原撤销请求成功、再捕获仍一条，无投递操作。该同步机制是同服务进程保证；不声称跨进程/多实例分布式原子或实际第三方渠道撤销能力。原提交JWT的历史有效期/离线撤销记录并未持久委托，事件不携带任何有效会话或访问权，未来任何派发都必须另行当前授权及复核。
- Windows Release 0错误（最终17既有警告），真实回环Kestrel 两个新增专项 2/2：实际用户入队/确认、默认关闭/错误owner、源同大小同mtime替换、拒绝/待决、撤销文件授权及重新授权仍不补发旧事件、重复扫描与新runtime回读均验证；两项使用独立临时插件data目录与SQLite/VFS合成文件，不发真实请求。一次早期复跑因 TestWebAppFactory 默认共用临时父目录的插件journal读到之前测试事件而失败，已修正为每项独立插件数据/空预装目录且恢复环境变量，两专项通过。原SDK durable journal/因果/幂等13/13，原真实reader grant作用域1/1、人工候选入库/拒绝/回执1/1，合计旧回归15/15；未引入其他渠道、数据库迁移或UI改动。正式 runtime不开放、无自动action、无真实媒体/外部通知、未推送发版或替换5244。

## 2027-01-01 综合续批：直接入口隔离、资源事件、离线备份预检（代码精确基线 e4b7b73284d16c0d0a7627ea1d299182b3c32529）

- `fcb4729`（独立 `7e176ba`）补齐旧资源关联、目录选择/确认、重链、links/display、资源图状态/关联及附加根 pilot/canonical 的路径 claim 防绕过；显式已知路径返回隔离原因和零 size/stamp，普通目录发现/状态/links 不提供该记录；同一物理目录另一 Local 挂载路径也被隔离。正常兄弟文件仍按旧流程关联，旧历史记录/原文件字节保留，已隔离资源不进入普通队列/媒体/资源关联。独立真实 Windows Kestrel 7/7、Release 0 错误；详见 [候选转存授权实施记录](plugin-download-landing-authorization.md) 第六批。
- `71904c9`（独立 `2079579`）增加默认关闭的 `ResourceDiscovered` 内部 durable capture，独立真实 Kestrel 2/2；本段前一节保留实际 admission receipt、当前 owner/四级 ACL/资源原生证据、租约及故障拒绝验收。该服务仅写不执行事件，不外发，不让下载中间态形成已入库主体。
- `e4b7b73`（独立 `b074093`）增加离线 v1 狭义 ZIP 证据结构/完整性/外部历史锚预检；Windows、Linux 合成各 13/13。仅内存只读、不接 API/导入导出/数据库恢复，不写磁盘或读真实凭据。报告始终不可恢复、不可执行；现有 [审计合同](plugin-backup-audit-contract.md) 与 [离线证据预检合同](plugin-offline-backup-preflight-contract.md) 各自独立。

### 自动化 action proposal 的真实业务证据缺口（未开放）

当前 `DownloadCompleted` 实际业务事件的资源/work subject 为 null：成功并已核验的下载暂存/授权/`landed_verified_review_required`/专用 pending 不是 canonical admission，不可由文件名、暂存路径、预览声明或随机 ID 推断主体。`ResourceDiscovered` 已有真实资源 UUID 和 opaque work identity 的内部 capture，但旧人工 intake receipt 不保存确认时四级 reader ACL 的不可变 revision 证据。现实现仅允许当前四级显式 allowed、revision=1 的保守 capture，不构成曾经授权的历史证明或对外自动化委托；不能仅从当前 allowed/首次 grant 或未撤销推断原本获权。两类事件均**未开放真实 action proposal 自动执行**。后续需在合法专用或正常人工 admission 事务中持久绑定真实 work/item-resource-unit-file、actor/原会话摘要及 library/work/unit/file 四级 ACL revisions；在预览/执行前双重核验实际 event/receipt、同一授权和当前版本、当前 ACL/owner/Meta/mount/原生证据，绑定每一个具体订阅者及 pluginId+版本+instance+policy，逐订阅者人工确认且不可重放、未知状态保留，无订阅者授权时不派发、不补造主体。真实外部频道、实际文件入库/恢复、正式生产执行门均继续关闭。
### 精确综合验收（e4b7b73，代码未变）

- Linux .NET 10 Release 全量构建 0 错误、29 条既有警告；独立云端实际 94/94（0 失败/跳过），88 个不同 provider/合同，真实 PostgreSQL 17.12 运行 10（ResourceWorkGraph 7、SchemaAdoption 2、PrimaryMetadata 1），其余 SQLite/合成/loopback 84。相较 d46 的 86 次增加离线预检 8 次（此前独立的 13 次已包含既有 5 次只读审计，未重复计数）。临时 PG 51199 已关闭。精确源码 ZIP SHA256 `778cae8f4be316193ee1211f2232c8637b64a0becb7d6587b62cd3c7be5e2213`，隔离证据 Library `libfile_fde3_f-cb80fc2534dc8191b29fd4fc8cb12a2e_3ff19058bffc8191853cb2dd5fdfac3b`。Windows 原生 NTFS 与真实 Edge 合同不以 Linux 空跑冒充，由下面实际 Windows 测试覆盖。- Windows 精确 `e4b7b73` Release 0 错误、29 条既有警告，22 个有效测试类 **193/193，0 失败/跳过**。真实 Kestrel 四主类共 42：PluginDownloadLanding7、ResourceGraphManagement21、PluginConsumer5、PrimaryMetadata9；真实旧选择关联/额外根/pilot 路径、备份和模型/SDK 等 151：PluginOfflineBackupPreflight8、MediaBridge3、MediaRootPilot1、MediaRootCanonical1、MediaContentDraft2、MediaManagementMigration4、ResourceWorkGraph7、OfficialLegacyAdapter17、TrustedBuiltInBridge1、ExtraPluginWorkflow13、PluginBackupAudit5、PluginNtfsLandingLease4、MediaNtfsRenameLease9、SchemaAdoption8、FullBackup18、MediaScanProtection36、OfficialPrimaryMetadataResolver1、PluginHost13。旧普通选择和投影、真实 NTFS 同句柄/no-replace 原语、隔离备份 guard 均回归通过，新增内部 ResourceDiscovered 两例同类综合通过。一次误写不存在的筛选器返回零测试 Exit8，已改成真实测试类，不计入执行量；不存在源码测试失败。Windows 与 Linux 真实隔离执行合计 287 次（不同平台/数据库可重复同一业务合同，并非 287 个不同功能）。
- 本次真实 Edge 5 套共 126 断言通过、27 张新合成截图：授权 21 / 5 图 `openlist-plugin-landing-edge-plXIcA`，只读专用状态 24 / 4 图 `openlist-plugin-landing-review-edge-6O69sD`，业务人工通知及安全重试 32 / 4 图 `openlist-plugin-download-edge-3qpux6`，四级 reader ACL 管理 28 / 6 图 `openlist-reader-grants-ui-b70b7M`，主管候选对比应用 21 / 8 图 `openlist-primary-metadata-edge-H5PfZV`。运行在测试随机本机 Kestrel 端口，实际页面 API/布局/主题和关键操作，无 JS 错误；不是生成截图或模板代替。`git diff d46c18a..e4b7b73 -- frontend` 为空，故前端仍是已验证的同一源码 111 文件/730 测试、TypeScript 和生产构建成功；本次重跑实际综合服务上的五套 Edge。
- 当前综合树仍独立：真实业务入口默认关闭/需单独显式门，实验实际 NTFS 转存仅合成 fixture；专用 pending 仍不可被普通队列消费、管理仅只读。实际自动 action、正式落地入库、真实外部插件服务、业务凭据迁移和跨机备份恢复未开放/未验证，不应列为正式完成。未接触真实媒体原件、正式数据库、5244 或外部供应商，未推送或替换正式服务。
### 2027-01-01 · ResourceDiscovered 显式当前主体复核（仅非执行性审核，默认关闭）

- 事实边界：真实 manual_selection/scan_preview admission 先建立作品、播放单元和文件，随后才能创建这些级别的显式 ACL。因此旧入库回执没有四级读者权限历史，不能反推 revision=1 为入库时授权。保留旧后台捕获的保守 revision=1 门；新增审核仅接受已实际持久记录的事件，由原入库 actor/当前明确配置 owner 在当前有效 JWT 下**独立重新人工审核**，不复活旧权限，也不因当前权限成立推断历史。
- 独立门禁 OpenList:Plugins:Consumers:ResourceAdmissionReview:Enabled（默认关闭）、OwnerId、ProviderId、InstanceId、PolicyEpoch（非空 GUID）；还要求原 isolated resource graph/consumer gates 与 Windows 本地管理端。管理 API 在 resource-intake/libraries/{id}/queue/{queueId}/event-review/{preview,confirm}，无附带外部动作。预览票据5分钟，最多32条；同一 owner/JWT/queue/eventId 的明确确认一次消费。拒绝后不重新消费同票；不同 JWT 不可确认也不能代替本人消费。重启遗漏的预览须重新人工发起。门禁配置任何变化必须轮换 PolicyEpoch；无法观察到的同 epoch 离线配置来回切换不视作连续权限证明。
- 复核复用实际原 admission 与 association 两张不可变回执、初始 native/location 身份、源全 SHA256、原始资源状态和挂载/根上下文；要求已存在完全相同的持久 ResourceDiscovered journal，而非 SDK 合成事件。当前四层 ACL 按完整 scope、revision、ChangedAt/ChangedBy 摘要及准确四级 revision 绑定；允许今天发生在入库后的有效显式授权，但旧预览因撤销、恢复（rev3/5/7）、源替换、JWT/配置/epoch/生命周期变化失效。源校验和审核提交保持当前 maintenance → root read → library lease；仅同进程原 ACL writer 共用租约，不声称跨进程池或插件生命周期与数据库的原子调度。
- 人工确认仅持久化单一实际事件+owner 的不可变 ResourceGraphReceipt，包含原回执摘要、源 SHA、当前 ACL scope 摘要与 revision、同 JWT 摘要、插件 version/instance/revision 与完整生命周期摘要；无真实文件名、路径、内容、令牌或账号资料进入 UI/插件。原确认请求精确幂等返回 historical-review-only，永不重新派发，不能产生新的确认覆盖。返回明确 dispatchAllowed=false、executionAllowed=false、proposalCount=0；本批不调用订阅者，不执行任何 action、扫描、通知、入库或文件写入。
- 未完成：从独立审核到真实 subject-bound 插件回执仍需要额外原子权限/lifecycle交接、显式单次派发确认、持久 review 与 subscriber delivery 的严格绑定，以及可证明的当前主体授权；当前唯一 DownloadCompleted 的业务调用没有资源/作品主体，因此合法 proposal 数量为零。不能使用 SDK 合成 ScanCompleted/resource-1 冒充业务提案，不可由本审核回执自动派发，管理 UI 暂未接入。本批不声称提案审批或动作执行已完成，不启用正式开关、不上传或部署。

- 验收：Windows Release 0错误、17既有警告；实际隔离Kestrel ResourceGraphManagementApiTests 两项（实际已入库事件审核含四级 grant 的撤销恢复、当前 rev3/5 与旧票据拒绝、epoch变更、错误 provider/owner、不同有效 JWT、拒绝被替换同大小同mtime内容、原请求历史且禁止重新审核；真实ACL写端与捕获共用租约的并发回归）及 ExtraPluginWorkflowTests 合计21/21通过，0失败0跳过（2027-01-01 11:57 CST）。实际 event journal 中只出现经真实 admission 验证的合成事件，插件 operations=0，无真实渠道、实际文件或业务数据传输。日志在本机独立测试路径 OpenList-AdmissionReview-ConfirmedTests-20270101.log。

### 2027-01-01 · ResourceDiscovered 所属账号管理审核入口（仍非执行性）

- 资源导入工作台使用独立「我的已核验资源事件」面板；只接受当前开启门禁、配置 owner、有效 JWT、原 admission receipt 同 actor、选定且已重新验证 library 的真实资源事件。列表每次最多检查5个候选（另取一项判断下一页），全请求20秒、短时不透明游标绑定同 JWT/owner/library。无有效授权、已替换资源、缺事件、门禁或插件绑定失效时不展示该记录；无其他账号路径、题名、账户、JWT、内容、文件名。现有 pending 队列不扩大为已入库数据。
- 面板仅按服务端确证的 opaque eventId、日期和审核状态展示，选择事件后独立预览与确认；显示版本/实例及四级 ACL 当前修订，明确「仅记录审核，不派发插件、不发送通知、不执行动作」。默认关闭时隐藏操作，JWT/工作库变化清空 UI。确定拒绝后不复用预览；未知确认结果仅允许 POST /event-review/history 只读核对同一历史原请求，若不存在则404、无副作用，绝不能走 confirm 发起首次写入。审查记录仍保持 dispatchAllowed=false、executionAllowed=false、proposalCount=0。
- 验收：已完成 Windows Release 编译、前端 TypeScript/production build、两个定向 Vitest 文件 11/11（含5项新组件测试）；实际Kestrel+Edge采用随机回环、独立临时 profile，首轮在静态站点未注入 DistDir 时导航失败（0浏览器断言）；已修复隔离 fixture，最终验收结果另记。无正式服务、实际外部渠道、自动派发或真实媒体数据变化。

- 最终验收（2027-01-01 12:21 CST）：Windows Release 0错误、12既有警告；实际隔离 Kestrel 事件联合与 ACL 租约并发回归 2/2、0失败0跳过；真实 Edge 1440×900、390×844 × 深浅色 32/32、8张预览/历史图（脚本 frontend/scripts/verify-admission-event-review.mjs，独立临时证据 openlist-admission-event-review-edge-PC4P64/result.json）。四个真实已入库合成事件分别由页面预览、明确确认、只读历史核对，响应及界面无执行权、无来源路径、无横向溢出或 JS 错误。测试数据库恰记录5个审核（1 API、4浏览器），插件 operations=0。观察worker租约冲突时仅允许重新发起只读预览（不重试确认）；最终四组均通过。全前端 Vitest 112文件735/735、TypeScript 与 production build 通过。没有启用正式门禁、调用外部渠道或执行任何自动化提议。

## 2027-01-01 综合续批：隔离资源候选、真实事件审查UI、SDK资源生命周期（独立验收已证）

- `c435b4d`（独立 `227c165`）：[候选转存授权实施记录第七批](plugin-download-landing-authorization.md) 的专用显式候选入库已实现并保留原永久 claim。默认关闭的新 `admission/preview|confirm` 两路由只接受同原 owner/JWT/完整证据，串行化真实数据库写入 isolated_candidate 资源、原生编号、位置和 isolated_pending candidate，将原专用 queue rev2；不创建 MediaItem/File/Unit/ACL、不授播放、无物理写入。独立真实Windows 33个旧回归全过，Kestrel初轮13/14的唯一测试安全守卫拒绝正常篡改，修正隔离底层 corruption 夹具复跑1/1；有效47个 Windows 合同，真实新Edge32/32/5图及旧两套45/45/9图；三组件13/13、type/build。原有raw VFS权限不由本次修改，不能宣称实际已落地物理文件隐形，正式物理入库仍关闭。
- `945ffef`（独立 `f45240`）与 `4184889`（独立 `4443672`）：当前 owner、真实事件/四级当前ACL、不可替换具体插件版本/实例/配置、显式不可执行人工审查/历史/管理列表UI。独立真实 Kestrel21/21（UI专项2/2）、Edge32/32/8图、Web112文件735/735、type/build。已完成的是当前授权审查记录，不是历史原始ACL快照、不向订阅者发送实际事件、不产生或执行动作提议。
- `08204a5`（独立 `d195080`）：[插件维护栅栏计划F1-A](plugin-maintenance-fence-plan.md) 扩展SDK长期响应资源/流/枚举的可追踪生命周期及明确停用 drain，独立 Windows/Linux 各33/33。单进程可信守卫可审计，不代表跨进程全域冻结、真正外部执行、完整备份迁移或正式运营开关已打开。
- 合并后新增管理路径共6（专用候选2、事件审查4），总211、可选账号配对协议时213；同时保留前端两组入口的类型/函数、语言及各自真实测试脚本。综合精准源码验收单列在下方（尚不以独立结果替代综合结果）。
### aa271920d58f0344f3326720c507187fdf084abb 精确综合验收（正在补复核唯一浏览器分页测试）

- Linux .NET SDK 10.0.405 Release 0 错误、29 条既有警告；独立真实 125/125、0 失败/跳过。PostgreSQL 17.12 隔离临时数据库真实执行 11（ResourceWorkGraph8、SchemaAdoption2、PrimaryMetadata1），包括孤立资源候选不可逆备份新合同；其他 Linux/SQLite/合成114，含 Host19（F1-A 新6）、管理路由4、主管8、闭门拒绝5。临时 PG 随机端口38491关闭，无 postmaster.pid。精确源 ZIP SHA256 `9a6e53019531afb0877b60340ecd0147a0a275b6e86e224767bd4189718da96b`；脱敏证据 SHA256 `1a201fe13f7379be8504bea23105dc1c730dfcaa639303085182299482ce5191`、Library `libfile_fde3_f-5aef2f7e8ea4819186316b64f5acff20_3ff19058bffc8191853cb2dd5fdfac3b`。Linux不冒充Windows NTFS/Edge实际业务验收。
- Windows .NET 10 Release 全量编译0错误29既有警告；18类旧/模型/SDK综合 158/158（包括 Host19、ExtraPluginWorkflow13、TrustedBuiltInBridge1、ResourceWorkGraph8、MediaManagementMigration4、FullBackup18、OfficialLegacyAdapter17、PluginOfflineBackupPreflight8、PluginBackupAudit5、PluginNtfsLandingLease4、MediaNtfsRenameLease9、SchemaAdoption8、MediaScanProtection36、MediaBridge3、MediaRootPilot1、MediaRootCanonical1、MediaContentDraft2、OfficialPrimaryMetadataResolver1）。真实主Kestrel候选14/14、业务5/5、主管9/9、资源图20/21：合计206/207有效测试（0跳过），唯一失败是新事件UI脚本 `Actual_Manual_Admission_Captures_Only_A_Still_Verified_Durable_Resource_Event` 内真实Edge分页等待 `/event-reviews?` 30秒超时，前序真实业务API通过，不能据此宣称事件UI综合通过，等待专门复核。
- 前端综合112文件739/739，TypeScript、生产构建通过。已实际通过六套Edge共158断言、32张新截图：授权21/5图 `openlist-plugin-landing-edge-jX89oZ`；只读状态24/4图 `openlist-plugin-landing-review-edge-jKP3zp`；新候选显式入库32/5图 `openlist-plugin-landing-admission-edge-zsCP5O`；reader ACL28/6图 `openlist-reader-grants-ui-7YYr90`；人工业务通知/安全重试32/4图 `openlist-plugin-download-edge-uwXRDf`；主管21/8图 `openlist-primary-metadata-edge-cD7Ns2`。事件UI本次初次 `openlist-admission-event-review-edge-lhmtp8` 0图，不计通过。均为合成随机loopback服务/实际页面，非模板或生成图；不存在正式业务写入/外部插件请求。
### 2027-01-01 · 管理事件初始读取与候选队列租约竞争修复

综合 aa27192 全类初轮 Graph20/21，唯一真实事件界面脚本在等待分页 GET 时超时（证据 openlist-admission-event-review-edge-lhmtp8，0截图）；同一基线独立原脚本复验 32/32、8图，说明失败具有时序性而非确定性的业务契约故障。父 pending 队列读取与子事件列表原本同时争用库租约，子组件已接收 locked 却未用于首次 GET；本批仅前端串行化加载：父 locked 时不发送初始事件 GET，解锁后恰一次；库或 JWT 变化失效旧结果，分页/刷新尊重 locked。后端当前主体/ACL/源证据及共享租约全部保持不变。实际 Edge 验收先同步真实初始 GET，再使用服务端返回的不透明 cursor 精确匹配请求响应；暂时漏项只允许有界只读刷新。显式确认仍只发一次，历史仅只读。
独立修改后实际 Windows Kestrel 1/1、Edge 1440/390 深浅四组 37/37（原32项 + 四组初始 GET + 至少一次真实 opaque cursor GET），8图；证据 openlist-admission-event-review-edge-2xAe7b/result.json success=true。组件定向13/13（新增首读锁定/解锁及精确cursor分页去重两项），TypeScript、production build通过。未调用插件、未改正式门禁或数据、未推送部署。综合全类复验由综合工作树继续。

### 6bc62aec5214aa27a55a10187a3375a2eab79200 最终综合验收

- 合并事件列表串行化及真实分页回归 `f4e4a6f` 后，Windows 完整 ResourceGraphManagementApiTests 21/21、0 失败/跳过，2m39s；真实事件 Edge 37/37（8 图，`openlist-admission-event-review-edge-sAEh1H/result.json` success=true）、reader ACL Edge 28/28（6 图，`openlist-reader-grants-ui-FEUDCK/result.json` success=true）。初次 aa27192 的唯一事件分页 GET 超时已由真实综合复测解除；此前 158 模型/SDK + 14 候选 + 5 业务 + 9 主管保持同一后端，与本次 Graph21 共 207 个不同 Windows 合同最终全部通过。初次 TimeOut 保留上文，不当成一次通过。
- 112 个前端测试文件 741/741（较初次新增2条），TypeScript、production build 均通过。合成真实 Edge 共七组195项最终通过、40张截图（重复 reader ACL 取新证据），此前未变六组和本次新事件分页断言合计；不等同真实生产/外部服务测试。`git diff aa27192..6bc62ae -- src tests` 为空，后端精确一致，沿用上述 Linux 125/125（真实 PG11、其它114）证据，未重复运行 Linux。
- 专用候选仍非媒体作品和可播放对象，永久 claim 未释放；历史 raw VFS 权限边界仍待证实，真实作品/媒体链接必须先具备永久消费隔离和明确授权。资源事件只具备显式非执行人工审核，未知历史 ACL/资源主体不得伪造，未开放实际 proposal/dispatch。SDK单进程 drain 非全域冻结；插件备份诊断/预检非可恢复备份。未改原仓库/正式服务/真实媒体/外部供应商，全部正式门保持关闭，未推送或发版。

### 候选永久消费隔离 A：主根旧文件字节共享 scope（仍不开放作品链接）

- [永久消费隔离审计](plugin-resource-consumer-fence.md)：在既有媒体字节读取 scope 中追加有效 claim、isolated resource/pending candidate，以及不可变 admission location history 对原始路径和同 ResourceID 当前路径的永久锁。闭门 fallback 同样执行；精确路径及可证 Local alias 不读，非法/损坏已识别 claim/超限快照失败关闭。只读门不给新 ACL、不创建/修改 MediaItem 或 MediaFile、不解除 claim，也不变更旧 raw VFS 权限。
- Windows 第一实现实际候选 API 14/14；追加 current ResourceID 路径和实际旧读端断言后的 Release 增量0错13既有警告，RootReadScope 1/1、ResourceGraphManagementApiTests21/21，单独真实旧 direct 1/1：隔离路径/alias GET+HEAD 404、不出文件ID、playback resolve 拒绝，正常相邻文件由既有真实关联 API 唯一关联且返回4/5/6字节；原已存在的历史索引拒绝测试未新建额外旧绕过记录。第二轮候选全量第一次因Windows重连进程退出-1、无结果，正在重新执行最终全类，不宣称本轮14/14。
- 尚未证实全部旧索引 EF、书签/状态/下载、HLS/cache/mpv设备票据、损坏 marker 的精确 key、不依赖路径的 NTFS FileId/hardlink、同库租约竞态及 raw VFS 权限边界。保持正式作品关联及实际转存关闭；后续须继续逐路径读取 gate、明确手动 promotion 证据及长期保护，不凭路径/普通ACL猜测资源身份。
- 精确 `6d0afda` 最终重新验收：Windows候选 `PluginDownloadLandingApiTests` 14/14（2m55s657ms，0失败/跳过），中断后的独立 direct 1/1（11s801ms）属于14的同一合同，非额外独立计数；与 RootReadScope1/1、Graph21/21，共36个不同合同最终全部通过。未执行真实Edge或Linux复验，之前综合125/125非此后端变更的精确验证。候选可读隔离仍只是首批，所有正式门不变。
### 2027-01-01 · ResourceDiscovered 一次性提案宿主护栏（SDK隔离、非实际业务授权）

- 现有普通 event-delivery 是最多三次的通用订阅调用；不是资源事件人工提案授权。本批增加独立 ResourceEventProposalBinding（目标 plugin/provider/version/instance/config revision 与完整宿主生命周期摘要）及 DeliverResourceEventProposalOnceAsync / ReadResourceEventProposalOnce：真实宿主 per-plugin admission 使用同一次 lifecycle state read 比较原摘要，创建的调用 context 比较确切配置修订；应用提供 current-authority callback，在 journal claim后、订阅声明之前、handler之前及handler之后复核。只有根 ResourceDiscovered 双合法subject，提案必须属于原事件 resource/work；无执行动作。
- 同一 event-delivery operation key（防旧通用调用另建第二次），专用 event+exact lifecycle+原独立人工intent摘要的 digest，持久 maxAttempts=1，首次写入Unknown再调用，即使 provider 报明确可重试也不计划再试。未知、取消、拒绝、生命周期变化及错误subject不能复活；完全相同重复只返回原attempt/历史，新的审批摘要或泛用三次重试API冲突。通用宿主现有「admission 已接受的调用可完成」仍适用；非进程安全沙箱、不证明其他进程、数据库与JWT/配置全局原子锁。
- 离线样例扩展 ResourceDiscovered 订阅及错误subject故障分支，仅合成SDK测试。实际 Windows Release 0 errors/29既有warnings，ExtraPluginWorkflowTests 14/14，0失败0跳过；真实offline程序集产生允许的同subject提案，错误subject/未知/可重试为Unknown、无重试；实际state mutation在host admission时拒绝，旧绑/新绑及原通用journal调用冲突，非根因果链拒绝。
- 本SDK不负责验证业务principal，不把原nonexec审核视为授权，调用者必须先持久化独立真实用户intent并持当前JWT、原review、源全SHA与四级ACL租约。既有nonexec review的生命周期摘要不含完整UpdatedAt/ActiveVersion（且旧installer可无 requestId 生命周期记录）；无法反推其跨重启未发生停用/重启周期，旧历史不得直接派发。当前没有新增管理api调用、自动调度、实际业务事件提案或执行入口，无正式门禁/外部渠道/用户数据改变。后续明确 test-only 新审核证据及独立人工提案确认，再验证实际关联；本批不是完整动作执行。

### 2027-01-01 · ResourceDiscovered 新强证据 + 独立人工提案确认（严格隔离业务fixture）

- 额外 ResourceGraphRuntime.ResourceProposalTestEnabled 仅由测试宿主注入，生产 DI 默认 false，不能仅靠配置启用。还要求当前原 nonexec review 门禁、独立 ResourceAdmissionProposal Enabled/OwnerId/PolicyEpoch/ProviderId/InstanceId、实际预装 offline 样例与精确 instance/version。原有历史 review 无新增强证据，继续仅用于历史审查，不升级授权或重写旧receipt；新增 nullable ProposalEvidence 用 JsonIgnore(WhenWritingNull) 保留旧摘要序列化。只有在**新** nonexec preview、confirm 时强证据始终一致，才保存同一具体 PluginHost 实例（随机身份，重启不复活）、独立policy epoch、全生命周期摘要和精确配置修订；这仍然只是证据，不能派发。
- 独立 POST event-proposal/{preview,confirm,history} 仅测试管理宿主，必须提交原review preview/request/event（非任意历史）、同JWT/owner/库/队列、已存在真实 ResourceDiscovered、实际原入库及association、原和当前四级ACL revision与scope、全SHA、当前挂载/根/资源身份，并再次校验原review不可变摘要和强生命周期。单次5分钟新预览；同JWT匹配确认消费，关闭门禁时原票也不能复活。先落不可变 DB intent（每事件+owner唯一）才调用 SDK一次性journal，后者以 intent digest 绑定，maxAttempts=1；未知、旧票、原review不一致、源替换、ACL变动、provider/lifecycle变化均不能重试。已落 intent而journal缺失只返回Unknown，不触发首次调用。
- 实际SDK主体限定来自事件的 resource/work，真实根因果链，允许0或合法提案，不执行任何动作。历史端只返回原状态/数量、无提案主体内容，不能触发订阅者。当前全量source与ACL检查置于 maintenance→root read→library lease 和NTFS只读句柄内贯穿 intent/实际订阅；SDK核对同一次host admission state及context revision，应用权限在订阅前/handler前后复核。仅证明真实隔离单进程的source/ACL/host协作及检查时点，不提供跨进程、跨JWT/配置全局锁、不保证未被观察的同epoch来回配置切换；配置变化须旋转epoch。正式 provider、网络渠道、动作执行、普通管理UI全部未开放。
- 实际隔离首轮 Kestrel1/1，增强回归含真实offline handler 活动时同库ACL writer 409、DB intent与SDK claim均先持久、结束后原撤销成功；真实unknown journal记录暂时缺失（保留并恢复合成文件）时同请求history attempts=0且不重建。最后运行的精确编译及新/旧测试、route与SDK结果按独立本机最终证据另记。

- 最终独立实际验收（2027-01-01 13:24 CST）：Windows Release 0错误、12既有警告；新业务Kestrel 1/1、旧非执行review和关闭test-only门禁Kestrel 1/1、实际离线SDK 14/14、管理canonical路由214/216且授权回归4/4，合计20/20、0失败0跳过。新业务实际10条合成admission：合法确认与并发测试生成2条同真实resource主体提案、错误主体/未知/可重试样例3条永久Unknown，总计5 DB intent/5 SDK operation；其余旧review、ACL/源/epoch/lifecycle/门禁变化均未派发。实际provider工作期间ACL writer 409且已有durable intent与claim，结束后同撤销成功；同历史request不执行，暂缺SDK claim后不重建；无动作执行、真实外部渠道或正式数据/门禁变化。日志 OpenList-ResourceProposal-ConfirmedNew/ConfirmedOld/ConfirmedSdk/ConfirmedRoutes-20270101.log。本批仅独立源码提交，没有推送、部署或生产授权。

### 51ea9bf34134874205289d067bedb05bc6ee011d 精确综合验收（2027-01-01）

- 源树 `844222aa8c18d12f19281a68ed80d3b14b556d64`。独立 A `6d0afda` / `c68b8b9` 实际36个不同 Windows 合同；B `2efc06397462ba8a8a4c6d5c75c3d2e668e99d75` → `b8e78e0` 的 [永久消费隔离审计](plugin-resource-consumer-fence.md) 补文件列表/图源、普通图片、字幕弹幕和插件字幕授权源的永久 claim/ResourceID 路径及 exact receipt GUID 再检查，坏 marker 时精确 VFS 路径仍拒绝，保守边界不扩大；独立Windows54/54，真实旧路径正常相邻字节和受隔离路径否定、append-only 拒绝和仅合成库 marker 损坏均实测。新 prototype F1-B `51202d44a66fe847c5552cf83f90fe860d5b3e45` → `d1edc6b`，见 [合作式原生根租约/不可逆意图](plugin-root-fence-prototype.md)，独立 Windows59/59（真实NTFS跨进程13+46）、Linux59/59（真实ext4跨进程13+46），失败/跳过0；tmpfs拒绝退出77是边界而非通过。独立证据 Library `libfile_fde3_f-12e5cf53c47881918454c466fdd7843b_3ff19058bffc8191853cb2dd5fdfac3b` SHA256 `af2343aa9f9ecc4b2e9fc0359488d5846904ad2c42e1014e1c12bb684ba50084`，源ZIP SHA256 `449c480f1d9468790a34f133b468375831d9deee9519ea2d68820d7cf46a2263`。事件SDK `a3895bb` → `dc74a46` 与业务隔离 `2089ab4fbfefc0f786f766ff948da8c5f9b783c3` → `51ea9bf`（独立真实20/20），只有明确合法主体及独立人工确认后在test-only场景生成一次待审提案；未执行任何动作、未接生产外发。实际综合管理路由4/4，核心214、可选Jellyfin注册216，其中实验图/入库36，默认门闭。
- Windows SDK10 Release 实际构建0错误29既有警告。26个独立测试类逐一实际运行且退出0：ExtraPluginWorkflow14、FullBackup18、JellyfinClient5、MediaBridge3、MediaContentDraft2、MediaLibraryPrivacy7、MediaManagementMigration4、MediaNtfsRenameLease9、MediaRootCanonicalPlayback1、MediaRootCanonical1、MediaRootPilot1、MediaRootReadScope1、MediaScanProtection36、OfficialLegacyAdapter17、OfficialPrimaryMetadataResolver1、PluginBackupAudit5、PluginConsumer5、PluginDownloadLanding14、PluginHost19、PluginNtfsLandingLease4、PluginOfflineBackupPreflight8、PrimaryMetadata9、ResourceGraphManagement22、ResourceWorkGraph8、SchemaAdoption8、TrustedBuiltInBridge1。机器重新读取全部实际日志合计223/223、0失败/跳过；独立真实 Windows NTFS 双进程 RootFenceProbe13/13，同源码共236不同合同/探针断言，禁止重复计算。原电脑重连中断查询，实际同一 Graph 和后续测试日志已确认成功，已完成组未重跑。日志目录 `%TEMP%/openlist-composite-51ea9bf-d06eb732058b43f69be68b383dfcc574`。
- 七组真实合成回环 Edge 脚本均成功（含实际API/显式人工确认及四布局），40张新截图：Graph reader ACL `openlist-reader-grants-ui-ylZVmQ` 6图/`result.json` success=true 28/28，事件 `openlist-admission-event-review-edge-X21nFU` 8图/`result.json` success=true 37/37；候选授权 `openlist-plugin-landing-edge-xcj6jt` 5图、只读状态 `openlist-plugin-landing-review-edge-dKnioZ` 4图、人工候选入库 `openlist-plugin-landing-admission-edge-5gXuH9` 5图、人工业务通知 `openlist-plugin-download-edge-uW1deQ` 4图、主管 `openlist-primary-metadata-edge-URHIUZ` 8图。后五组记录以实际脚本成功退出及Kestrel合同断言为证，不将前次脚本断言数猜作本次输出。`git diff 1c54277..51ea9bf -- frontend` 为空，沿用已验112文件741/741、TypeScript/production build，前端代码未变；本次未重复运行全前端测试。
- Linux 精确51ea9bf源码ZIP（comment exact source/tree，5,915,429 bytes）SHA256 `f2d9140c5166a4749b93cc7ead7d03f488d26f5179e2236cd79c1f9052aafc1a`。SDK10.0.405 官方SHA512、PG17.12官方源码SHA256核验，Release构建0错误28警告，probe0错误1警告。真实合成验收 **156/156不同provider/合同**：132非PG（SQLite/SDK/模型/合成）、11真实PG、13实际ext4跨进程原生合作锁，0失败/跳过；若将6条固定SQLite重复执行计入则162 execution，不增加156个不同合同。唯一临时PG34995已停止，pg_isready exit2、无pid；两合成保护schema仍在已停止临时库，未声称零残留。tmpfs明确拒绝退出77不计入通过，不将Linux合成检查当作Windows专属NTFS/Edge行为。根已直接materialize证据ZIP核验内6文件、SHA256 `57667339051888000c94a4ec4014a45dadf13b1634964aa72c52abb3d24cf565`，Library `libfile_fde3_f-28202bc898d48191b0cdf2df15fc3675_3ff19058bffc8191853cb2dd5fdfac3b`。
- 所有上述仅隔离合成真实环境：候选仍非作品/无播放授权，永久 claim 不释放；未验证完的旧索引 EF、状态/书签/下载缓存/HLS/mpv、native identity 跨硬链接/未知alias、同库读取租约和 raw VFS 原权利均保持明确阻塞，不能开放正式转存/作品关联。资源事件只新增test-only待审提案，无正式派发/执行；F1-B合作式原型不是跨域freeze、正式备份/恢复仍未开放。未改正式服务、实际媒体/用户数据、外部供应商或原main，未推送/部署/发版。
### 个人文件状态、播放标记、历史及缺失元数据的永久隔离边界（2027-01-01）

- 复用实际媒体项可见性、`MediaRootReadScope`、媒体源租约及确定性插件候选 claim。个人文件状态、播放标记、缺失文件信息不再凭 opaque FileId 或旧 ItemId 判断授权；普通旧 Missing 文件使用合法历史路径和根配置，而非要求物理文件仍存在。若文件仍带有资源图关系，必须复核真实 FileId/ItemId/ResourceId/当前路径/大小及资源目录的隔离状态、候选记录和历史 admission 标记；旧挂载路径仍可读取也不能绕过被隔离的 ResourceId。检查不以新功能门打开为前提，门关闭仍拒绝隔离数据。
- 播放标记 GET/POST、个人文件进度 GET/POST、缺失元数据 GET 和会话历史读取按真实允许文件过滤；个别写入改为维护许可、根读租约及当前事务内复核（旧记录严格绑定媒体项），拒绝未知或未授权文件、旧 session token 和无显式 FileId 但全部已知文件均不可用的上报。整项已看/清零仅修改经验证的允许文件，不删除被过滤历史；会话统计和观看画像不把禁用文件的旧会话重新并入合计。GET 个人数据不缓存。仍保留无 FileId 的旧合法媒体项历史，但它不是文件级授权依据。
- Windows 独立 SQLite/Kestrel：两条集成测试各 1/1。真实关联 selection preview/confirm 创建媒体文件，先通过 HTTP 写入合法标记/状态/会话，再对既有合成原记录模拟 Missing 与永久 claim；实际删除相邻合成文件证明 Missing 历史仍允许。拒绝隔离文件的读取、标记更新、进度、missing basename、旧 session 及缺失 FileId 的上报，确认旧 DB 行不变、相邻项可读写、整项清除不会覆盖隔离状态。验证直接 EF 更新 append-only marker 被禁止，隔离测试库 ExecuteUpdate 模拟外部损坏后仍由确定性 claim key 拒绝。独立第二条先真实扫描、关联及建立真实 ResourceId 链接，再模拟既有 ResourceId 成为隔离且路径迁移，证明仅检查旧路径仍会允许、实际个人状态接口按 ResourceId 拒绝，旧 DB 行未修改；并验证仅有隔离已知文件时的 fileless heartbeat 被拒绝。无新 API 路由，未启用正式门、未访问真实媒体或正式服务。
- 边界：本批非全站个人数据迁移。无精确 FileId 归属的通用 Item 聚合字段、管理端 MissingReview 删除/恢复、SeriesFolderRules 重新分组中的历史状态迁移另行核验；资源图 WatchSession 上报维持原保守拒绝，不新增能力。跨进程竞争、实际 PostgreSQL 和其他兼容客户端未在此专项测试中证实。
- 回归核验：独立 WatchSessionTests 20/20、MediaBatchStatesTests 6/6；随后复用已有 content publication endpoint filter 的外层 Serializable transaction（不嵌套开启事务，外层原维护/root 租约贯穿 commit），重编后 MediaContentPersonalTests 1/1、MediaFileStatesTests 8/8、真实 ResourceGraphManagementApiTests reader grants 及 unit CAS 1/1、两条新增实际 Kestrel 测试各 1/1，累计不同测试 38/38，无失败/跳过。Frozen publication 的原有合法历史/隐藏状态/过期请求回滚断言保持不变。临时日志 openlist-claim-final-group-* 和 openlist-claim-final-r2-*。

### c316210d8fae0f12b3c946652f825f03778b992b 下一独立候选精确验收（2027-01-01）

- 当前候选源树 `32ab72e1cb269889957e0fa4d53173950fc7aadd`，仅隔离综合工作分支。上一批已授权提交/推送固定为 `8309b8fcc0c7815f3085f03567d20960caf43d70`（v0.20.0 标签指向该提交，但 Release #76 因缺少 CHANGELOG 失败，未正式发布）。根在正式分支仅补 CHANGELOG 提交 `f638de7`，另启动 v0.20.1 Release #77；其后续发布状态由根独立核验。本候选不混入主分支、远端或既有标签。单线合入实际独立个人状态 `a5d2c3dfaf59327f510e61d55df6aa453a70aaad`（树 `0cd597083b700ba6e9f72b58d9d6867e7db1598a`，父51ea，独立不同合同38/38）→ `fc5e5d7`；F1-C `72ece1161151e438a5210b7f18495da7f87da67f`（树 `38159c99ddc36f925995cf3e08d51c1aa3ff6da7`，父51ea）→ `c316210`。F1-C [workflow journal 局部协作准入/drain](plugin-workflow-maintenance-admission.md) 独立Windows/Linux各59/59，无失败/跳过；证据Library `libfile_fde3_f-e8f78788884081919cfcf9935e4b54da_3ff19058bffc8191853cb2dd5fdfac3b` SHA256 `e49aef1e6ab6137a4c58e26905b53c10df6b114a18a438fedcbb03ea984c42b1`。未独立取得此独立源ZIP哈希，不编造。个人状态按真实FileId/ItemId/ResourceId/current claim及历史合法Missing路径拒绝隔离，保留旧正常邻接状态；F1-C仅显式opt-in局部workflow journal合作协议，既有F1-A长流、F1-B root fencing和数据库/外部写不由此宣称全域冻结。
- Windows精确SDK10 Release 0错误29既有警告。19类实际测试：ExtraPluginWorkflow21、JellyfinClient5、MediaBatchStates6、MediaContentPersonal1、MediaFileStates8、MediaLibraryPrivacy7、MediaManagementMigration4、MediaRootCanonicalPlayback1、MediaRootReadScope1、PluginApi1、PluginBackupAudit5、PluginConsumer5、PluginDownloadLanding16、PluginHost19、PluginOfflineBackupPreflight8、ResourceGraphManagement22、ResourceWorkGraph8、TrustedBuiltInBridge1、WatchSession20。逐个重新读取真实日志汇总159/159，0失败/追加跳过；候选16含两个新增真实Kestrel个人状态/marker及ResourceId旧链合同，F1-C相关59/59同源覆盖。独立真实Windows NTFS双进程RootFenceProbe13/13（实际kill/maintenance持久/替换路径与symlink拒绝），总计172不同合同/探针断言。无全域freeze/backup seal。实际管理路由4/4仍核心214/可选Jellyfin216；插件旧样例安装、配置、启停真实PluginApi1/1，SDK公共抽象源码本批无变化。日志 `%TEMP%/openlist-composite-c316210-5408058d96774b7fb9350605b01b711b`。
- 六组相关真实回环Edge旧流程均通过、32张新截图：事件 `openlist-admission-event-review-edge-TEEf39` 8图/37/37 result.json success=true；reader ACL `openlist-reader-grants-ui-RzWgrh` 6图/28/28 result.json success=true；授权 `openlist-plugin-landing-edge-iKxII1` 5图、状态 `openlist-plugin-landing-review-edge-3Zoehi`4图、候选 `openlist-plugin-landing-admission-edge-vgB21m`5图、业务 `openlist-plugin-download-edge-nQf7Yz`4图（四组实际脚本成功及Kestrel合同，未将前次断言数猜为本次输出）。`git diff 8309b8f..c316210 -- frontend src/OpenList.Plugin.Abstractions` 为空，沿用上次已验证前端112文件741/741，TypeScript/production build；未重复运行全前端。
- Linux精确c316210证据：源码ZIP SHA256 `bf90953079638b79bd6d5ed3f1d8882fdf43f8bf23c105682676023e2ce5da39`（5,933,819 bytes），SDK10.0.405，Release backend 0错误28警告/probe0错误1警告。211/211不同provider/合同（185 Linux SQLite/SDK/模型/合成HTTP，13真实PG17.12，13真实ext4 native跨进程），0失败/跳过。真实临时PG60451已停止、pg_isready exit2；tmpfs拒绝退出77不计通过。个人状态专项是实际SQLite关联ID配合合成sealed claim，不能冒称真实NTFS或PG HTTP行为。证据Library `libfile_fde3_f-fbded904a4f4819185f51e5f2c8d5694_3ff19058bffc8191853cb2dd5fdfac3b` SHA256 `4ff453b6a77018fdbd77f02347a9903d9b2148f99d7d5893930610267c1f7651`。
- 仍未完成无精确FileId的通用Item聚合字段、MissingReview管理删除/恢复、SeriesFolderRules重组迁移、旧缓存/签发票据全覆盖/跨进程身份与raw VFS权限边界；F1-C没有统一服务级维护入口，也没有F2跨域原子epoch/备份/恢复证据。正式作品关联、实际自动转存、外部派发/执行和正式备份恢复保持关闭。未接触正式媒体、用户数据库、外部供应商，未推送、发布或替换正式服务。
- 精确 `c316210` Windows证据归档已上传Library `libfile_fde3_f-94170faf421481919da569500e2bb5d3_3ff19058bffc8191853cb2dd5fdfac3b`，ZIP SHA256 `1c4f8631a3505e997937f805ea97af55ce26c88d1bcfa3d959b448b4d23586ef`，1,128,449 bytes；57项含21份实际日志（19类、build、真实NTFS probe13）、32张视觉核查合成原图、2份实际result JSON、README与55份原/转移SHA256清单。转移SHA逐项复核，32图未改字节，日志/JSON只脱敏工作树/临时路径，未检出凭据。无实际用户媒体、正式数据或外部内容。
### 无精确 FileId 的个人项目聚合隔离（2027-01-01）

- 新增仅面向实际个人项目消费及直接 Web 项目详情的永久 claim 批量检查。以每批 64 个候选 ItemId 取已存在 MediaFile（仅用于发现阻断，不把 raw ID 或 IgnoreQueryFilters 的结果当授权），单批最多 20000 个文件，必要时拆成单项目；超界拒绝当前项目。复用确定性 claim key、路径/物理别名、ResourceId/历史 admission、`PersonalFileIdsAsync` 的真实当前根配置/ACL/受保护范围判断。普通没有永久隔离证据的旧历史、未关联无文件项目以及真正合法 Missing 不改变原行为。
- 项目直接详情 `/api/media/items/{id}`、个人状态 GET/POST、批量状态、收藏/待看/标记/未看/继续看、品味、观看历史/统计：所有已知文件均被隔离时过滤项目、总数以及历史，不删除 DB；混合项目保留合法可见的项目级收藏、待看和人工标记，但只从当前可读的真实 FileId 对应的同 ItemId 下的文件状态/会话投影进度、已看、最近时间、播放次数、秒数、拖动、完成度及片长。继续观看只使用当前可用文件，排序不用已隔离文件更新的旧项时间；旧合法 Missing 仍可查看历史但不冒充可播放文件。隔离混合项的旧无 FileId 会话不参与聚合，旧/新无 FileId 上报拒绝，不能把不明文件历史绑定到邻接文件。项目直接写进度需精确文件，保留已实现的明确清除听看操作（只改合法文件）；项目级显式收藏/待看修改可在混合已授权项目上继续，不增加文件权限。读根租约和事务中复查保持现有 publication 外层事务、图 progress/CAS 门禁，不自动授予读者权限、不改变正式默认关闭状态。
- 真实 Windows SQLite/Kestrel 测试 `Personal_Item_Aggregates_Project_Current_Claim_Scope_Without_Rewriting_History`：使用真实 selection preview/confirm 创建 4 作品 5 文件，首先真实 HTTP 写入收藏、待看、标记、播放/观看及文件/项目进度，其后仅在临时 SQLite 的已有真实条目上加入合成永久 claim 及删除唯一合成 Missing 文件。双轮幂等读取确认全隔离详情/状态404、混合旧进度80投影17、播放次数1/5秒、旧混合 fileless 不累计但普通邻接 fileless 保留；收藏/待看/标记/未看两页总数3、继续观看合法文件顺序和总数2、watch 16秒、taste 27秒；拒绝全隔离写和混合无精确文件的新进度/旧及新 fileless 上报，合法混合项目待看修改，原被隔离历史及文件进度55未改。没有伪造可消费 MediaFile，也未接触正式5244、真实数据或外部服务。
- 本批不宣称迁移全站目录：`MediaCatalogService.GetHomeAsync` 继续观看使用旧项状态，`GetStatsAsync` 文件个数/容量/片长与原 Watched/Favorite 统计仍待独立安全投影；`MediaLibraryService.ListItemsAsync` 通用 query.State/Sort 以及 `ClientMediaEndpoints.Browse` 的兼容分页依赖该旧过滤、兼容具体 DTO/客户端和播放列表 `MediaPlaylistService` 仍需单独审查。旧 Missing endpoint 仍保持已验证的200过滤空结果/合法相邻 Missing 名称合同；共享 `GetItemAsync` 未改，以免扩大本批影响。未覆盖跨进程并发、实际 PostgreSQL 执行、性能全库基准及管理端历史迁移；本批无路由新增。
- 最终 Windows 独立回归：三个真实 claim Kestrel 各1/1、冻结 publication personal 1/1、旧批量状态6/6、文件状态8/8、watch sessions20/20、真实 reader grants及unit CAS 1/1，合计39/39，0失败0跳过。旧 missing 200过滤空结果与相邻合法历史原断言保持不变；直接详情限定 Web endpoint 而非共享服务。日志 openlist-claim-aggregate-final-r2-*。

### 普通媒体首页与统计的 claim 安全投影（2027-01-01）

- 延续上批个人项隔离，仅 `MediaCatalogService.GetHomeAsync`、`GetStatsAsync` 只读路径，复用相同的 `PersonalClaimScopesAsync`、根读租约及独立 `UserMediaStateService.ProjectClaimProgressAsync`，不修改全站 `LoadVisibleItemsAsync`/通用筛选/目录/管理路径，不新增写入或路由。图消费者启用时已经受图管理的作品仍维持其独立能力及旧统计合同，本批不建立图跨库统计证明。
- 普通首页最近加入/最近收藏/继续观看在排序和 limit 之前先剔除已知文件全部隔离的作品，混合项目保留合法项级收藏，但时间和继续观看基于真实当前可读或可播放 FileId 的投影，不采用被隔离历史总计。合法旧 Missing 仍留在已关联目录统计和相邻历史，但不能进入继续观看；无永久 claim 的旧作品和没有文件的合法项目维持原合同。普通全局及指定库统计使用过滤后的作品及混合项目准确允许的文件，个数、容量、已知时长和观看/收藏聚合均不计全隔离项或混合隔离源；原 DB 历史不变，未扩张读取或文件权限，所有门仍保持原默认。
- 复用实际 SQLite/Kestrel 原有真实 selection preview/confirm 产生的五文件四作品及合法 HTTP 原历史；对已关联真实合成源记录分别设置10/20/30/40/50秒的 synthetic probe metadata，仅修改测试数据，不伪造 MediaFile 或额外授权。claim前统计4作品/5文件/15字节/150秒、已看2、收藏4；claim后3作品/3文件/9字节/110秒、已看0、收藏3。验证真实 `/api/media/stats` 全局/库统计及 `/api/media/home` 三组与 limit1，混合继续观看与邻接顺序一致、真实 Missing 不作为可播放源、重复读取幂等，全部在隔离临时文件/SQLite 与 loopback Kestrel 中执行。通过真实项目收藏 HTTP 把后来隔离的作品设为最新收藏，同时合成已关联作品创建时间设为最新；claim前 limit1 应返回该作品，claim后应填充合法作品，避免先 limit 再过滤造成缺项。
- 旧个人历史、图消费者 exact FileId/Unit CAS 及隔离 publication 的既有验收不因本批改变。`MediaLibraryService.ListItemsAsync` 通用 query.State/Sort、兼容 `ClientMediaEndpoints.Browse` 的分页和状态选择、`MediaPlaylistService` 汇总/成员管理、图管理作品独立统计、其他目录聚合和跨进程/真实 PG/正式客户端尚待另行验收。没有部署正式门或访问真实媒体/正式5244。
- 最终 Windows 专项16/16：真实Kestrel聚合扩展1/1（15.816s），既有 MediaFavoriteSort 6/6、MediaLibraryPrivacy 7/7、Frozen publication personal 1/1、真实 reader grants/unit CAS 1/1；0失败0跳过。claim前首页limit1真实返回后来隔离作品、后补齐合法作品断言通过。原合法邻接顺序、真实Missing、不授权fileless历史及旧 DB 保存原断言均保留。日志 openlist-claim-home-stats-final-*；未在本次运行PG。

### 42554ea 个人项目聚合与 F1-D 局部协调综合验收（2027-01-01）

- 基于用户已授权合入主线的 `d0263120535e0c3249198c67079ca01bdac4777b`（tree `b955b3edae8efe183eb47f858b1c3499936b19ad`）在独立工作树，仅合入 `5f9c523764c81c3609a5c891a94c580cd21b1ff1`（tree `ee620c8de0107112841a8c7ff2728b28d933dca3`，包括其父 `6e75048` 的项目级聚合）及 `185b62ee0eee71385991284a932b65c62b027b14`（tree `58adfc668702226ce809457e41eebf1b77efeb53`）。Git no-replace 核对对象、父提交；唯一05文档冲突保留双方记录；15个其余源/测试/文档blob均与原候选一致。两个merge形成精确代码候选 `42554eaabf5d71c979c1ec4c7a73593482deb2f4`，tree `d3ed15af7b1829293a93c42434b25d90e510eb68`。本批不进入已固定 v0.20.1 `f638de7` 的发布；发布状态由根另核验。不纳入任何未验收候选。
- 精确Git源码ZIP 5,955,464 bytes，SHA256 `9b781af9d76c3f172230e36dd3a8edd5a249a55686f821f76f196cb8e69dfcfb`，Library `libfile_fde3_f-202a2924f5e88191bbde02d0669d907d_3ff19058bffc8191853cb2dd5fdfac3b`；Linux验收者独立核对ZIP comment、CRC及归档文本CRLF→LF原Git blob/tree重算，得到同一精确tree。未含未提交用户文件。
- Windows SDK10.0.405 Release 后端0错误、29既有警告，独立进程probe build 0错误0警告。15类不同合同：ExtraPluginWorkflow29、PluginHost19、TrustedBuiltInBridge1、PluginConsumerApi5、PluginBackupAudit5、PluginOfflineBackupPreflight8、PluginDownloadLanding17、MediaBatchStates6、MediaContentPersonal1、MediaFileStates8、WatchSession20、MediaFavoriteSort6、MediaLibraryPrivacy7、ResourceGraphManagement22、ResourceWorkGraph8，共162/162，0失败0跳过；另真实合成child持久Unknown期间kill、重启拒绝重发且无restore许可2/2，总164/164。Windows SQLite/回环Kestrel实际聚合/home/stats、缺失及相邻旧历史、marks、graph reader等断言复验通过；本端未设置真实PG测试变量。实际probe和测试Hosting DLL SHA均为 `4bc8b8fc038163401c556e4be0f16bcb32756871d25b8a95e309f9e86f73a511`。
- Windows脱敏证据ZIP 19项/4937 bytes（逐组实际日志尾、明确命令、build尾、真实进程probe日志），SHA256 `78b8a147149a5fdaf384e8d0fa29bdd9f35fae073541be92655f853f09a72122`，Library `libfile_fde3_f-f29ea019bba88191b7fab411696746d7_3ff19058bffc8191853cb2dd5fdfac3b`。未重复累计源候选39、16和此前69等测试。
- 同源独立Linux SDK10.0.405验收实际101/101（PG17.12真实14、SQLite/SDK/合成87；0失败0跳过，无重复），build0错28 warning diagnostics；Windows-only ResourceID/reader实际NTFS路径不算Linux通过。PG试验端口48219及最终56541均已停止、TCP111确认；脱敏证据ZIP 37项CRC通过/140297 bytes、SHA256 `b92b4ae7028cae9803e92291c6f245ee1a544e460808b1d94b374a7f8b6e3c1f`，已在隔离云环境封存但Library上传helper明确失败，**无Library ID、未分享**，不重试上传。Windows164与Linux101分别报告，非全站不同测试简单相加。
- F1-D [局部协调协议](plugin-local-maintenance-coordinator.md) 只证明精确同host/gate、C→A有序局部admission/drain和失败保守语义，不证明跨进程全域freeze、可恢复备份或F2数据库/文件原子封存；F1-B原型明确不组合。普通个人首页/统计投影仍不涵盖通用兼容目录/playlist管理、图跨库统计、全域写/读入口和跨进程一致性。正式备份恢复、自动动作/外部派发、真实关联及原生产门保持不变；未触正式数据、发布/tag或远端，未推送/替换正式服务。本记录仅文档，不改变已验收候选代码。

### 主管元数据工作台：只读历史、独立资料与字段比较（2027-01-01）

- 独立基线 `e180e09e307c07d1e05c973f98e1f1b6dbeebc04`。作品管理 `/@manage/media-items` → 资源与作品关联 → 主管元数据，复用已有真实 `GET /works/{id}/metadata-history` 和 `/metadata-asset/{poster|backdrop}`，不新增或扩大后端路由/权限、未改变任何生产门。历史明确显示元数据版本、来源、时间和限定字段（标题、原标题、年份、简介、评分、类型）、独立图片的版本/来源/类型记录、操作状态。候选预览根据现有返回的 `current` 与 `candidate` 对比五个已知字段，标注保护和未提供；不推断缺省字段、未显示原始 JSON、内部标识/会话摘要、原图路径或异常原文。
- 最新独立 PNG/JPEG 预览走现有真实授权端点，以 Authorization header、no-store、拒绝 redirect 和 16MiB 上限读取；不使用原图路径或 token URL。最新图片不冒称某个历史版本，历史记录独立显示，缺图由实际404证明而不是 history 记录上限推断。加载/空态/错误/取消及作品/账号切换清除内容，旧请求中止且回调丢弃、blob URL 撤销。苹果风格现有后台紧凑组件、深浅主题、中文/英文及可展开版本明细；保留原同步与编辑操作。
- 实际 Windows 隔离 Kestrel/SQLite + 生产前端 + Edge 1/1（40.261秒），46/46 浏览断言、12张真实截图，1440/390浅深色分别验证候选当前值、保护字段、实际原应用仍保留人工标题、独立图真实字节/解码、无存储背景图404、历史字段、无溢出/运行错误及固定footer可达。真实空历史、取消延迟请求、实际不存在作品返回409的错误状态与恢复另有断言。首轮旧 locator 在应用后桌面标题新增年份导致超时，修正为匹配实际标题+年份，不改变产品标题或原断言。实际窄屏深色和桌面浅色历史截图人工核查完成。TypeScript、最终生产构建与6项定向组件测试均通过；未触正式服务、数据库或外部提供方。
- 其余普通界面差距另批实施：①主管策略来源仍为逗号文本输入，需核对真实主管 SDK provider 列表后做优先级与配置状态可视化；②跨作品同步目标/回执仍只在单作品中显示，任务中心缺按作品、目标及结果筛选的独立分页界面；③文档03计划的无文件新建作品 POST `/works` 暂无产品路由/管理入口（既有已存在无文件作品的刮削测试不是创建验收）；④普通资源库关联 `/association/files/links` 仍旧单库 DTO，首页 `Map.set(path,link)` 单命中，缺显式多库收录聚合与目标选择。均不可据本只读UI验收宣称完成，不修改原权限及门禁。
- 全Web首次113文件747项，746通过/1失败（未修改的 Tasks.pending.spec.ts 旧时序断言）；该原测试4/4及最终历史组件6/6定向复验通过。最终完整Web低并发复验仍在运行，未以定向结果替代完整绿。

- 最终完整Web复验（固定4 workers、无并行后端构建）113/113文件、747/747测试全部通过，0失败，110.16秒；前述旧 Tasks.pending 时序断言保持不变，所有本批6项组件测试通过。真实Edge最终证据 openlist-primary-metadata-edge-UQl85c（46/46，12张），代码独立提交6dbfeda；日志 openlist-primary-history-ui-final-full-r2-20270101.log、openlist-primary-history-api-edge-final-20270101.log。
### 跨作品元数据同步只读回执工作台（2027-01-01）

- 基于精确已验收 `e180e09` 独立实现。增加唯一 GET `/api/media/manage/sync/tasks`，继承原管理组 admin、主管元数据隔离功能默认关闭、Local、当前JWT验证、no-store/nosniff、DisableCors，不另设执行入口。与原单作品捕获共用当前资格查询：可见普通非AdditionalReadOnly、当前主管关联included、未归档、有策略且库在线、主管与原库均无publication/state/history/draft；先按此过滤再Count/稳定排序和分页。以同ItemId关联既有持久回执和目标，作品ID、目标UUID/类型、结果白名单筛选，每页1–100、页号1–10000；同只读事务快照Count/rows并逐页既有Capture复核，当前会话再核验。失败不伪造空结果。无新数据库表或写入，不调用同步执行、不重试、不观察外部目标。
- 仅返回回执/作品/目标ID、普通作品标题、目标类型/启用、规范结果、内部Metadata/Authority/Policy/Target/Receipt数值版本、当前目标版本、尝试次数、更新时间及外部版本存在布尔；不返回原始路径、存储标识、资源ID、外部版本值、摘要、原始错误详情。管理后台任务中心增加独立紧凑卡，现有扫描/刮削/通用任务及插件任务不变。中英双语，筛选/清除/前后页/刷新；明确区分关闭、空、不可用。切换账号清除旧数据；深浅主题复用项目组件/token；局部关闭Vxe裁切以显示完整多行版本，不改全局表格。
- Windows SDK10.0.405 Release实际编译：首次0错误29既有警告；新测试增量编译0错误12既有警告。实际27/27（新增PrimarySyncTasksApi2、既有PrimaryMetadataApi9、MediaManagementMigrationApi4、TaskService12），0失败0跳过。新增真实临时SQLite/Kestrel测空态、默认关闭、合成当前作品和目标/状态筛选、稳定分页、保护/归档/离线排除、精确字段白名单、GET不改变回执与归档后列表立即变化；已知主线路由增至215/可选Jellyfin217，仍无写操作新增。未在真实PostgreSQL运行此次新跨作品查询，不能宣称该查询双库验收。
- 前端最终局部调整后实际Vitest 6/6（新面板2、原任务中心4），TypeScript和生产build exit0，存在既有Vite chunk/dashjs CommonJS提示。独立真实Edge合成拦截GET fixture 7/7、7次GET、0错误，1440×900浅/深/空态3张截图；实际检查分页、作品/目标筛选、清空、空态、闭门以及浅深版版本摘要几何无裁切。该浏览器数据合成，未连正式5244；不是整站实际集成或PG HTTP验收。脱敏证据ZIP（含3截图、result、fixture脚本及实际测试尾）129884bytes，SHA256 `8f9790f1f517e7793741a664e2ab50a7d5ecc70ec45d6c5228335f7b9db40329`，Library `libfile_fde3_f-260a3192e17081918fd3c66e55d63b94_3ff19058bffc8191853cb2dd5fdfac3b`。临时fixture已从工作树清除，未改其他作品界面、不访问正式数据、不推送部署。

### 当前已完成批次综合核验（2027-01-01）

- 用户授权一次性本地合并当前已完成批次，待根核实执行。以独立候选方式合并先前验收 `e180e09` 及共同基线的 `3f38e9e5d90af406ba5cb9a562170cba0547552f`（主管历史UI）和 `328b5e0c56c9c540708a3e6f370bdcaaa649a279`（只读同步回执工作台），两个精确父的合并代码 `d9ef394664f76b4695bf66a254b0551980976119`、tree `186a332c91d5322d0aa2bcd2da89a44fc1c22791`。仅05文档追加冲突保留双方完整记录，其余19项目文件blob逐一与原候选一致，不含未完成工作。
- 该精确综合 Windows SDK10.0.405 Release build 0错误、29既有警告；实际SQLite/回环和任务回归27/27（PrimarySyncTasksApi2、PrimaryMetadataApi9、MediaManagementMigrationApi4、TaskService12），0失败0跳过。随后顺序运行完整Frontend Vitest（4 workers，无并行后端）114/114文件、749/749测试，0失败，114.08s；TypeScript/生产build exit0，既有chunk和dashjs CommonJS提示。原双方已验真实Edge与先前跨平台证据保留，不假称本次再次运行或简单加总。新增同步回执查询尚无真实PG专项验证。Windows脱敏证据ZIP 2219 bytes，SHA256 `262c4b9ef1a0b02dcbe4106ce57bbbac0424fb1ebca57d720612f700a83f0482`，Library `libfile_fde3_f-625249f0adbc8191b8a75e21d1a6baf2_3ff19058bffc8191853cb2dd5fdfac3b`。本记录仅文档，无生产门或正式数据动作，未修改main、未推送、未部署。


### 主控元数据来源优先级可视化（2027-01-01）

- 基线 `3f38e9e5d90af406ba5cb9a562170cba0547552f`，代码提交 `3b8cc9641219643985c01697c19ce124889586c3`。复用管理后台 `/@manage/media` 所选媒体库及 `/@manage/media-items` 资源与作品关联中的同一个主控元数据面板。取消逗号分隔 provider ID 自由输入，改成有序列表、显式添加/移除/上移/下移，使用现有 policy revision 的 PUT 作为唯一保存动作，不自动添加、排序或删除，也不把草稿顺序作为已生效配置。旧版响应没有目录则只读显示已保存顺序；目录中缺失的历史已选别名仍明确显示为未知，禁止隐式保存，只有人工移除并选定已知来源后才允许保存。无来源、重复来源及超过既有16项约束不得保存。
- 现有 GET `/api/media/manage/library/{library}/primary-metadata-policy` 添加可空 `sourceCatalog`（source/status），无新路由、数据表、授权或写权限，也不改变原政策 revision/门禁。来源由真实 `OfficialPrimaryMetadataProviderResolver` 和 `OfficialScraperSdkAdapter.SupportedSources`（tmdb/code）提供，使用当前 host DispatchAvailable、精确唯一注册和本地 IsConfiguredAsync 区分已配置、未配置、不可调度、不可用。CodeSourceChain 的内置来源可用判断和自定义模板、TMDB key 均仅本地配置读取；目录读取不调用 Search/Get/真实网络、不绑定SDK实例或读取图像。已配置不等于可联网或适用当前作品，预览仍执行既有实时权限、政策及 provider 验证，所选首个不可用来源仍停止请求，不静默跳过。不显示凭证、配置详细值或内部状态异常文本。
- Windows 隔离实际 SQLite/Kestrel 主控元数据 API 9/9（含实际浏览器，1m23.630s），官方 resolver 最终1/1（20.719s，使用已注册合成 HTTP handler，查询目录和禁用后再次读取时请求计数不增加）；默认关闭真实服务不返回目录。无真实 PG 测试，不接触正式数据库、5244、真实资源或外部刮削服务。现有自动运行门禁和实际预览/应用、缺失字段补齐、原图、历史/目录同步、人工字段所有权保护合同不变。
- 最终生产 frontend 实际 Windows Edge 单独1/1（39.558s，作为同一9项中的重复检查不累加），66/66浏览断言、14张截图（`openlist-primary-metadata-edge-ZqjPrs`）。1440/390双主题作品入口及1440浅色/390深色真实媒体库管理入口；显式添加两个真实合成目录来源、草稿变更不写服务器、实际PUT/读回两个相反顺序及人工移除；兼容情况从实际已保存的 GET 投影去除目录或移除该历史别名，验证原顺序保留、不可保存且无额外PUT。四种 work 布局及两种库配置布局无横溢出，最终两张库配置截图人工核对。首次 Edge 历史取消测试因上次保存的自动刷新尚未结束而拦截错请求，已改为等待实际保存 readback 和历史加载终结，未降低断言。真实 checked-in 浏览器脚本同时覆盖原历史/独立图片、手工标题保护和错误回退。
- 仍未覆盖：更细的各 provider 凭证及子来源配置界面、实际联网可用性验证、跨作品同步任务收件箱、无文件作品创建和资源库多关联入口。此批不是自动刮削开放或任何正式环境启用。

- 最终前端完整回归 固定4 workers：113/113文件、750/750测试、0失败，135.80秒；元数据面板定向9/9，最终全量覆盖旧API语言及策略只读和人工顺序编辑；TypeScript及生产构建均通过（已有第三方包警告），未重复累计。
### 资源列表中现有多条媒体关联的明确选择（2027-01-01）

- 基于已验收 `63d64c6` 独立修复资源列表：现有管理员 `POST /api/media/manage/association/files/links` 已按允许路径返回普通 MediaFile↔MediaItem.LibraryId 多行；客户端旧 `Map.set(path,link)` 丢掉同路径前一行。现在仅按本次确切请求路径分组并保留不同LibraryId/ItemId/FileId，重复一致行去重，冲突修订重复不猜测目标；不添加、推导或扩大任何关联。单条保持旧显示、缺失、隐藏及导航/管理hand-off；多条显示数目，打开作品/展示管理前显式选择显示的库ID、作品ID、标题和状态，选择时再核对当前原路径与完整回执身份/版本，沿现有路由/原显示hand-off、原用户写权限；不直接调用展示写API。目录、账号/令牌、刷新改变时清除旧选择。无后端变动、Graph source-link 不被当作新路径授权，无实际播放权限变化、未经现有消费授权的新Graph多库展示仍另行核验。
- 独立Web新增纯分组/精确选择3与实际选择对话框3；定向5文件21/21（含既有association API2、行操作5、ListRows8），0失败，TypeScript、生产build exit0（既有chunk/dashjs提示）。完整Web实际116/116文件755/755，0失败，105.94秒、4workers。独立真实Edge运行实际HomePage和FileAssociationPicker，合成既有API只读响应及目的地stub捕获实际导航/管理hand-off：7/7、15次读取、0业务mutation、0 JS错误。三条同路径同时可见，单条可见直接正确item/file，单条隐藏旧hand-off，多条明确选择第二库准确导航、选择第三库准确原hand-off、深色取消无操作。1440×900资源浅色、选择器浅/深三张真实截图。证据ZIP 151973 bytes、SHA256 `a1e756b79cc4f550de028e3aaf39cf20a517df6805a0267091c98ad996d3ace8`，Library `libfile_fde3_f-32bd2f6109988191b2c1e82bfc33f0c2_3ff19058bffc8191853cb2dd5fdfac3b`；不宣称实际新增Graph关联、真实数据或目的地页面全面验收。临时fixture已移除，无正式服务或远程写入。
- 另按03审查无文件作品创建，当前 `MediaItem.DirectoryPath` 为VFS标准绝对路径的非空string，同库 `(LibraryId,DirectoryPath)` 唯一；既有正常新建通过真实路径选择与文件关联事务。需求明确无路径、无文件，因此不得用空值（同库第二项冲突）、虚拟/伪造路径或绕过关联/主管约束制造作品。后续需独立设计无文件模型及双库迁移，审查扫描/转存/删除/目录唯一和历史消费者，再实现合法手工创建与主管归属；此批不改模型、不创建任何无文件假数据，也不纳入未完成工作。

### 2027-01-01 17:28 · 已验收三批的本地独立综合（待主分支快进）

- 本次以主分支 `63d64c6023515b8a034b5a8c83a6a4e05171c3a3` 为基，仅合入已验收来源优先级 `82f09d2bb7565c03bacf9f78276ff53b7ce790cc`、多库关联选择 `7d2661895986127f461d966372f901da4ebf861f` 与无文件作品 S0 的仅测试/文档演练 `a6b72ac6cde5f9f634212004118312a9cbf771d6`。两次冲突只在本文件追加段，双方全部旧行 UTF-8 核对丢失 0；两处主控 service/endpoint 非重叠自动合并保留原同步资格查询与新 catalog。其他 21 个候选文件 blob 精确继承（来源11、多库7、S0三项）；不合入 S0-b 迁移开发、HLS 拓展或未验候选。综合源码 `7cf7d5029265d2d8d35162403659ac0b20b0cd15`（tree `1af39a9688f055e2dcc0b2590fba267624466a9a`）。
- 精确综合 Windows .NET SDK 10.0.405 Release compile 0 错/29 既有警告，前端实际离线锁定依赖 328 项复用，TypeScript/生产 Vite 构建成功；全 Web 116/116 文件、758/758 用例、0 失败，153.56s（固定 4 workers）。
- 后端分组最终 47 个不同用例通过：PrimaryMetadataApi 9（原首次 8 + 真实 Edge 1 单独复验）、OfficialPrimaryMetadataResolver 1、PrimarySyncTasksApi 2、MediaManagementMigrationApi 4、TaskService 12、StandaloneWorkSchemaRehearsal 3、ResourceWorkGraph 8、SchemaAdoption 8，合成 SQLite 和本地配置/迁移回归；S0 本次 Windows PostgreSQL 仅生成 DDL，既有候选真实 PostgreSQL 演练证据保留但非本次综合实库复测。无最终失败/跳过，不重复累加复跑。
- 真实 Edge 首轮唯一 404 因独立测试进程未显式指定静态产物绝对 `OpenList__DistDir`，纠正后实际读回断言暴露旧 Playwright 1.64.1 `waitForFunction` 异步谓词未 await（本机 coreBundle.js 中 predicate() 返回 Promise 就立即 fulfill），可能提前结束而 Node GET 仍读旧值。只修改该 fixture `9e46556a3fc5ffcb60afc92f61e6e341c9a02c6a`（tree `bcf9761a33d66a66570e3c398bc78b2e07903d23`）：单次原 PUT 等真实同路径响应 200/code200，再以明确 awaited、无缓存 GET 读回原顺序/删除结果（30 秒边界；原 3 次保存与各 check 保留，不重试写入、不改产品）。复验真实 Edge 1/1 38.432s，14 张真实图、66/66 原检查全部通过，包含实际持久化、重新排序、明确删除及人工标题保留。S0 首次证据目录命名未满足原护栏，仅建立合规独立 temp/openlist-standalone-* 目录后 3/3 通过，未改 S0 测试。
- 本批仅独立源码、合成测试及文档，不操作生产数据库、正式服务、主分支或远端。产品无尚未开启的新 S0-b 迁移或新增独立作品入口。

### S0-b 作品来源基础（2027-01-01）

> S0-b 已实现严格目录型来源字段及双提供方加法迁移/接管；实际 Windows 93/93 + 独立 PostgreSQL 8/8。`DirectoryPath` 仍非空、无独立作品业务入口：[S0-b 实施与验收](standalone-work-origin-foundation.md)。


### S0-c1 普通目录消费者（2027-01-01）

已完成普通 scanner/series/Missing typed directory projection，严格保持 WorkOrigin=0；Windows 定向14/14，实际 PG 与全量联合回归待最终阶段。未开放独立无路径作品：[实施记录](standalone-directory-processing-c1.md)。


### S0-c2 普通读取及 DTO 兼容基础（2027-01-01）

普通 MediaItem 投影/CanSeeItem/catalog/keyword/已存在 Graph consumer 明确目录来源；现有授权、DTO、普通无文件与 Missing 保留。Windows 9/9，实际 PG 和联合回归待最终阶段。直接 MediaFile 过滤未改，独立作品仍不可创建：[实施记录](standalone-directory-read-c2.md)。


### S0-c3 既有目录管理和元数据（2027-01-01）

旧目录候选目标与新观察父目录严格分离，普通 Graph/path capture/元数据入口明确目录型；不开放独立作品，无外部实际 source。Windows 定向5/5、真实 PG 和联合回归待最终：[实施记录](standalone-directory-management-c3.md)。


### S0-c4 普通目录备份与删除（2027-01-01）

备份预检/恢复、普通库删除及清理明确目录类型，保留旧历史和邻接库。Windows 合成5/5，真实 PG 待综合回归，独立作品仍关闭。[实施记录](standalone-directory-backup-delete-c4.md)。


### S0-c5 额外根普通目录生产者（2027-01-01）

既有 canonical 索引及清理保留 raw 历史和目录类型；Windows 合成真实API 1/1。独立作品尚未开放。[实施记录](standalone-directory-canonical-c5.md)。


### S1 前置真正独立作品 NULL + 数据库无文件结构（2027-01-01）

注册 dual-provider shape/guard 与旧接管、同版备份；Windows 16/16 定向已通过，真实 PG 独立验收中。无独立业务 API、正式迁移或新授权。[实施记录](standalone-work-no-file-schema-s1a.md)。

S1 前置补验：真实独立 PG3/3，RC23514/RR40001双向竞争终态通过；仅测试严格异常包装修正，正式门仍关闭。

### S1 后台独立无文件作品新建（2027-01-01）

默认关闭的指定管理员、普通私有库显式预览/确认、真实 ItemId+NULL、新建收据及普通索引隔离。Windows合成真实API2项通过，Vue3/3+typecheck/build通过；Edge未启动（OOM），最终综合验收。无File/Unit/Resource/源授权，无正式迁移。[实施记录](standalone-work-metadata-create-s1.md)。

### S2 独立元数据可见性与确切权限配置（2027-01-01）

独立默认关闭的 metadata-only API（5c2301c），当前 S1/Graph 指定管理员、本地会话、明确库和作品双层 ACL、真实 S1 身份和当前版本，精确回执避免旧授权复活；无路径/文件/源或播放授权、不改变普通用户入口。Windows Release 0 错误、定向真实 Kestrel/SQLite 2/2；完整回归、S2 PG、路由库存和 UI/Edge 未执行。S1 人工独立元数据与 offline 专项、S2 独立 UI/图片尚未完成；S3 原文另行设计，本期仍不实现。[实施记录](standalone-work-metadata-read-s2.md)。

### S1 手工元数据编辑与历史、S1/S2 offline 作用域（2027-01-01）

初始人工字段归属、隔离手工 preview/confirm/history、版本与不变收据、真实初始作品历史；S1/S2 非 offline 与 profile revision 检查。Windows Release 0 错误、实际合成 S1 两项/S2 两项共4/4；代码 386fd82。管理界面接入待后续，独立 provider/图片和 S3 正式源未开放，最终综合回归另行。[实施记录](standalone-work-manual-edit-s1.md)。

### S1 独立作品人工编辑及历史管理界面（2027-01-01）

在已有无文件作品面板补人工编辑及历史，独立 capability 默认关闭/旧服务器不显示、未知确认只按原请求重放、隔离四字段与来源权限。精确代码 1ae6541，Vue 定向7/7、TS 通过，真实合成 S1 API 2/2，Release 0错误。未真实 Edge/全量或正式开启。独立 provider/图像及 S2 普通用户新前端仍未开发，S3 不在本期。[实施记录](standalone-work-manual-ui-s1.md)。

### S2 普通用户独立纯元数据候选面板（2027-01-01）

按本轮确认在已选普通私有库增加单独折叠面板，原文未指定具体入口；只消费已核验 S2 metadata-only 列表/精确详情，同账号列表 epoch 和状态撤销，不改变普通列表/汇总/播放/图片/真实权限。精确193187b，前端两文件26/26、TS通过；最终真实 Edge/PG/全量待验。S1 独立provider及图片、S2独立BLOB仍未开放；S3原文明示本期不实现。[实施记录与剩余盘点](standalone-work-metadata-user-ui-s2.md)。

### S1 / SW-05 独立 provider 字段候选离线比较基础（2027-01-01）

仅纯离线字段投影、显式候选及字段选择、人工字段保护、当前版本/重新获取比较，未连接外部或生产服务，未新增管理 API/UI/数据库应用与历史，未开放图片/源。精确源码 14fa560；Release 0错误、离线合成3/3。原普通 authority/EligibleItems、旧手工 ledger 及所有真实授权均不变。真实 provider/SDK transport、独立 receipt/history 和独立 BLOB 均待明确设计，不能标记 SW-05 完成。[实施记录及后续设计](standalone-work-provider-field-planner-s1.md)

### SW-05 真实 provider/独立 BLOB 后续方案设计（2027-01-01）

已只读核对现有 trusted resolver、ordinary DirectoryWork、worker、S1 manual ledger、S2 exact grant、metadata/graph backup guard 与 SDK artwork binding，提交独立后续方案（不是实现）：文本 authority/operation/receipt/history、独立图片对象审批/ACL、恢复/版本/DTO/API/异常/合成验收矩阵，以及当前可继续的安全契约和待评审决策 A1/A2/B。真实 provider、BLOB、真实网络/资产、权限、正式及 S3 仍关闭，未运行新编译/测试。[最小后续设计](standalone-work-provider-asset-next-design.md)

### S1 普通 metadata worker 候选轮转防护补批（2027-01-01）

原候选10刷新位可被后续才拒绝的 standalone 占满；本次在200轮转候选前按明确 DirectoryWork origin 排除，不扩大旧 provider/authority/同步/源权限。源码5afc830；隔离 SQLite/Kestrel 新旧2项 worker 2/2：12个先到 standalone 不占位，普通零文件目录首轮正常 fake provider 刷新、第二轮冷却，standalone 无 operation/revision/asset/file 变化。初轮夹具编译错误修正后 test project Release 0错误；未跑全量回归。SW-05真实 provider/BLOB仍需独立决策 A1/A2/B、S3另行设计。[实施记录](standalone-worker-origin-protection.md)

### 2027-01-01 已实现功能统一回归（进行中）

冻结独立68420d与已推main f2b14df共同祖先a6b72ac，独立综合候选78e9c02/tree96607090，两侧120/120独有文件保持、唯一05追加冲突保全；未改主分支。官方云SDK/PG17.12校验、精确1774blob+mode、Release0错、实际PG16/16并确认关服务。QA-only新增独立Edge真实历史/用户面板夹具a7f9349，仅MJS语法检查，Windows统一回归、真实Edge及S1/S2实际PG业务API仍待验。A1/A2/B与S3另行专项，不计入验收。[完整验收范围、实际证据、待测矩阵、PG fixture最小方案](standalone-integrated-regression-20270101.md)

综合候选 Windows 完整前端验收补记：119/119文件、776/776测试、TS及隔离Vite生产构建全部通过；原始证据见上述统一回归记录，Windows 后端/真实Edge仍待验。

### 独立刮削与图片对象权限专项 · A1.0（候选）

从已验收 aee7f45 单独创建 work/standalone-provider-assets-20270101，原验证分支和 main 保留。A1.0仅未注册的合成文本 authority stamp、read-only fake transport contract 与明确候选/字段/当前scope前后重捕获计划，不写业务、不联系外部、不开放正式权限/图片/源。当前五组新合成fixture源码待定向编译/测试，实际server capture、真实SDK、A2 ledger、B对象权限未实施，详见 standalone-provider-authority-a1-0.md。
A1.0 定向实测：Windows Release 0 错误（77 条既有警告），新增纯合成 pipeline 5/5 + 离线字段 planner 回归 3/3，0 失败/跳过；原验收分支和 main 冻结对象保持。未注册真实 host/route，A1.1/A2/B/S3 未实施。

A1.1 源码候选：未注册服务端只读捕获复用实际现有授权、根与人工历史，严格当前 policy/profile/root / full manual chain，同源 fake host 前后重捕；两项实际隔离 SQLite/Kestrel 合成 fixture 源码准备完成，尚未编译执行。真实 SDK/route、A2 持久化及 B 对象权限继续保持关闭。详见 standalone-provider-authority-a1-1.md。

A1.1 定向实测：Release 0错/77既有警告、真实隔离 SQLite/Kestrel 合成 authority 2/2、新前端无变动、A1.0 原 8/8，0失败/跳过。实际仅只读独立候选与 fake，所有测试进程退出。真实 provider/route/PG A1.1、A2/B/S3 未实现或未验。

A2.0 源码候选：独立 append-only text intent/terminal事件、双库additive迁移/模型与基本backup映射守卫、严格pair/shape/唯一性与非空降级拒绝合成测试。尚未编译或实际SQLite/PG验证；无业务writer/真实host，A2.1/A2.2完整mixed和restore verifier仍待批准及实施，禁止开启。详见 standalone-provider-authority-a2-0.md。

A2.0 Windows定向实测：Release 0错77既有警告，新3/3；实际SQLite双向迁移、唯一/形状/不可变/备份缺失拒绝、原no-file保护和记录保持；SQLite与PG两个EF model snapshot均无pending且全程连接Closed（不等于实际PG）。实际PG和A2.1写账/A2.2 mixed+restore verifier仍待实施/验收。未注册生产writer或route。

A2.0真实双库定向补验：同一Release/15源码及6程序集SHA，SQLite3/3证明（非重复累加）+真实PG17.12 2/2（每方法独立空DB/有限owner、真实additive/非空降级/旧证据restore拒绝）。PID28852/62605已关服三证，24脱敏日志ZIP SHA5E52D0A4F553734DAC80E8C08354CA0B8C3CB651EFA9826E0721DE3CBFA68EB3。仍无实际业务writer/真实provider/route或完整mixed/current item restore；A2.1/A2.2/B/S3未完成。

A2.1a源码候选：独立default-off真实journal在明确同pipeline/一次preview/有序字段/当前A1.1私有core及短事务fence下先提交pending intent，确认fake fresh detail仅成功后可调用，重复/已有receipt/unresolved/失权拒绝；两真实隔离SQLite fixture测试源，尚未编译/实测。无字段应用、terminal、receipt/history/权限写入，A2.1b/A2.2未完成，正式route/SDK仍未注册。详见 standalone-provider-authority-a2-1a.md。

A2.1a Windows实测Release 0错77既有警告，新2+原2真实临时SQLite/Kestrel合成4/4及既有8/8，均通过。pending先提交/无事务才fake fresh detail，重复/失权/已有receipt/unknown拒绝重发且字段/历史/grant不变；所有临时host退出、真实PG与A2.1b/A2.2尚未完成。

A2.1a双库补验：6c3c577 QA-only、SQLite新2/2精确证明后真实PG17.12两合成API2/2，独立DB/有限角色及Npgsql证明、19源码/6程序集SHA一致。持久pending、重复/失权拒绝及原字段历史grant不变；PID28136/56151关停三证。24脱敏日志ZIP SHA71AC40648A1E023E6589A5DDC71EDC300B9970D833C0C91AB7E1177814F57BC3。A2.1b/A2.2仍未实施、无正式开启。

A2.1b独立源码候选：server私有marker的一次性证据与default-off应用runtime、首条真实隔离合成四行Serializable事务（MediaItem+typed revision+GraphReceipt+applied terminal），严格旧人工字段、当前scope/fresh detail与DB持久复读；三项构造测试（四行/旧grant失效、QA拦截器真实SQL后回滚、fresh变化pending），尚未编译/实测，未注册任何真实API/provider/权限，A2.2 mixed/restore/S2新授权不开放。详见 standalone-provider-authority-a2-1b.md。

A2.1b Windows定向实测（2027-01-01 23:46–23:47）：Release0错78警告、真实临时SQLite/Kestrel新3+原4 7/7与原纯8/8，共15/15。四行原子/旧grant失效/旧manual拒绝、真实SQL后未commit故障回滚、fresh变化pending实证；四日志完整且当前测试进程不存在。独立分支不合并新候选（main19c9741）。PG A2.1b与A2.2/B/S3尚未完成，正式入口保持关闭。

A2.1b双库补验：07870e3 QA-only、test-only增量0错18旧警告，SQLite新3/3 proof后真实PG17.12三API3/3（四行/旧grant失效、实际SQL后rollback、fresh变化pending），20源码/6程序集SHA一致、独立有限DB/role及Npgsql证明。PID17988/50994关服三证；30脱敏日志ZIP SHA94CC789E4A9FC2A9E5FCE573183E750BD4D57A6B5E533E2BFCEDEF5E2AD46CEB。A2.2混合和恢复尚未完成、正式保持关闭，main19c9741不动。

A2.2a 首条历史纯 verifier：b24278b，Release 0错77既有警告，真实 SQLite/Kestrel 7/7（首 provider 实际 S1/manual/typed history+receipt+intent/terminal+current 及 detached 负例）、纯 8/8，共15/15，不注册、不授权；新增 QA PG 单例脚本 Plan/AST 通过，尚未实际PG。A2.2b/c restore/S2/后续 mixed writer、B/S3未完成。详 standalone-provider-authority-a2-2a.md。

A2.2a双库补验：735f137 QA-only，test-only增量20.10秒0错18既有警告；SQLite真实1/1精确proof（前轮7中之一），PG17.12真实首链/篡改负例1/1，21源/6程序集+runner SHA一致，独立空DB/有限owner/Npgsql证明；PID8056/53055关闭三证。A2.2b/c、后续mixed manual、B/S3尚未实施，不开启正式入口。

A2.2b1 完整恢复 guard：a149e01，原restore事务/所有旧guard保留；独立首Applied/非Applied隔离链前后当前四字段/owner/rev/真实shape，5个manifest-valid坏archive实际插入后409整事务回滚，正常restore保留并禁旧ACL，pending仍原唯一记录。Windows Release 0错78警告（1新增测试nullable），真实SQLite/Kestrel7/7、纯8/8、既有FullBackup18/18，共33/33。QA-only nullable修正及PG双例脚本Plan/AST通过，待真实SQLite reproof/PG两项；不写终态/epoch，不启用正式provider。详 standalone-provider-authority-a2-2b1.md。

A2.2b1双库补验 a95c99c QA-only：test-only17.31秒0错18既有警告；SQLite2/2精确proof（前7子集），PG17.12首Applied及pending真实恢复2/2，5坏archive/全量成功恢复旧ACL关闭、pending保持。23源/6程序集+runner SHA同一；独立DB/有限owner/Npgsql证明，PID33720/49302关闭三证。b2终态append、b3 epoch、c/S3/B尚未实施，正式入口保持关闭。

A2.2b2 恢复pending append-only superseded：9bd6a12，原完整guard+ACL后同事务，18字段EF模型参数化INSERT、exact双行读回及b1检查、无写业务/GraphReceipt/重派。Windows Release74.66秒0错77旧警告、真实SQLite/Kestrel7/7（SQL后commit前故障、实际回滚、正常唯一终态、重复不增/旧备份409，原5坏archive/ACL保护）、纯8/8、既有FullBackup18/18，共33/33。真实PG双例剧本Plan/AST通过，待下一窗口；b3/c/B/S3未实施，正式能力仍关闭。详standalone-provider-authority-a2-2b2.md。

A2.2b2双库补验12ee5b：test-only18.88秒0错18旧警告，SQLite2/2精确proof(前7子集)，PG17.12真实2/2（SQL后commit前故障rollback、正常superseded/重复不增/旧pending409、首链原ACL/坏archive），23源/6程序集+runner SHA同一、独立空DB有限owner/Npgsql、PID9008/62788关闭三证。b3/c/B/S3待实施，正式保持关闭。

A2.2b3 accepted restore generation：a146f45，实际same concrete gate+stamp全链绑定，成功/失败进入restore均换、Busy不换；独立旧preview零额外fake/no intent，in-flight fake restore后b2 superseded/旧结果不apply。Windows Release105.14秒0错77旧警告、真实SQLite/Kestrel9/9、纯8/8、既有FullBackup18/18，共35/35。PG两个新增fixture脚本Plan/AST通过待独占；c/B/S3与后续mixed未完成，正式仍关。详 standalone-provider-authority-a2-2b3.md。

A2.2b3双库补验0d21bbf：test-only26.66秒0错18旧警告，SQLite2/2 exact（前9子集），PG17.12真实generation/inflight新增2/2，成功/失败恢复、Busy不换、旧preview拒零额外fake、inflight拒旧结果真实双库；同25源/6程序集+runner SHA/独立空DB有限owner/Npgsql。PID21880/61268关闭三证；c及后续专项未完成，正式入口关闭。

A2.2c 旧S2 ACL截止：119d6e4，仅旧管理/用户Capture拒provider或异常混合证据，旧授权重放/精确当前新命令均404、不写新行，合法手工及无provider标志nonapplied/pending原双ACL正常。Windows Release103.78秒0错77旧警告、真实capture9/9、S2 2/2、纯8/8、FullBackup18/18、旧manual2/2、普通兼容1/1，共40/40；PG两个关键fixture剧本Plan/AST通过待独占，B/S3/mixed未完成，不开放正式入口。详standalone-provider-authority-a2-2c.md。

A2.2c双库补验1640206：test-only25.83秒0错18旧警告；SQLite2/2 exact（前40子集），PG17.12真实首provider cutoff/旧合法S2双ACL2/2，27源/6程序集+runner SHA相同，独立空DB有限owner/Npgsql；新/重放旧grant404、合法pending/nonapplied、5独立marker、恢复ACL保护；PID34576/54146关闭三证。A2.2此首链保护及旧授权截止已实证，B/S3/真正mixed manual/真实provider另批，正式保持关闭。

B1.0 受限独立海报 PNG pure managed verifier（4ba0656）：严格 CRC/chunk/zlib/DEFLATE/filters/实际像素/双SHA/预算，首次 CS9110 仅语法修正后真实 Release70.55秒0错73旧警告、纯合成5/5；无注册/数据库/真实图/provider，未做一般PNG或任意fuzz证明。B1.1–3/B2/S3未实施，不继承旧文本grant。详 standalone-provider-asset-b1-0.md。

B1.1a 独立 poster 当前管理员 authority（36f537d）default-off 未注册，真实 strict first provider chain+现有双gate/local admin/owner/member/profile/root/policy/host/epoch，旧Capture/S2不放宽；初次 CS0122 后窄bool facade修复，真实 Release72.18秒0错73旧警告、临时SQLite/Kestrel10/10+纯8+PNG5=23/23。PG exact单例脚本Plan/AST通过待窗；B1.1b批准/descriptor、B1.2–3/B2/S3未实施，未涉及真实provider/资产/正式权限。详 standalone-provider-asset-b1-1a.md。

B1.1a双库补验d154137 QA-only：test-only25.42秒0错18旧警告，SQLite1/1 exact（前23子集）+真实PG17.12独立空DB有限owner/Npgsql1/1，29源/6程序集+runner SHA一致；真实首链/当前scope/篡改拒与零新增权限，PID30288/64477已正常关停并复核三证。B1.1b/B1.2–3/B2/S3仍未实施，正式未开放。

B1.1b 独立一次人工 poster 批准及同scope opaque descriptor/fake PNG内存验证（810fc79）default-off未注册，不真实provider/URL/路径或资产/授权写入；真实Release102.44秒0错77旧警告，临时SQLite/Kestrel11/11+纯8+PNG5=24/24，真实合成fetch7拒1成功、双SHA+独占clean副本、取消/超时/restore epoch保护。PG exact单例脚本AST/Plan通过待窗；B1.2 durable、B1.3管理read/B2用户ACL/S3未实施。详 standalone-provider-asset-b1-1b.md。

B1.1b双库实际补验f0db0d7 QA-only：test-only26.71秒0错18旧警告，SQLite1/1 exact（前24子集）+真实PG17.12独立空DB有限owner/Npgsql1/1，32源/6程序集+runner SHA一致；真实合成一次批准/拒复用/scope/fake PNG/零新资产权限。PID16128/58116正常关停并独立复核三证；B1.2 durable/B1.3/B2/S3未实施，正式未开放。

B1.2a独立海报poster event/object append-only 双模型迁移（e67a34d），真实Release113.70秒0错77旧警告、新schema3/3+旧text3/3+普通primary1/1=7/7，SQLite空Up/Down/Up旧行保留、FK/unique/shape/非空Down拒，PG/SQLite EF模型闭连接无pending；实际PG两schema fixture脚本AST/Plan通过待窗。原旧archive missing_table严格不变，无业务writer/资产read/真实provider/权限；全局/库实际聚合和完整restore仍B1.2c/d，未声明生产可用。详 standalone-provider-asset-b1-2a.md。

B1.2a真实双库精确84f8b0c QA-only复用Release：SQLite3/3 exact（前7子集、双模型闭连接无pending）+官方PG17.12两独立空DB有限owner真实schema2/2，Up/Down/Up旧ordinary行/FK/SQL shape/unique/append-only/非空Down拒，24源/6程序集+runner SHA一致，PID26396/60032正常关停并复核三证。B1.2b–d、真实writer/聚合预算/完整restore、B1.3/B2/S3未开放。

B1.2b独立durable pending（22c5bcd）真实private批准proof/同scope/Serializable和actual commit+独立读回先于唯一fake fetch，跨context unique/unknown不派/坏fetch/恢复代际/取消永久pending隔离，无terminal/object/grant/真实provider。Release80.11秒0错77旧警告、实际capture16/16+纯8+PNG5+schema3=32/32；PG五独立fixture脚本AST/Plan通过待exact运行。B1.2c/d/B1.3/B2/S3未完成，正式关闭。详standalone-provider-asset-b1-2b.md。

B1.2b真实双库精确b06d239：test-only18.09秒0错18旧警告、SQLite5/5 exact（前32子集）+官方PG17.12五独立空DB有限owner真实5/5，39源/6程序集+runner SHA一致；实际commit后未知、跨context unique、坏digest/restore/cancel保持pending、零对象/终态/grant，PID25256/51747正常停并复核三证。B1.2c/d/B1.3/B2/S3及正式权限未开放。

B1.2c1独立合成原子terminal/object writer（6ddbfe9），真实SQL BLOB长度/SUM全局64MiB/库16MiB/单2MiB、preflight+事务分配前预算/同scope+双SHA、两行actual readback/rollback/unknown不重派；真实Release80.90秒0错77旧警告、capture20/20+纯8+PNG5+schema3=36/36。PG4个exact脚本AST/Plan通过待运行；C2大预算/跨库实际并发、d恢复guard、B1.3/B2/S3未完成，无正式provider/读权限。详 standalone-provider-asset-b1-2c1.md。

B1.2c1真实双库exact441268a QA-only：test-only17.82秒0错18旧警告，SQLite4/4（前36子集）+实际PG17.12四独立空DB有限owner真实4/4，40源/6程序集+runner SHA一致，实际atomic两行readback/SQL length SUM/rollback/unknown无重派/超2MiB pending；PID34664/62173已正常停并复核三证。c2真实大聚合及跨库竞态、d恢复守卫与管理read/B2ACL/S3未做，正式权限关闭。

## 2027-01-02 B1.2d0 — 独立poster恢复入口安全限制
- c2容量/并发按用户暂停，不纳入此候选。已通过f47a9fb产品链独立继续d0，仅新表归档有界增量解析、base64实际字节和原SQL硬限；Windows 21/21（2纯边界+1真实合成小图明文/加密恢复坏归档+18旧FullBackup），无真实provider、权限或生产库。PG、d1完整历史和d2pending supersede另列；详见 standalone-provider-asset-b1-2d.md。- d0 双库最终验证：精确SQLite小型合同1/1，官方真实PG17.12独占空库/有限role 1/1，正常/三坏归档及原状态实际通过，own PID/端口关停。QA cb3ffc2；容量与并发仍暂停，d1/d2尚未实现。
## 2027-01-02 B1.2d1 — 独立poster不可逆恢复证据
- 同真实Serializable事务删除前+导入后完整首provider历史锚、事件/对象联合、actual SHA+strict PNG及现存整operation不回滚；Windows合成21/21（新applied/pending两真实、d0一、FullBackup18）。11坏档均实际插入后409 rollback，不重派，无新读取权限。d2待实施，PG待同源精确2；容量并发仍暂停。详见 standalone-provider-asset-b1-2d.md。- d1精确同源SQLite2+真实PG17.12 2/2全部通过，11坏档真实插入后409回滚及已有正常合成first chain/pending保护，专用QA4abd83e，own PID/端口关停证据齐。d2仍待，不执行暂停的c2。
## 2027-01-02 B1.2d2 — 独立poster pending恢复永久隔离
- 同accepted restore真实事务追加唯一superseded且以前11坏档/原状态保护不放宽；Windows22/22小型合成与原FullBackup18，真实SQL后commit前rollback、accepted/Busy/真实旧in-flight安全失效均证实，PG关键2待复证。暂停c2不执行，真实provider和对象读取保持关闭。详见 standalone-provider-asset-b1-2d.md。- d2精确SQLite2/2+真实PG17.12 2/2，pending/epoch实际故障与回滚/永久隔离全部通过，own PID及端口关停三证。QA a0a5983，d0–d2恢复安全闭环限定小合成范围通过；c2暂停，B1.3/B2和正式provider/UI仍待。
## 2027-01-02 B1.3a — 独立管理员只读隔离HTTP，同会话/代次
- 默认off未注册生产，原真实JWT和完整当前scope、exact canonical PNG、安全header、恢复/新会话拒读。首QA默认localhost失败留证，窄更正真实高位后5/5（新HTTP1+4真实恢复小样），PG新HTTP1待复证。非完整管理读生命周期或UI，B2与重新明确读取批准未实现，暂停c2。详见 standalone-provider-asset-b1-3a.md。- B1.3a精确SQLite1/1+真实PG17.12 1/1新HTTP合同通过，关闭隔离DB own PID/端口证据齐；QA e4f1184。原JWT/current epoch同会话有限候选，实际生产Map/DI仍未注册；管理UI、重新读批准、B2待审；暂停c2。
## 2027-01-02 B1.3c1 — Independent fresh poster read approval preparation
- Default-off, not registered, metadata-only Prepare with real scope/epoch, actual SQL length and zero raw BLOB projection, 64 nonce/60s store. Release 0 errors; actual targeted SQLite 4/4 and exact SQLite 1/1 + real PostgreSQL 17.12 1/1 (subset, not additive); product 57b8f61, QA 7071213, own PG PID 24464 and port 49182 shut down. See standalone-provider-asset-b1-3c1.md. No grants/read/production mapping; B1.3c2 Confirm/UI/B2 remain; B1.2c2 capacity/concurrency stays paused.

## 2027-01-02 B1.3c2 — Isolated once-only poster read confirmation
- Default-off, not registered; real JWT/current scope, exact live once-only consumption, actual SQL and canonical BLOB under same lease through flush. Actual Release 0 errors, SQLite 5/5 targeted and exact SQLite 1/1 + real PG17.12 1/1 (subset); product 2ab57d2, QA 2d984ff, own PID36756/port50918 stopped. See standalone-provider-asset-b1-3c2.md. No new grant, write, provider or production registration; management UI and B2 remain; B1.2c2 capacity/concurrency remains paused.

## 2027-01-02 B1.3b0 — Default-closed registered management poster read routes
- Three exact admin-gated/DisableCors routes, default false/actor0/null host, bounded JSON1024 and explicit body nonce. Actual first five passed, old pending initial assertion failed then unchanged single case passed with diagnostic-only augmentation (root cause unresolved), remaining epoch passed; 7 distinct cases each passed. Exact new enabled route SQLite1/1 + PG17.12 1/1, product4ce8c92/QA308eea4, own PID31868/port59781 stopped. See standalone-provider-asset-b1-3b0.md. UI/B2 and production enablement remain; capacity/concurrency B1.2c2 remains paused.

## 2027-01-02 B1.3b1 — Independent temporary management poster UI
- Exact external-facing capability, explicit Prepare/once Confirm, bounded same-origin Blob and revoke on scope/time changes. First UI renderer failure 14/15 retained; fixed keyed render only, Reader4/4 then complete15/15+TS0+production build. Real isolated component Edge4 layouts45/45/16 images, own port52047 shut down. Existing management stylesheet missing in first harness; QA-only import7e01f17 and corrected Edge recapture pending, product c2f5dc4 unchanged. See standalone-provider-asset-b1-3b1.md. B2/production enablement remain; paused DB capacity/concurrency untouched.

- B1.3b1 corrected management SCSS Edge-only repeat45/45/16 new images; port63306 shut down. Direct visual review identified narrow row action clipping despite dialog-width assertion; local responsive visual fix and row geometry verification pending. Product and security unchanged, initial and corrected captures retained.

- B1.3b1 final responsive row correction cc4c9fb, QA cf22bdd: actual Panel5/5+TS+formal production build; real isolated Edge4/49 (row/action containment4 new) and 16 new images, actual narrow/desktop visual review confirms row clipping resolved; loopback64834 stopped. Earlier issues/evidence retained. Management UI remains closed by default; ordinary B2 blocked on independent C mixed-text entitlement, S3 separate, paused capacity/concurrency not run.

## 2027-01-02 P2a - Isolated official text-only SDK fixture boundary
- Product/tests c12d50c: actual compiled manifest/descriptor and synthetic host/authority recapture, bounded projection, typed fail-closed outcomes and once-only explicitly selected fields, no real dispatch or durable write. Release 0 errors, 79 warnings (one test-only new); new5+old8 = 13/13 pure targeted. No DB/PG/browser/provider. See standalone-provider-p2a-sdk-boundary.md. P2b/P3 real host/config and routes remain unimplemented; B2 independent reader ACL blocked, capacity/concurrency paused.

## 2027-01-02 P2b - Actual official SDK host synthetic text fixture
- QA-only 8d3b707, genuine compiled official catalog/host Load/Find/Bind/guard, real lifecycle/drain+old-reference rejection and config re-capture, typed failures/zero artwork/resources. Test-only Release 25.47s, 0 errors; actual new4+old5=9/9; three own PIDs gone and four temp host roots disposed. See standalone-provider-p2b-host-fixture.md. Production unchanged; P2c real nonsecret configuration epoch/independent text adapter and P3 remain open. No provider/credentials/DB/browser/permission. B2 blocked; capacity/concurrency remains paused.

## 2027-01-02 P2c0 - Nonsecret local configuration epoch
- Product b04fcee / exact QA 4e190f7: dual transactional settings mutation triggers on local unexported epoch row, actual nonsecret reader + restore generation/lease, old archive business shape unchanged. First SQLite 2/3 old bare fixture WebdavManagement failure retained; test-only normal existing post-migration compatibility correction. Actual new3+old3+FullBackup18=24/24, exact SQLite3/3 subset + real PostgreSQL17.12 3/3 same 24 sources/7 dependency DLL+runner. PG PID7944/52537 shutdown proven. See standalone-provider-p2c0-config-epoch.md. No provider/credential/real data/authorization; P2c1 host stamp/P2c2 text adapter, P3, B2, S3 remain separate, capacity/concurrency paused.

## 2027-01-02 P2c1 - Independent actual host and nonsecret epoch proof
- Product 0a3829f / QA 2e65818: unregistered async narrow epoch/host proof, fixed scope, double actual capture, store generation/revision latch, transactional snapshot refusal and maintenance restore generation. Actual Release 0 errors; new3 SQLite/real host + old4 + old5=12/12; own PIDs and temp roots closed. Exact PG3 launcher prepared, runtime pending. See standalone-provider-p2c1-host-epoch.md. No credentials/provider/artwork/production authorization; P2c2/P3/B2/S3 separate, capacity/concurrency paused.

- P2c1 exact dual database QA d7653ac: actual SQLite3/3 subset + real PostgreSQL17.12 3/3, same 36 sources/10 dependent DLLs+runner, three fresh independent DB proofs and own PID17156/port59496 closed. Real host/epoch/current stale/recovery behavior verified with offline fake only, no production authorization/provider; see standalone-provider-p2c1-host-epoch.md.

## 2027-01-02 P2c2 - Independent typed text-only SDK adapter
- Product 8c7287f / QA96a88ca: fixed configured decision separate from nonsecret epoch, typed source and actual guarded host private text-only adapter, ≤50 candidates/four fields, authority+epoch recapture, no retry/artwork/real provider. Actual Release 0 errors and new3+old12=15/15; own PID/host dirs/DB closed. Exact PG3 launcher AST/Plan verified, runtime pending. See standalone-provider-p2c2-typed-sdk.md. Real source adapters/P3/B2/S3 separate; capacity/concurrency paused.

## 2027-01-02 18:55-18:57 - User-directed priority and paused scope
- Real provider P2d protocol/credential/outbound integration and S3 resource source/playback linkage newly paused; previous B1.2c2 capacity/concurrency remains paused. No development/testing of these three deferred areas. Existing safety checks stay. Continue independent B2 poster reader authorization and management interaction only, with synthetic/default-off backend. See standalone-deferred-scope-20270102.md. P2c2 existing fake PG contract alone may be verified if separately approved; no real provider.
- P2c2 existing synthetic-only exact dual DB acceptance: clean 20be67a/tree66d253e7, matching product/test + 10 DLLs/runner, SQLite3/3 and actual PostgreSQL17.12 3/3. Three independently restricted empty DB/role proofs; own PID18204/port61718 shut down, listener0/TCP refused. See standalone-provider-p2c2-typed-sdk.md. No actual provider/credentials/outbound/S3 or paused large capacity/concurrency work; B2 independent authorization and management are current priorities.

## 2027-01-02 B2.0a - Independent logical poster reader grant evidence
- Product/tests 384c541: independent logical epoch, exact canonical allow/revoke/restore_revoke chain, immutable first-only poster anchor and independent C text grant scope, bounded canonical digests/UTC/event chain. Actual single-worker Release0 errors/79 existing warnings, pure4/4, no DB/EF/provider/route or new permissions. See standalone-poster-b20a-reader-evidence.md. Mapping/migrations and actual authorization/restore/read remain separate; wait C text reader schema/restore integration. P2d/S3/B1.2c2 remain paused.
