# OpenList.Net 模块化管理与接口统一：实施记录（2026-12-30）

依据 template 的 LINKAGE-DESIGN.md（8c20e34）与现有 OpenList 媒体后台。资源库、媒体库保持独立；所有管理员配置、入库、关联显示和重联处理由管理后台统一承担。参考 Peach 的产品能力，不复制其代码、文案、资源，也不添加独立 Peach 服务。

## 一、接口风格与兼容规则

- JSON 业务接口沿用 `Resp<T>` 信封（code/message/data），常规业务冲突为 code=409，参数校验为 400，认证与授权保持 ASP.NET Core 原有状态码。客户端统一使用 `frontend/src/api/client.ts` 的 http.get/post 和类型化模块，不直接散布 axios 或字符串拼接。
- 新后台 JSON 操作归 `/api/media/manage/{module}`，明确 admin 策略；模块内一致使用实体 ID、命令 /preview → /confirm、requestId 与 revision。旧 `/api/media/...` 路径作为兼容入口，映射同一处理器和同一幂等/权限/事务语义；不创建第二份处理逻辑。已有 Go CLI、协议、直链、字节流和 JSON 字段保持原样。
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
| OpenList.Media/Endpoints/MediaBridgeEndpoints.cs | 兼容入口单独注册子域 |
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
