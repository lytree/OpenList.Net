# OpenList.Net 模块化管理与接口统一：实施记录（2026-12-30）

**当前策略（13:31 用户更新）：已经完成迁移且仓库调用均已迁移的旧管理 HTTP 路由直接退役。下方前三批兼容留存是历史记录，第四批为现行规则。**

依据 template 的 LINKAGE-DESIGN.md（8c20e34）与现有 OpenList 媒体后台。资源库、媒体库保持独立；所有管理员配置、入库、关联显示和重联处理由管理后台统一承担。参考 Peach 的产品能力，不复制其代码、文案、资源，也不添加独立 Peach 服务。

## 一、接口风格与兼容规则

- JSON 业务接口沿用 `Resp<T>` 信封（code/message/data），常规业务冲突为 code=409，参数校验为 400，认证与授权保持 ASP.NET Core 原有状态码。客户端统一使用 `frontend/src/api/client.ts` 的 http.get/post 和类型化模块，不直接散布 axios 或字符串拼接。
- 新后台 JSON 操作归 `/api/media/manage/{module}`，明确 admin 策略；模块内一致使用实体 ID、命令 /preview → /confirm、requestId 与 revision。已迁移且仓库调用均已切换的旧管理路径直接退役；公开浏览、个人状态与协议入口保持原路径。不创建第二份处理逻辑。已有 Go CLI、协议、直链、字节流和 JSON 字段保持原样。
- 只读查询不写入，POST 预览不变更源；确认服务端核验计划、挂载代际、文件身份与版本。返回显式 applied/skipped，重复确认复用同一决策，隐藏只是媒体展示，不删除源及观看历史。
- 前台资源库只发起文件级意图；虚拟文件路径通过一次性内存交接，不拼接到新管理路由查询参数，不写本地存储；返回来源保持原有浏览路径。媒体详情仅发起来源修复，管理后台完成操作。

### 第一批：已开发的接口

| 新统一 API（/api/media/manage/association） | 旧兼容 API（/api/media） | 行为 |
|---|---|---|
| POST /files/links | POST /files/links | 批量文件级关联查询 |
| POST /libraries/{id}/selection/preview | 同左 | 生成短期计划、列出不可选原因 |
| POST /libraries/{id}/selection/confirm | 同左 | 确认候选、跨旧新接口复用幂等 |
| POST /files/{id}/display | 同左 | 设置显示/取消显示；保留源与进度 |
| GET /files/{id}/relink/candidates | 同左 | 缺失来源候选，后台完整索引 |

旧版接口保留，既有 DTO、数据库结构不变，无自动迁移。现有媒体命名/扫描规则目前只接收视频文件；图片/音频扩展是后续阶段，不将原型中的展示当作已完成的生产能力。

## 二、模块拆分

| 现有 / 新模块 | 责任 |
|---|---|
| OpenList.Core / CoreNature / Drivers | VFS、驱动、协议和公共 DTO；本轮不动 |
| OpenList.Media.Domain | 媒体与业务领域契约；本轮不加新 schema |
| OpenList.Media/Endpoints/Management/MediaManagementEndpoints.cs | 管理员统一挂载入口，旧 bridge 注册器已移除 |
| MediaBridge.Association.cs | 文件级引用、显示、入库预览确认、来源重联 |
| MediaBridge.Episodes.cs | 剧集缺集、下载及状态查询；原 wire contract 保留 |
| MediaBridge.Governance.cs | 标签建议和库问题列表；原 wire contract 保留 |
| frontend/api/media/association.ts | 专用强类型 API 模块 |
| frontend/composables/mediaManagementIntent.ts | 一次性导航意图、候选库路径匹配 |
| frontend/pages/manage/media/MediaImportWorkbench.tsx | 管理后台实际入库和修复；复用现有强类型客户端、UiCard、UiInput、UiSelect、现有预览弹层 |

保持旧内部类型兼容（partial facade），后续按职责从该门面提取领域服务，不为拆分而增设仅转发的项目。当前项目已有 Server、Media、Media.Domain、Infrastructure 等工程边界；下一步优先收敛跨域管理接口，不重写协议实现。

## 三、阶段与验收

M1：上述关联路由与管理工作台作为第一批。接口兼容回归通过；真实 Edge 测试在新建 SQLite 回环 15347 服务验证资源选中→后台、预览取消无写入、明确确认、返回源目录、隐藏展示保持 fileId 与源字节不变，390/1440 无横向溢出且无页面异常。前端全量测试、三项新定向用例、TypeScript、生产构建通过；后端编译与 MediaBridgeApiTests 通过。
M2：媒体库稳定 ID 多存储根、内容类型/分级/可见性/审核的独立数据结构与 SQLite/PostgreSQL 迁移、目录规则继承和有效权限。沿用现有 LibraryProfile、LibraryFieldValue 和人工锁定机制；新增缺省不自动公开、不自动请求在线源。不得以展示字段代替服务端鉴权。
M3：将 LibraryProfile、MediaOperation、Scan/Scrape、审核、来源修复、清理等工作台以分模块管理接口和真实数据接入统一后台，既有用户可见配置保持兼容。无全覆盖扫描不做缺失清理；物理删除、整理与自动规则须显式范围/预览和审计。
M4：两数据库迁移、授权和信息泄漏矩阵、资源/媒体跨端联验、真实挂载和故障恢复、性能、回滚文档。未测项逐项记录，禁止仅用静态模板宣称验收。

本轮不触碰正式 5244、真实存储媒体或生产配置，不启用付费模型、在线刮削或自动文件整理。所有实际测试使用新建隔离数据库、合成文件及回环服务。

### 第二批：库字段与处理策略统一管理接口

媒体库处理策略页 `/@manage/media-policy` 复用真实 LibraryProfileEditor，在指定库内管理已有字段来源、离线模式、读取偏好、运行、差异与复核；原库列表的字段配置操作跳到该页。现有策略语义、模板字段和后端数据库保持不变。三种新处理模式、库级多根映射、内容分级权限和目录规则仍需 M2 数据及授权设计，不能把现有 Offline 布尔开关等同于三种新模式。

管理员接口统一前缀 `/api/media/manage/profile`，旧 `/api/media` 路径保持相同处理器。`/libraries/{id}/profile|rules|sources`、`/extract/runs|run|preview`、`/fields/import` 与 `/extract/runs/{id}/changes|issues|{action}`、`/extract/issues/{id}/{decision}` 等属于配置与任务模块，全部通过管理员身份和既有版本控制；公开读取 preferences/filters/fields 保持原路径、原单独授权与条目可见性校验，不在管理路径创建匿名别名。前端 `profileContracts.ts` 定义共有字段与偏好契约，`profiles.ts` 使用类型化 HTTP 接口；UI 不再直接拼管理 URL。

本批验收：后端 LibraryProfileApiTests 1/1（新旧别名、提取与回滚），MediaLibraryPrivacyTests 7/7，前端 76 文件、585/585 用例、类型检查及构建通过。真实 Edge 在全新隔离 SQLite 15347 已验证关联完整流程、处理策略页嵌入加载、默认离线模式、加载前后配置一致、390/1440 无页面横溢及零页面异常。后续优先迁移多根与内容分级数据、统一权限过滤，再将其余前台管理员治理动作转到后台。

## 第三批：旧接口兼容层正式分离与迁移清单（2026-12-30）

`src/OpenList.Media/Endpoints/Management/MediaManagementEndpoints.cs` 专门注册新管理 API，`src/OpenList.Media/Endpoints/Legacy/LegacyMediaManagementEndpoints.cs` 独立注册已迁移旧路由。两处只负责映射，关联、字段、清理、复核、标签的业务处理仍归各自模块，避免复制代码、分叉事务或 POST 重定向。新客户端统一切换到新路径；旧客户端仍按原路径直接返回原有 Resp 信封。旧接口不标删除日期，只有完成调用扫描、客户端迁移和兼容验收后才可另行评审移除。

| 模块 | 标准前缀 | 已分离旧方法/路由数 | 新客户端 |
|---|---|---:|---|
| 文件关联 | /api/media/manage/association | 5 | association.ts |
| 库字段配置 | /api/media/manage/profile | 13 | profiles.ts |
| 清理、缺失、重复复核 | /api/media/manage/cleanup | 10 | cleanup.ts |
| 人工元数据复核 | /api/media/manage/review | 3 | review.ts（items.ts 兼容导出） |
| 标签写入 | /api/media/manage/tagging | 5 | tags.ts |
| 合计 | | 36 | |

公开标签查询、公开媒体字段/偏好查询及公开媒体播放仍原路径；不会在管理组重复注册匿名调用。复核队列原显示过滤语义保持一致；清理和关联管理保持完整管理索引范围。新旧入口均校验原业务权限、预览确认、幂等与危险操作保护。后端真实路由表审计逐个断言 36 个标准接口恰有一个对应旧别名且都不匿名，标准组策略为 admin；另在新建 SQLite 核验匿名拒绝、孤儿/重复列表同结果、人工修正及标签创建/批量操作后旧接口读取一致。

此次覆盖 77 个前端测试文件、586/586 用例及 TypeScript/build；后端 11 项定向回归（2 项迁移契约、1 项关联、1 项库字段、7 项媒体可见性）通过。真实 Edge 回环15347新建隔离数据库验证关联/处理策略流程，以及清理/复核/标签页面实际请求标准 URL，创建合成标签后由原标签公开读取接口一致返回。没有执行真实媒体删除或修改正式服务。

后续批次优先迁移媒体库 CRUD 和扫描控制、整理与回收站恢复操作、任务管理、RSS/剧集下载等其余管理员接口；文件门面和公开媒体查询继续原语义。逐批在兼容层登记、客户端转用类型化模块、审计路由权限/可见性/数据一致性后提交。协议、直链、播放字节流与外部客户端依赖接口不要以统一 JSON 管理风格替换。客户端通用 workflow.ts 仅保留未迁移接口的兼容调用，不为新功能扩展字符串式调用。

## 第四批：退役已迁移旧接口（2026-12-30 13:31 用户确认）

旧接口兼容保留策略由用户明确变更：已完成迁移且所有本仓库调用方已经替换的 36 条旧管理路径不再注册，直接使用 `/api/media/manage/{association,profile,cleanup,review,tagging}`。此前第三批的 Legacy 注册层是历史过渡阶段，本批已删除该文件和映射调用。未迁移的媒体库 CRUD、扫描、整理、剧集、任务等既有接口以及公开媒体浏览、标签/字段读取、播放、协议保持当前路径，不做无替代删除。

退役边界按 HTTP 方法判定：公开 `GET /api/media/items/{id}/fields`、`GET /api/media/tags`、`GET /api/media/items/{id}/tags` 保留，旧 `POST` 退役。手工字段编辑使用 `mediaUpdateItemField` 类型化新管理写接口，前端公开字段读取使用独立函数。验证脚本及仓库旧测试调用同步。未匹配的 `/api/media` 请求返回 JSON 404（不返回 SPA HTML）；仅删除 POST 且仍保留 GET 的路径也可能由框架正确返回 405。旧版本客户端如仍调用这些退役接口需要同步更新，此为有意的破坏性 API 变更，当前仅本地工作分支，未替换正式服务。

验收要求：列出36条标准路由仍在且授权 admin、所有对应旧方法不存在、匿名仍拒绝；前端同一调用路径的读取/写入区分；后端集成测试、用户入口实际 Edge 验证。不存在旧注册器或 HTTP 重定向兼容层。后续模块按顺序迁移前端与测试再退役旧路径，不删除尚没有替代的业务能力。

本批已验证：36条新管理路由均存在，旧别名数量0；后端5组19/19、前端77文件586/586、TypeScript及构建通过。真实Edge新建SQLite回环15347验证旧清理读取返回JSON 404、旧标签POST返回404/405且不创建记录、前台手工字段通过新管理写接口保存后公开读取一致，以及既有入库、处理策略、清理、复核、标签流程全通过，零页面异常。仓库旧管理路径仅余退役测试断言。

## 第五批：库管理、系列目录、扫描与整库刮削

- 新管理员组 /api/media/manage/library/libraries 统一 11 条接口：POST 创建、更新、删除；GET/POST 系列目录；POST/GET 扫描、POST 停止、GET 日志；POST 整库刮削与取消。
- 旧同方法接口全部退役；GET /api/media/libraries 与 GET /api/media/libraries/{id} 仍是公开浏览，不改语义。库级扫描状态亦改为管理员专用，避免暴露当前扫描路径。
- 前端媒体库、系列目录、任务中心、缺失审校及库级刮削操作使用新管理接口；脚本与路由库存测试同步。未迁移的跨库任务、条目级刮削、整理、播放协议保持原状。
- 累计 47 条规范管理路由，退役旧别名 47 条（以真实 route endpoint 集合校验），没有兼容副本。本批仍不变更数据库结构、真实索引、源文件或正式服务。
- 本批验收：47 条规范路由与旧 47 路由方法组合零映射通过，匿名扫描状态 401、旧路径 404/405、公开浏览保持；前端 586/586、TypeScript 与生产构建全部通过，隔离 SQLite 的真实 Edge 管理页面改名、扫描、状态日志及源文件字节验证通过。

## 第六批：整理与回收站操作、跨库任务

- 管理员 `/api/media/manage/organize`（11 条）：`GET /libraries/{id}/operations`、`POST /operations/{id}/{action}`、`POST /libraries/{id}/preview`、`GET/POST /libraries/{id}/trash`；批量计划 `POST /libraries/{id}/plan`、列表 `GET /libraries/{id}/batches`、详情 `GET /batches/{id}`、确认/取消/撤销 `POST /batches/{id}/{confirm|cancel|undo}`。
- 管理员 `/api/media/manage/tasks`（4 条）：`GET /scan`、`GET /scrape`、`POST /{taskKey}/cancel`、`POST /{taskKey}/retry`。原刮削状态查询的展示索引过滤不变。
- 前端整理与任务类型化调用分别归 organize.ts 与 tasks.ts；旧 HTTP 方法退役，公开浏览、个人书签（仍为 /api/media/files/{id}/bookmarks）、播放协议不变；移动、回收站、并发和任务控制业务不变，不新建数据库迁移。
- 累计 62 条规范管理路由，按真实路由清单逐一验证旧别名数量为零；回归验证以隔离测试数据库、合成文件为准。

本批云端验收（Windows 暂离线）：基于远端 4843d88，.NET 构建 0 错误；真实路由/权限与退役检查 2/2、整理预览与应用/撤销 5/5、批量整理 14/14、隐私 7/7，共 28/28。前端常规并发首轮出现三项超时/连带选择异常，以两个 worker、15 秒用例超时全量复跑 78 文件 589/589，TypeScript 和生产构建通过。独立 SQLite 回环服务实际返回新回收站配置/清单、任务、整理批次 HTTP 200，退役旧读取 404，访客 401；无真实文件、AI 或外部刮削。浏览器验收脚本已新增，由于云端 Chromium 二进制缺失、Playwright 浏览器官方下载 403 且浏览器无法访问隔离回环，实际 UI 联验待本机补跑，不能计为通过。现有 NuGet 恢复报告两个既有依赖的漏洞警告（Microsoft.Bcl.Cryptography 10.0.2、System.Formats.Cbor 9.0.0），未在本模块变更依赖。

## 第七批：条目刮削与 RSS 订阅管理

- 管理员 `/api/media/manage/scrape` 7 条：GET providers、runs/{key}；POST items（选中批量）、items/{id}/run、items/{id}/files/{fileId}/run、items/{id}/files/{fileId}/enabled、items/{id}/match。刮削源、provider、文件参与开关参数、批次轮询、服务校验均维持。整库刮削仍在库管理组，公开条目/文件读取不变。
- 管理员 `/api/media/manage/rss` 11 条：POST preview；GET/POST subscriptions；GET/PUT/DELETE subscriptions/{id}；POST subscriptions/{id}/check（apply 不变）；GET subscriptions/{id}/candidates；POST candidates/{id}/confirm、download、retry。原 CRUD 动词与试读、确认、下载/重试责任边界不变，不默认启动订阅或下载。
- 前端拆分 scrape.ts 独立类型化调用，RSS 使用已有 rss.ts；将既有 RSS 配置组件移至管理台独立入口 /@manage/media-rss，媒体关注页面仅保留快捷跳转，不内嵌配置；所有已迁移旧 HTTP 方法无别名，保留旧 GET/POST 仅限未迁移或公开/播放业务。管理员 GET 的既有展示索引过滤保持。累计 80 条统一管理路由。本批不变更数据库、文件、真实 RSS 或在线刮削配置。

本批验收（Windows 仍离线，基于第六批 a6164a4 在云端继续）：.NET 编译 0 错误；管理接口与真实路由 3/3、刮削目标 9/9、刮削协调器 13/13、RSS 服务 14/14、RSS 读取器 6/6、媒体隐私 7/7，共 52/52。RSS 集成测试只创建暂停的合成订阅，验证 CRUD、空候选、旧 DELETE 不删除、匿名 401；刮削集成仅验证源清单、参与开关、空批次与无记录轮询，不触发在线刮削。前端 79 文件 591/591，随后新增关注页跳转两例通过，合计 80 文件 593 个独立用例；最新 TypeScript 和生产构建成功。实际回环15347隔离SQLite服务 API-only 验收通过；真实浏览器脚本 verify-management-scrape-rss.mjs 待Windows补跑，不将API-only算作UI验收。未推送或部署。

依赖审计另行处理：NuGet 恢复中，Microsoft.IdentityModel.Tokens 8.23.0 间接引入 Microsoft.Bcl.Cryptography 10.0.2，Fido2 4.2.0 间接引入 System.Formats.Cbor 9.0.0。微软官方拒绝服务公告（https://github.com/advisories/GHSA-jhxf-6qff-p2jg、https://github.com/advisories/GHSA-vmv3-wvjp-wqpj）分别列出 10.0.16 和 9.0.24 为对应修复版本；还需验证发布包实际 .NET runtime 版本。本批不改变依赖或已部署服务。

## 同步远端增量：85084c3

第七批验收后发现远端 main 新增 2 条人工候选审核接口（approve/reject）及来源链、双数据库迁移等功能。已在独立云端工作分支合并该远端提交，保留其全部业务与迁移，唯一冲突为路由库存测试；保持原 80 条迁移和新增 2 条管理接口，共 82 条规范管理路由。新增两条无历史别名，非本批退役的旧接口。合并后须重新执行构建、清单与相关回归。本次不推送远端。

合并后重新验证：.NET 0 错误；管理路由及权限 3/3（82 条规范管理路由且无历史别名），刮削目标 12/12、协调器 13/13、RSS 服务 14/14、RSS 读取器 6/6、媒体隐私 7/7、来源链 30/30、媒体域 21/21、人工复核 3/3，共 109/109；前端全部 80 文件 593/593、TypeScript 与生产构建通过。真实孤立 SQLite 服务的新接口 API-only 再次通过（不访问外部源，不触发下载）。Windows 真实浏览器联验仍待连接，不计入通过。

## 第八批：剧集、治理与目录实体维护

合并远端 c5e088a 的四类媒体库及刮削规则，保留其代码、文档、测试和前一批独立安全补丁。本批没有重写刮削规则或新增持久化数据结构。

- `/api/media/manage/episode` 7 条：缺集、候选搜索、提交/列表/详情/重试与 RSS 补集；保留原拥有者校验、计划选择、重试幂等与 GET 展示过滤。
- `/api/media/manage/governance` 2 条：库问题查询与标签建议/撤销；管理问题清单使用全管理索引。
- `/api/media/manage/catalog` 5 条：人物合并与别名、批量实体归档预览及确认/撤销、派生词项重建。公开人物详情与普通搜索不变。
- 前端对应 `episode.ts`、`governance.ts`、`catalogAdmin.ts`；详情页、人物页、管理条目、问题复核调用新接口。保留原交互确认、分页、证据和请求键；个人播放、收藏与公开浏览路由未迁移。
- 合计 96 条规范管理路由（94 个旧接口已迁移、2 个远端新增审核接口），删除历史别名，保留 admin 策略。尚需 Windows 实际浏览器验证；无真实下载、外部源或生产环境访问。

本批云端验收：合并 c5e088a 后构建 0 errors（26 既有警告）。11 个后端测试类共 118/118：管理真实路由4、关联/补集1、人物归并7、搜索10、剧集3、刮削目标13、命名12、番号域21、来源链30、隐私7、标签10；前端 81 文件 594/594，TypeScript 与生产构建成功。独立实际 Kestrel 15347、全新 SQLite、合成目录验证四类媒体库新增类型、治理问题查询、词项重建、空批次拒绝、缺集错误分支、旧404与匿名401，未做外网搜索或下载，测试进程已停止。新增可复跑 `frontend/scripts/verify-management-governance.mjs`（QA_ISOLATED=1、回环临时端口、合成文件，QA_API_ONLY=1 仅接口）；真实 Windows Edge 补测不能用接口验收代替。本批没有推送或部署。

## 第九批：M2a 附加存储根草稿（基础）

保留远端 64a44a6 固定媒体库刮削来源、混合库自定义规则和对应双库迁移；合并唯一前端冲突为已退役任务接口，保留新字段 scrape_disabled 于规范 tasks.ts，未恢复任何旧 URL。新增三个管理接口（累计 99：94 旧退役、5 新增），仅使附加根草稿可持久化、预览、确认及回滚，无实际多根扫描或权限变化。后续顺序、权限边界与回滚见 [多存储根与内容分级](media-root-rollout.md)。

本批云端验收：SQLite 与 PostgreSQL 17.12 实际增量升级、回退再升级、无迁移历史接管、完整备份与恢复（附加草稿、主根、个人权限、旧记录保留）全部通过，分别完成模型无待迁移变更检查。后端 60/60（草稿 SQLite3/PG1，接管/备份 SQLite8/PG2，管理路由4，刮削目标21，协调器13，隐私7，关联1），最终构建0 errors、23既有警告；前端82文件595/595、TS 与生产构建成功。实际全新 SQLite 15347 与 PostgreSQL 15348 两个 Kestrel 实例均通过管理草稿预览、确认与回执幂等、匿名401、旧路径404、主根不变、媒体条目仍为空、合成文件原内容不变。所有临时服务与数据库进程已停止。Windows 实际 Edge 尚未验收；可复跑 frontend/scripts/verify-root-drafts.mjs，设置 QA_ISOLATED=1 与隔离回环端口、合成管理员密码，不设 QA_API_ONLY 即实际浏览器。附加根未启用，后续真实多根扫描、文件边界、内容分级仍待继续。本批未推送或部署。

## 第十批：M2b.1 根级扫描与覆盖保护

真实扫描服务改用显式固定根计划、根级会话和全根完成证据；保留增量落库及停止行为。附加根草稿仍不进入生产计划，不开启额外扫描或下载。相关扫描边界及后续步骤见 [多存储根与内容分级](media-root-rollout.md)。


M2b.2 同步将现有有效根归属统一到扫描、文件级关联及剧集资源目标检查。父子库采用最长段边界归属，草稿不参与，过期父库入库计划跳过已转归子库的候选；扫描与关联确认共享根归属只读租约，新建/删除库和目标库规则更新在冲突时返回409。无新增 HTTP 路由或数据迁移。

本批最终验收（基于34b7833，远端64a44a6无新变化）：代码59ad0ff及133e85c；最终.NET构建0错误、26既有警告。14类定向后端回归167/167（扫描保护29、关联2、根草稿3、番号域21、剧集3、管理路由4、过滤8、清理27、批量操作8、隐私7、关注/下载模拟15、整理批次14、整理预览5、刮削目标21）。真实全新隔离SQLite与PostgreSQL17.12 Kestrel：父根扫描只索引父库，实际嵌套子库独立扫描，草稿未参与；真实关联预览拒绝父库越界与附加草稿，子库确认入库成功，合成文件字节不变，所有临时进程已停止。脚本 frontend/scripts/verify-root-scan-coverage.mjs 可复跑；没有运行真实站点刮削/下载或访问正式源。前端产品代码没有改动（仅新增后端接口验证 JS），上轮595项前端回归不重复计为本批验收。当前实际多根执行器仅内部合成双根场景验证，生产仅既有主根，附加根仍不启用；Windows真实浏览器6/7/8/M2a待验，本批未推送或部署。

M2b.3a 对已迁移的整理/清理接口补全有效根边界：过期预览、历史跨根文件、回收站与任何实际根或挂载点重叠时禁止操作；共用根解析和租约，保留主根唯一激活及现有独立入口。详见 [media-root-rollout.md](media-root-rollout.md)；RSS/下载/剧集规则和真实界面验证尚未完成。

## 第十二批：M2b.3b-1 剧集目录归并与路径大小写归属

对剧集目录预览/确认/撤销、历史重联及手动关联/展示补齐当前根所有权；禁止大小写等价根新增，扫描和关联不跨嵌套库的大小写别名。保留现有目录规则、条目及文件 ID、观看进度和合法兄弟目录操作，冲突时停止或明确跳过。管理弹窗刷新过期规则并显示本地化提示。最终源提交 `0d1dfba`，16 类回归 196/196，最终补丁 4 类定向复测 42/42；82 文件 596/596 前端测试、TS、生产构建，隔离 SQLite/PostgreSQL 实际接口各通过。无路由/迁移变更、不开放多根。见 [多存储根与内容分级](media-root-rollout.md)，下一步普通/RSS/分集下载持久化目的地授权、任务中心重试/转移与入库回填检查；真实 Windows Edge 仍待。未推送、发版或部署。

## 第十三批：M2b.3b-2A 下载目标授权与任务中心恢复保护

源提交 `eb2f317`：普通/RSS/剧集媒体下载的目标归属以持久任务 payload 记录，下载/转移去重隔离媒体与普通资源任务，真实写入及恢复重新检查根、挂载身份与文件清单。排队/待确认任务保护目标根变更，旧已知媒体任务无授权不自动重新执行；普通下载入库独立核查转移回执和目标库完整扫描。最终构建通过，14 组最终后端 176/176，另 PG 持久预留测试 1/1、SQLite 与 PG 双真实 API 通过，前端复跑 596/596、TS/生产构建通过。Windows Edge 尚待补验。下一步 2B 补 RSS/分集的所有回填证据、待确认与目标恢复人工处理，持久化根版本、覆盖与分级仍需继续。见 [多存储根与内容分级](media-root-rollout.md)。没有新数据库迁移或 HTTP 路由，不激活草稿；未推送、发布、部署。

## 第十四批：M2b.3b-2B 转存回执、下载阶段与入库核验

源提交 `5aba3b1`、`d139b20`；保留远端 ae50b57 更新。普通下载独立显示实际下载/转存/待扫描/入库与任务复核，已知子任务取消针对子任务；RSS 和分集采用持久化原授权、精确逐文件转移回执和后续完整扫描证据，RSS 整理核对源/目标/大小，任何不确定不盲重投。新增原目标复核和前端状态测试，没有新 API 路由或数据库迁移。最终后端 14 组 180/180 项，0 失败、0 跳过；另 PostgreSQL 17.12 实际持久回执 1/1；前端 83 文件 599/599、TypeScript、生产构建、SQLite/PostgreSQL 隔离 Kestrel API 和双 EF 模型检查通过。见 [多存储根与内容分级](media-root-rollout.md)。真实 Windows Edge 仍待、本批不激活附加根、不推送、不发布、不部署。下一步补 RSS 清除父任务后独立子回执的恢复边界，之后实施持久根身份、版本及完整覆盖和权限矩阵，再内容分级。

## 第十五批：M2b.4A 主根身份、版本与 RSS 独立转存恢复

源提交 `8113be3`、`0e6b33a`、`d56761d`。保留已有主根唯一有效来源，持久化不复用身份与有效版本，绑定下载授权、转移回执、完整扫描、管理草稿及关联确认；旧无版本媒体授权待复核，RSS 清除父任务后只恢复可证实原子回执，不重复提交。SQLite/PostgreSQL 增量迁移及遗留结构接管；后端定向 193/193，PG 实际 4/4，双真实隔离 API、双 EF 模型检查通过。前端 TS、生产构建、新根诊断 2/2，全量 600/601，既有任务中心单独复跑 3/3，CI 仍需复核。最低未完成：M2b.4B 持久配置/挂载代际和跨整理/清理/回收站/任务恢复版本边界，完整双根、权限矩阵及 Windows Edge，再内容分级。详见 [多存储根与内容分级](media-root-rollout.md)。

## 第十六批：M2b.4B-1 根级配置摘要与运行代际

基于已正式发布的 v0.17.0（6ed3098），逐根持久完整扫描证明、存储配置与实际挂载对比、运行 epoch/generation、下载授权和普通/RSS/分集入库复核，旧证明为空/旧授权人工核对。双 EF 迁移和备份恢复；Windows 后端 215/215、隔离 SQLite 四组 API/实际 Edge 草稿及两个持久证明查询、PostgreSQL 17.12 实际 4/4 和三组 API 全部通过，双 EF 模型无待变更。正式 v0.17.0 发行后续代码仅在本地独立分支提交。下一步各整理、清理、回收站、批次预览确认及恢复绑定同一根版本，完善禁用挂载历史归属、权限及双根启用保护，后续内容分级。详见 [多存储根与内容分级](media-root-rollout.md)。\n