# OpenList.Net 文件与媒体协同开发手册

> **规划稿 · 2026-12-26**　依据仓库 `49bcf74` 和[项目审计与产品优化路线图](project-audit-and-roadmap-2026-12.md)。适用于服务端、Vue 前端、数据库迁移、测试与发布。本文不代表功能已上线。

首个可独立交付的改动是让不完整扫描停止清理，并让旧清理接口拒绝未经复核的移除。第二步才开放失联记录的分类与确认。之后，文件页、播放页和补集流程都使用同一份文件关联与可用状态。

[任务拆分](#work) · [公共约定](#rules) · [P0 扫描与清理](#protection) · [存储状态](#mount) · [搜索与性能](#search) · [刮削与播放](#play) · [互通与入库](#bridge) · [重联](#relink) · [RSS 与补集](#episodes) · [首页与 P2](#later) · [迁移与回退](#migration) · [验收与交付](#qa)

### 如何使用

- 产品范围以[路线图中的五项决定](project-audit-and-roadmap-2026-12.md#design)和[失联保留规则](project-audit-and-roadmap-2026-12.md#p0)为准。参考项目的取舍和风险证据保留在路线图中。
- 下文标明“现有”的端点和字段可以在基线中查到。其余接口、类型、表列、原因码、任务粒度和发布顺序均为**建议设计**。开发前先以契约测试固定输入输出，再同步服务端与客户端。
- 每行任务可以单独建工单。先读依赖项，再按右栏用例验收。完成后在本文件末尾登记提交、环境和结果，避免修改审计时的事实记录。

<a id="work"></a>

## 1. 任务、依赖与交付顺序

| 工单 | 对应审计或产品决定 | 开发交付物 | 前置条件 | 验收 |
|---|---|---|---|---|
| A1 | 01 扫描保护 | 失败传播、收尾条件、旧清理入口临时保护、回归用例 | 无 | T01–02、T05 的旧接口拒绝场景 |
| A2 | 02 挂载状态 | 运行时快照、挂载代次、存储列表与扫描诊断 | 可与 A1 并行 | T03 |
| A3 | 01 数据保护 | 双库迁移、人工操作证据、失联分类、播放可用性 | A1、A2 | T04、T06、T18 |
| A4 | 01 待确认列表 | 分页复核、逐项提交、旧接口兼容和恢复测试 | A3 | T05–06、T18 |
| B1 | 03、08 搜索 | 索引分发、查询一致性、分组可见性与失败重试 | 独立 | T07–08 |
| B2 | 04 大目录 | 扫描专用目录读取与基准报告 | A1、A2 | T01、T09 |
| B3 | 05 刮削 | 有界分批、原因分类和复核页 | A3 的人工证据约定 | T10 |
| B4 | 06、决定 1 连播 | 共用取址和前后集选择函数 | 独立，合入前接入 A3 | T11 |
| C1 | 决定 2 双向互通 | 批量关联、列表开关、精确定位与返回 | A3 | T12 |
| C2 | 决定 3 手动入库 | 只读预览、范围确认、局部写入 | A3、C1 | T13 |
| C3 | 09 重联 | 失联文件候选、冲突核对与原 ID 恢复 | A4、C1 | T14 |
| D1 | 07 RSS | 就绪时间、扫描批次归属和逐文件核验 | A1–A3 | T15 |
| D2 | 决定 4 手动补集 | 分季缺口、在途核对、手动下载与分步重试 | A3、D1 | T16 |
| E1 | 10、决定 5 首页 | 每批回归、双库恢复、首页与文档核对 | 贯穿各批次 | T17–19 |
| F1–F4 | 11–14 | 独立验证候选能力的收益与成本 | 另行排期 | 见[第 9 节](#later) |

**建议合并顺序**　先交付 A1 的止损修复。若此时尚无法安全判定，暂时禁用孤儿移除并提示原因。A2–A4 连同迁移和恢复演练通过后再开放清理。B、C、D 按依赖逐项发布，任何一项都不得把旧的自动移除逻辑带回。P2 不阻塞前两批。

<a id="rules"></a>

## 2. 工程边界与公共约定

### 2.1 代码责任

| 层 | 修改位置与责任 |
|---|---|
| 存储抽象 | [Core 接口](../src/OpenList.Core/Interfaces/) 定义目录读取结果与挂载快照的只读契约。驱动只报告实际能力，保留不确定状态 |
| 基础设施 | [MountService](../src/OpenList.Infrastructure/Services/MountService.cs#L105-L175) 发布挂载快照。[SearchService](../src/OpenList.Infrastructure/Services/SearchService.cs#L188-L228) 选择查询实现。[MediaModelConfiguration](../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L116-L146) 配置索引与关联 |
| 媒体域 | [Domain](../src/OpenList.Media.Domain/Domain/) 放实体与枚举，[Abstractions](../src/OpenList.Media.Domain/Abstractions/) 放 DTO 和接口。保持无 EF 实现依赖 |
| 用例与 API | [Media 服务](../src/OpenList.Media/Services/) 编排扫描、分类、入库、补集。媒体路由放 [Media 端点](../src/OpenList.Media/Endpoints/)，文件和存储路由放 [Server 端点](../src/OpenList.Server/Endpoints/)。沿用 Minimal API 和手工映射 |
| Vue | [媒体请求层](../frontend/src/api/media/) 维护协议类型，[utils](../frontend/src/utils/) 放纯计算，[页面](../frontend/src/pages/) 处理交互与请求生命周期。复用现有 UI 组件、路由与中英文本 |
| 回归 | [TUnit](../tests/OpenList.Tests/) 验证服务与真实 API，[前端单测与脚本](../frontend/scripts/) 验证界面、跨页和浏览器行为 |

### 2.2 接口与权限

除写出完整路径的端点外，以下路由均以 `/api/media` 为前缀。沿用 [Resp<T>](../src/OpenList.Core/Models/Resp.cs#L6-L46)。同时检查 HTTP 状态和业务 `code`。成功为 200，失败时不能把空 `data` 当作成功空集合。全局 JSON 默认 [camelCase](../src/OpenList.Server/Program.cs#L119)，旧 DTO 上的 [JsonPropertyName](../src/OpenList.Media.Domain/Abstractions/IMediaCleanupService.cs#L65-L83) 原样保留。本文新字段用 camelCase，示例均为传输字段名。

| 调用场景 | 管理员 | 访客 | 系统后台 |
|---|---|---|---|
| 文件浏览和搜索 | 按现有文件规则 | 要求文件入口开放，逐级落实目录密码与隐藏规则 | 按任务范围读取 |
| 媒体浏览和播放 | 已登录 | 要求媒体入口开放且库可见 | 无需模拟用户播放 |
| 文件与媒体互查 | 双侧都能访问 | 双侧都通过才展示。不可见时不返回受限路径、数量或命中依据 | 不提供访客可调用的提权接口 |
| 清理、重联、预览入库、查看任务和补集 | 仅已登录管理员 | 拒绝，界面不渲染操作 | 只执行已授权任务，后台不能替管理员作确认决定 |

复用[媒体路由组](../src/OpenList.Media/Endpoints/MediaEndpoints.cs#L33-L49)、[文件路由组](../src/OpenList.Server/Endpoints/FsEndpoints.cs#L31-L69)及[路由守卫](../frontend/src/router.ts)。跨入口只读查询若开放匿名，服务端显式核验另一组规则。请求中的库 ID、路径与文件 ID 不构成授权。页面隐藏按钮只是交互处理。

### 2.3 变更、并发与错误

1. 先取得 [IOperationMaintenanceGate](../src/OpenList.Core/Interfaces/IOperationMaintenanceGate.cs) 租约，再按库串行执行整库扫描、局部入库、重联和失联移除。现有扫描互斥仅覆盖同库扫描，需抽出共用协调器。恢复库期间拒绝新写入，后台任务等待。按库拆批，避免跨库持锁。
2. 远端读取放在数据库事务外。提交时在短事务内复核记录版本、保护依据、挂载代次和目标占用。收藏、进度、书签与人工修订的写路径也必须参与条目级并发控制。建议共用条目修订号，条件更新失败时回滚该项并重读。仅锁扫描线程无法保护并发收藏。
3. 预览返回不可猜测的 `previewId`，绑定操作者、操作类型、库、选中范围、规则版本、挂载代次与截止时间。清理和重联按行返回 `revision`。服务端保存候选快照，不能信任前端回传的“可清理”标记。重启、恢复或超时后要求重新预览。已提交的长任务按持久化任务 ID 查询。
4. 变更请求带 `requestId`。以操作者、操作和请求 ID 约束重复提交，同 ID 不同内容拒绝。已完成可重放保存的结果，执行中返回原任务。批量写入按行记录结果，意外退出先核对已提交行，禁止无条件重放外部下载或文件动作。
5. 建议将参数错误归入业务码 400，不可见资源 404，维护、占用或预览冲突 409，上游不可用 503。登录失效仍由框架处理。区分 `maintenance`、`library_busy`、`preview_expired`、`target_changed`、`source_unavailable`。可在失败的 `Resp<T>.Fail` 第三个参数放结构化原因，兼容旧接口时保留原消息和响应类型。整批无法执行返回失败，已逐条核验的混合结果返回 200 和逐项状态。
6. 记录任务 ID、库 ID、阶段、结果、原因码和耗时。详细虚拟路径仅用于授权管理界面。日志与诊断包不写目录密码、驱动配置、带签名链接、令牌或下载凭据。所有时点用 UTC，展示时再本地化。

<a id="protection"></a>

## 3. P0 扫描、保留和清理（A1、A3、A4）

### 3.1 先修复两个收尾入口

[WalkAsync](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L90-L131) 遇到非成功响应或无数据时可直接结束当前目录。[增量扫描](../src/OpenList.Media/Services/MediaScanService.cs#L210-L258)和[全量候选写入](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L137-L153)都可以进入 [FinalizeAsync 的移除段](../src/OpenList.Media/Services/MediaLibraryScanner.cs#L456-L484)。改动必须覆盖两个调用点。

| 阶段 | 实现要求 | 失败结果 |
|---|---|---|
| 开始 | 固定库根、过滤规则、已涉及的挂载与代次。用扫描对应的 [MediaOperation.Id](../src/OpenList.Media/Hosting/MediaOperationRecovery.cs#L16-L25) 作 runId，另存启动时间 | 缺少有效来源则失败，虚拟根按子挂载逐个验证 |
| 遍历 | 每个目录返回明确完成证据。校验响应、总数、去重后数量、连续页和结束条件。目录读取失败要向根传播 | 非 200、空载荷、缺页、重复页、数量漂移、子挂载丢失或取消均不能进入缺失判定 |
| 分批写入 | 沿用 FlushAsync 的新增和更新。先检查同路径失联记录的身份。按规则排除的文件单列，不能因过滤变化判丢失 | 已提交批次可保留，下次按路径复核，不重建同一条目 |
| 收尾 | 所有目录完整、来源与规则稳定且未取消时才计算失联差集。按文件归属批量查保护依据。只写分类，不移除行 | 不确定时整轮不确认缺失，不推进 LastScanAt，保留旧关联 |
| 提交 | 成功日志、失联变化、库成功时间同事务提交。Removed 只计实际移除，另记 missingCount、protectedCount、reviewCount | 写入失败回滚收尾，独立记录失败。取消保留 cancelled，重启后的新一轮使用新 runId |

**空目录的边界**　成功返回空内容且总数为零，只能说明驱动报告了空目录。对于会把离线折算为空列表的驱动，要求可验证的挂载身份和可靠的目录读取结果。无法区分时记录 `unverified_empty`，提示检查来源，禁止清理。已存在路径被库规则排除、目录改名、库根切换也不等同物理缺失。

**局部操作**　引入显式 `full` 和 `selection` 范围。只有 full 可提交缺失分类和整库成功时间。PersistAsync 只有候选数组时默认无全库证明。selection 对未选文件没有任何移除权，禁止把局部列表当作全量快照。

### 3.2 状态与数据模型

文件可用性、保护理由、用户保留决定分开保存。一个文件可失联，同时因收藏、人工编辑两种独立理由受到保护。以下为建议逻辑模型，表名遵循现有可配置前缀。

| 对象 | 建议字段或索引 | 约束与升级 |
|---|---|---|
| MediaScanLog 扩展 | RunId、Scope、Coverage、FailureCode、首个失败目录、分类计数，索引 LibraryId + RunId | 历史日志 Coverage 未知，不能据此执行新清理。保留 [TaskId](../src/OpenList.Media.Domain/Domain/MediaLibrary.cs#L87-L110) 原义 |
| MediaFile 扩展 | Availability、MissingSince、LastVerifiedRunId、SourceIdentity、SourceVersion、Revision，索引 ItemId + Availability | 未验证旧记录先沿用现有读取行为。仅确认缺失时标 missing。时间、大小、路径只用于筛选候选 |
| MediaItem 扩展 | Revision、Provenance | 来源取 unknown、automatic、manual。旧库默认 unknown，有确切人工证据可提升为 manual。仅新建且完整记录来源链的自动资料可标 automatic |
| 人工维护证据 | ItemId、可选 FileId、Kind、FieldKey、RecordedAt，按条目查询 | 人工匹配、修改、清空、导入、锁定、自建标签和人工复核与操作同事务记录。保存行为事实，无需复制字段原文。导入指用户维护的资料，不能把每次自动读取提供方数据视作人工确认 |
| 用户选择与执行结果 | 决定对象的类型及 ID、KeepConfirmedAt、RequestId、执行结果与时间 | 条目选择保护整个条目，单文件保留可按文件记录。独立保留决定不可覆盖资料来源。若单独建表，约束对象唯一并随所属数据处理 |
| 任务与执行明细 | 操作类型、用户、RequestId、输入摘要、状态、库、选定对象、结果，唯一键为用户 + 操作 + RequestId | 仅持久化已确认的工作。预览可以短期缓存。任务明细按对象去重，明细与数据库变更一起提交，避免响应丢失后重复执行 |

文件主键和条目主键维持原值。保留[库内目录唯一、文件路径全局唯一](../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L122-L146)约束。查重和重联不能用新文件强行覆盖旧行。若采用扩展表，必须显式检查外键删除行为，尤其是[按文件级联的播放标记](../src/OpenList.Infrastructure/Data/MediaModelConfiguration.cs#L69-L75)。

### 3.3 共用判定器

建议由 `MediaRetentionPolicy` 接收批量读取的只读事实，输出 `availability, disposition, reasons[], allowedActions[]`。扫描、列表、确认提交与旧接口共享同一判定器。文件级检查先于任何级联移除，条目级判定汇总所有文件。

| 顺序 | 事实 | 判定和允许动作 |
|---|---|---|
| 1 | 读取不完整、范围不符、挂载或路径身份变化 | 本轮不产生新失联结论，历史清理候选暂停执行。提示检查来源 |
| 2 | 文件确认为原文件且可读 | available，解除失联并保留原 ID。无清理动作 |
| 3 | 部分分集仍在 | 条目继续可用，缺失文件单独按第 4–6 行分类。禁止按整个条目进入孤儿删除 |
| 4 | 已确认缺失且有有效个人状态、明确手工资料或确认保留决定 | protected，可查看原因、重新关联。普通清理与待确认清理均不得移除 |
| 5 | 缺失且无上述证据，但旧资料是否由人工维护无法判定 | review，默认保留。仅在待确认视图允许明确选择保留或清理 |
| 6 | 完整扫描确认缺失、资料可证明为自动且无个人数据 | eligible，列为可清理。用户确认并通过提交复核后，才移除对应库内记录 |

**检查范围**　条目查收藏、已看、稍后看、评分、标记、备注、有效进度、观看历史和播放列表关系。文件查分集进度、音字幕偏好、书签、时间点标记以及片头片尾。空状态行与自动影片评分本身不触发保留。人工填写后未锁定、刻意清空、人工指定来源也受保护。来源置信度不能证明操作人。具体字段证据见[保护依据](project-audit-and-roadmap-2026-12.md#p0)。

**读取侧必须同步**　详情及管理页显示失联和原因。继续观看、上下集、播放列表、播放解析及外部播放链接跳过不可用文件，保留进度。只缺一集不影响其他集。全部失联时不签发播放地址，提供管理员重联入口。普通访问不泄漏管理原因。独立想看记录和下载历史不能随清理丢失。

### 3.4 端点与交互

| 状态 | 方法与路由 | 行为 |
|---|---|---|
| 现有，扩展 | [POST /libraries/{id}/scan、POST …/scan/stop、GET …/scan、GET …/scan/logs](../src/OpenList.Media/Endpoints/LibraryEndpoints.cs#L40-L58) | 保留 running、completed、cancelled、failed 等状态。进度和日志增加 runId、coverage、failureCode、分类计数。补充只有管理员可见的失败目录 |
| 现有，收紧 | [GET /cleanup/orphans 和 POST /cleanup/orphans/delete](../src/OpenList.Media/Endpoints/CleanupEndpoints.cs#L25-L37) | 保持 [library_id、item_ids 和原响应](../frontend/src/api/media/cleanup.ts#L40-L48)。旧列表只返回整条目 eligible。旧提交逐项重查，只接受明确仍可清理的 ID。若旧返回类型无法表达跳过，整批预检失败拒绝写入，提示刷新 |
| 新增 | GET /cleanup/missing | libraryId、disposition、page、perPage。按库、条目、文件 ID 稳定排序。返回 content、total，每行包含 targetType、targetId、itemId、path、lastVerifiedRunId、reasons、allowedActions |
| 新增 | POST /cleanup/missing/preview | 输入 libraryId、action 和选中的目标。返回 previewId、expiresAt、逐行 revision、可执行数、跳过原因。禁止隐式选择其他分页 |
| 新增 | POST /cleanup/missing/confirm | 只执行预览中明确勾选的行。keep 记录保留，remove 仅清库内记录。返回逐行 kept、removed、skipped、failed 和原因 |

[管理台清理页](../frontend/src/pages/manage/media/MediaCleanup.tsx#L161-L185)增加“待确认 / 受保护 / 可清理”筛选。默认不勾选，跨筛选清空已选项。确认框显示条目数、文件数、保护原因和“仅移除媒体库记录，源文件保持不变”。待确认与可清理分开提交。旧记录选择保留后重启不再询问。重复文件处置、显式删除影片与清空回收站仍走原有独立入口。

**提交样例**　管理员已预览三条来源不明的旧记录，提交时其中一条恢复，一条刚被收藏。下列为建议的请求和响应。

```json
{
  "libraryId": 7,
  "previewId": "preview-example-7",
  "requestId": "request-example-42",
  "action": "remove",
  "targets": [
    {"targetType": "item", "targetId": 31, "revision": 4},
    {"targetType": "item", "targetId": 32, "revision": 8},
    {"targetType": "item", "targetId": 33, "revision": 2}
  ]
}
```

```json
{
  "code": 200,
  "message": "success",
  "data": {
    "removed": 1,
    "skipped": 2,
    "results": [
      {"targetType": "item", "targetId": 31, "status": "skipped", "reason": "file_restored"},
      {"targetType": "item", "targetId": 32, "status": "skipped", "reason": "personal_data_added"},
      {"targetType": "item", "targetId": 33, "status": "removed"}
    ]
  }
}
```

提交时先复读来源与文件，再核对最新保护依据。来源不可读就暂停该范围，有其他修订则跳过对应行。文件级移除只适用于仍有其他可用文件的条目。若会移除最后一个文件，必须改走显式的条目级确认，并复核所有关联。禁止调用驱动删除或回收站 API。

<a id="mount"></a>

## 4. P0 挂载与访问状态（A2）

[现有存储列表和容量接口](../src/OpenList.Server/Endpoints/AdminEndpoints.cs#L31-L55)继续使用。建议新增管理员批量接口 `GET /api/admin/storage/runtime`，一次返回当前存储快照，避免每行主动访问远程盘。

| 维度 | 字段和值 | UI 与扫描决策 |
|---|---|---|
| 配置 | storageId、enabled | 禁用显示“已禁用”，不参与新扫描 |
| 挂载 | mountState 取 pending、mounted、unknown_driver、no_filesystem、failed，另有 generation、changedAt | 仅驱动初始化完成、提供文件系统并成功挂入时显示已挂载。旧代异步结果不得覆盖新配置 |
| 访问 | lastAccessState 取 unknown、ok、failed，附 checkedAt、reasonCode | 已挂载但最近访问失败显示“最近访问失败”。从未访问显示“未验证”，不得据此认定空盘 |

在 [LoadAllAsync、LoadAsync、UnloadAsync](../src/OpenList.Infrastructure/Services/MountService.cs#L105-L175) 记录快照。重载、卸载、替换和路径归属变化更新代次。进程重启后旧代快照无效。虚拟目录应核对扫描范围内所有涉及的配置挂载，特别是未成功出现在 VFS 中的子挂载。扫描前、收尾前和清理确认时均验证。状态表不持久化原始异常和驱动 Addition。

[存储管理页](../frontend/src/pages/manage/storages/Storages.tsx) 分列显示配置、挂载、访问时间和脱敏原因。[媒体库页](../frontend/src/pages/manage/media/MediaLibraries.tsx) 在扫描失败行提供“查看存储”和“重新扫描”。读状态不发起挂载重载。

<a id="search"></a>

## 5. P1 文件搜索与大目录（B1、B2）

### 5.1 索引分发和页面状态

沿用 [GET 或 POST /api/fs/search](../src/OpenList.Server/Endpoints/FsEndpoints.cs#L156-L165) 和 [SearchReq、SearchResp](../src/OpenList.Core/Interfaces/IFileSystemService.cs#L257-L295)。端点继续校验目录访问，将查询交给 `ISearchService.SearchAsync`。实时回退调用原文件服务，防止相互递归。

1. 在索引构建完成时记录已成功覆盖的根路径、深度、代次和完成标志。构建中、失败、清空、恢复、挂载改变或增量更新失败时撤销受影响范围。可先按进程缓存覆盖信息，重启后无证明则实时查询。只有存在有效覆盖且排序、筛选均可表达时才走数据库。
2. `search_index` 非 database、`sort=modified`、只索引一层却请求递归、部分子树不可验证时走实时搜索。数据库故障与授权失败分别处理，禁止用回退绕开权限检查。目录比较须按完整路径段，不能将 /Movies2 计入 /Movies。
3. 两条路径统一关键词转义、大小写、目录与图片筛选、隐藏和密码约束、默认排序与相同值的路径排序。权限与 image_only 过滤先于 total 和分页。保留 scope 的现有语义。SQLite 与 PostgreSQL 分别验证字符匹配、百分号与下划线。无法保持一致时回退。
4. [Search.tsx](../frontend/src/pages/media/Search.tsx#L48-L92) 按文件和媒体分别保存 disabled、loading、ready、failed、内容与请求序号。新关键词使旧响应失效，重试只刷新失败组。所有允许的组都成功且 total 均为零时才显示“无结果”。无权访问的组不请求、不显示计数。

### 5.2 扫描专用目录读取

当前分页入口每页可能重复枚举，见[审计 04](project-audit-and-roadmap-2026-12.md#p1)。从文件服务抽取一次列目录并生成一致快照的内部方法，向扫描端提供项目流或批次及明确的结束标记。保留公开列表分页、驱动排序和访问规则。

- 每目录读取一次。驱动内部可能需要多次远程分页，分别统计“逻辑枚举”和“远端请求”。不承诺每目录只有一次 HTTP 请求。
- 处理视频、NFO、图片后只保留下一步需要的子目录和关联信息，释放父目录完整列表再下钻。索引钩子在成功读取后最多发布一次完整目录更新，失败批次不能发布空目录替换。
- 继续分批写库，支持取消与超时，完整性仍由 A1 判定。暂不引入跨用户全局缓存。用同一夹具对比修改前后的枚举次数、通知数、峰值内存、耗时和库内结果。

<a id="play"></a>

## 6. P1 刮削、播放重试与连播（B3、B4）

### 6.1 刮削队列

[当前整库候选选择](../src/OpenList.Media/Services/MediaMetadataService.cs#L548-L588)需把“读过的候选数”和“已调用提供方的条目数”分开。跑批开始固定候选最大 ID，按 `lastId < Id <= maxId` 分段读取，游标跨过每个已检查条目。沿用 2,000 条执行上限，仅实际尝试的条目消耗额度。每轮结束由下一轮接续未执行候选，避免总是从同一批失败项开始。

| 结果 | 服务端 | [复核页](../frontend/src/pages/manage/media/MediaReview.tsx) |
|---|---|---|
| 无适合的已配置源 | 保留待处理，记录 provider_unavailable，跳过本轮 | 显示待配置，配置后可再试 |
| 已查询但无可靠结果 | 记录 no_match 和来源 | 人工选择匹配并写入人工证据 |
| 请求失败或触发限流 | 按原重试与熔断策略处理，不覆盖用户字段 | 显示失败原因与可重试时间 |
| 成功或取消 | 分别提交已成功项与取消状态，保留未处理队列 | 分列已尝试、跳过、失败与剩余数量 |

复用[现有刮削任务、启动与取消端点](../src/OpenList.Media/Endpoints/ItemEndpoints.cs#L367-L382)。新增计数属于可选响应字段。复核筛选用稳定原因码，不能匹配翻译后的错误字符串。对手填、手动清空、导入、锁定字段按 A3 的来源证据控制自动覆盖。

### 6.2 过期播放地址

将 [ItemDetail](../frontend/src/pages/media/ItemDetail.tsx#L405-L414) 的重新取址行为提取为 composable，由 [PlaylistDetail](../frontend/src/pages/media/PlaylistDetail.tsx#L439-L481) 共用。复用现有取址流程和 [playback/resolve](../src/OpenList.Media/Endpoints/ItemEndpoints.cs#L35-L46)，不长期保存签名 URL。

1. 捕获当前条目 ID、文件 ID、播放列表位置、秒数、播放或暂停状态与请求序号。缓冲只显示等待，明确错误或用户重试才刷新地址。
2. 同一文件同时只保留一次取址。切集、手动换版本、卸载或退出登录时取消旧请求，迟到的响应不能替换当前文件。
3. 加载成功后在可定位时恢复秒数和播放状态。换源过程抑制虚假的 ended 和零进度事件，复用观看会话。失败保留当前位置并显示手动重试，不无限循环。

### 6.3 仅优化现有连播

在 [mediaCatalog.ts](../frontend/src/utils/mediaCatalog.ts) 附近抽取纯函数，输入当前条目有序文件、当前文件 ID 和方向，返回目标文件 ID 或条目边界。详情页、播放列表、上下集按钮、结束事件与下一集提示使用同一计算结果。

1. 先排除不可播放文件。同条目内只有季、集和不同清晰度可可靠识别时才归为同一播放位置。缺少季集、分段、花絮或疑似不同剪辑保留独立位置。不同条目绝不合并。
2. 以组中首个文件的原顺序确定位置，手选版本替换该位置当前代表。即使其他版本不相邻，下一集也从组位置前进。上一集反向计算。条目边界交还原播放列表，队尾正常停止。
3. 例如顺序为 E01 1080p、E02 1080p、E01 4K，明确都属于 S01。手选 E01 4K 后下一集仍为 E02。跳过的文件不写进度，不自动标为已看。保留原整条目已看判定，因此播完主序列也可能尚未显示整条目已看。

本轮不新增版本实体、跨目录归组、分段管理、清晰度自动择优或存储故障切换。

<a id="bridge"></a>

## 7. P1 文件与媒体双向互通（C1–C3）

### 7.1 关联与定位

沿用[单文件定位](../src/OpenList.Media/Endpoints/ItemEndpoints.cs#L49-L83)和[文件路由工具](../frontend/src/utils/mediaLinks.ts)。建议增加以下只读查询。

| 新增端点 | 请求 | 返回与限制 |
|---|---|---|
| POST /files/lookup | paths 为去重的 VFS 绝对路径列表，必要时沿用已有目录访问凭据传递方式 | 每条返回请求路径、可见状态及可选 itemId、fileId、metadataState。对访客隐藏失联原因和管理信息。不可见记录与未命中外观一致 |
| POST /api/fs/locate | path、当前列表的排序、筛选和 per_page | 在相同访问范围和排序下返回 parent、page、目标路径。被筛选排除时提示调整筛选，禁止悄悄更改全局偏好 |

文件侧设置“显示媒体信息”，建议先沿用浏览器偏好并默认开启。关闭后不发列表关联请求，现有单文件预览、续播、书签和库内资料照常。建议每次最多 100 条路径，按当前页或可视范围分块。对文件夹和非视频不作逐行查询。服务端按完整 VFS 路径批查并核对归属，禁止只用文件名。前端按路径合并结果，翻页、切目录、切身份或关闭开关后丢弃过期响应。

| 列表状态 | 管理员动作 | 交互细节 |
|---|---|---|
| 已入库、待刮削 | 查看媒体详情 | 二者均已建立关联，不能再次入库 |
| 未入库 | 预览入库 | 无库时引导配置，不自动建库 |
| 失联或同路径待核对 | 查看关联 | 等待重联，不播放无法确认身份的替代内容 |
| 查询中、请求失败 | 等待或仅重试本批 | 不阻塞文件列表，不把错误标为未入库 |

[文件页](../frontend/src/pages/home/index.tsx#L159-L165) 普通打开仍执行原预览。新行操作进入 `/media/item/{id}?fileId=…` 并高亮目标，默认暂停。从详情反向进入 `/files?path=…&focus=…`，先定位页再滚动高亮，不勾选、不自动打开。两个查询参数为建议实现，需验证登录回跳、刷新和浏览器返回。离开前保存列表搜索词、排序、页码和滚动位置。桌面列表用状态列，网格及手机卡片用短标记和“更多”菜单。

### 7.2 手动预览入库

| 新增端点 | 输入 | 输出 |
|---|---|---|
| POST /imports/preview | paths、可选 libraryId | previewId、expiresAt、候选库、四类计数和首批 rows。行含 rowId、path、status、reason、revision |
| GET /imports/previews/{previewId} | page、perPage、可选 status | 分页显示同一预览快照，过期后重新生成 |
| POST /imports/confirm | previewId、libraryId、requestId、选中行的 rowId 和 revision | 返回 jobId、accepted、skipped 及原因。只允许本次预览中的可新增行 |
| GET /imports/jobs/{jobId} | 当前管理员身份 | 状态、总数、逐项新增或跳过原因，以及成功项的 itemId、fileId |

1. 管理员从文件、目录或多选菜单打开预览。标准化路径并去除重叠选择。单一匹配库预填，嵌套多库须选定并重新计算范围。按路径段判断归属，使用原库根、归组与过滤规则。库外路径仅提供配置入口。
2. 预览只读，分类为可新增、已入库、已排除、需处理。目录读取失败、写入未稳定、冲突和库归属不明均提示原因。示例 6 个视频中 2 个已入库、2 个可新增、1 个花絮排除、1 个写入中，主按钮为“入库 2 个视频”。取消不创建任务、不更改文件与库。
3. 确认后重读文件身份、稳定性、规则与路径占用。只写确认行，可补充其相关本地资料，保护手工字段。与定时扫描相撞则等待或提示刷新，已被收录的行跳过。不得扫除未选条目、推进全库时间或自动移动和改名。
4. 保存已确认选择与执行进度。中断后只恢复尚未完成的原选项。现有 [RestartAsync](../src/OpenList.Media/Hosting/MediaOperationRecovery.cs#L39-L51) 按扫描和刮削分派，增加新任务前必须显式区分类型，未知类型停止并提示，避免被当作刮削重启。也可独立管理入库任务。

不创建新的目录监听或自动规则。已有定时扫描、下载及 RSS 流程仍按各自配置运行。

<a id="relink"></a>

### 7.3 重联失联文件

建议新增 `POST /files/{fileId}/relink/preview` 与 `POST /files/{fileId}/relink/confirm`。预览接受候选路径或用户指定的目标，展示原路径、目标库、大小、版本、身份依据及冲突类型。确认传 previewId、requestId、revision 和选中目标。源身份不可读、目标已有归属或目标路径变化时停止并说明原因。

- 同路径重现须确认稳定来源标识与文件身份。无法验证时显示“待核对”。同名、同大小、文件前缀相同均不足以自动关联。缺乏稳定标识的驱动可由管理员核对后明确确认。
- 先支持同库、未被其他文件记录占用的目标。已入库的目标同时展示两侧条目供核对，不自动删除或合并任何一侧。整目录迁移先预览每条映射，确认全部目标归属与目录唯一性后同事务更新目录和文件路径。单集改动不能改写其他分集路径。
- 提交成功保留原始 itemId、fileId、收藏、时间点与进度，更新可用性并使相关缓存失效。原路径已被其他内容复用时保留冲突提示。跨库迁移和已存在两套个人记录的合并需独立设计，当前流程安全停止。

<a id="episodes"></a>

## 8. P1 RSS 核验与手动补集（D1、D2）

### 8.1 扫描归属与重试

现有 [StartAsync](../src/OpenList.Media/Services/MediaScanService.cs#L59-L69) 对同库已有任务和恢复中均可返回 409。[RSS 候选](../src/OpenList.Media.Domain/Domain/MediaRss.cs#L268-L285) 有稳定计数、ScanPurpose 和 ScanStartedAt。保留这些字段，新增 ReadyAt、ExpectedRunId、下一次核验时间和预期目标文件集合。ReadyAt 取文件稳定且已放到对应阶段目标位置的时刻，整理后进入 verify 要重新计算。

1. 在扫描服务内部提供结构化启动结果，区分 started、already_running、maintenance、failed。结果携带可用的 runId 与开始时间，旧公开接口继续返回兼容响应。RSS 不通过文本解析 409。
2. 保守地要求扫描在就绪之后启动，范围覆盖目标、代次匹配、完整结束且未取消。若同一时间精度不足以证明先后，安排补扫。旧扫描已走过目标目录时，不因其结束就判定新文件已入库。
3. 每库合并等待中的目标。上一轮结束后对本次已就绪集合补扫一次，补扫启动后才就绪的项进入后续批次。维护中延后，失败有限退避，达到重试上限后进入 scan_failed 并允许手动重试。重启后按持久化候选和扫描日志恢复。
4. 按 expectedRunId 和每条预期路径检查实际入库文件与条目。部分命中时只完成已确认项。若目标文件仍未被确认，显示具体原因。禁用按库的“最近一次成功”直接替代候选核验。沿用[既有目标验证](../src/OpenList.Media/Services/MediaRssService.cs#L1348-L1385)。
5. 复用 [RSS 的候选状态](../src/OpenList.Media.Domain/Domain/MediaRss.cs#L88-L132)。提交结果不明先查询下载器或任务中心，下载成功后只补缺失步骤。已整理的文件不得再次移动，已下载的文件不得因核验失败而重下。

### 8.2 按季核对

入口放在剧集详情及现有播放器缺集提示旁。管理员点击“核对缺集”后按条目和季读取库存。只推算已知集号之间或已知首集到最大集号之间的缺口，不外推未知总集数。沿用[播放器缺口算法](../frontend/src/utils/mediaCatalog.ts#L14-L27)的展示上限，完整列表按页获取。季号、集号或关联不可靠时提示人工核对。

| 优先判断 | 界面 | 允许动作 |
|---|---|---|
| 同集任一清晰度可播放 | 已收录 | 播放，不提示缺少其他清晰度 |
| 仅有失联文件或来源不可读 | 失联 / 来源待核对 | 查看原记录、检查挂载、重联，不直接判定缺集 |
| 已有明确关联的下载、整理或扫描任务 | 进行中 / 待核验 / 核验失败 | 打开原任务或仅重试失败阶段 |
| 匹配不明确或多个可能关联 | 待核对 | 展示可见依据，人工选择，不自动提交 |
| 有可用 RSS 候选 | 可确认候选 | 查看候选及目标，确认可能触发下载时在按钮明示 |
| 无库存、无在途、无候选 | 可能缺集 | 预填可编辑关键词，如“海岸 S01E02”。未配置资源搜索时允许复制 |

### 8.3 补集 API 与任务持久化

| 状态与方法 | 用途 | 契约要点 |
|---|---|---|
| GET /api/media/manage/episode/items/{id}/gaps | 管理员核对 | season、page、perPage，返回 episode、state、reason、可选 taskId 和 candidateId。仅查询，不触发下载 |
| 现有 [GET /resource-search](../src/OpenList.Media/Endpoints/ResourceSearchEndpoints.cs#L19-L25) | 手动搜索 | 通过 q 传入可编辑关键词，复用现有资源来源，用户选择后才进入确认 |
| POST /api/media/manage/episode/items/{id}/episode-downloads | 手动确认 | season、episode、libraryId、选中资源引用、版本、工具和 requestId，返回关联 ID、任务 ID 及当前阶段。服务端重新验证资源、目标目录、库存和在途任务 |
| GET /api/media/manage/episode/episode-downloads/{id} 与 POST .../{id}/retry | 查询与重试 | 返回当前阶段及失败原因。重试携带 requestId，恢复原任务的未完成阶段 |
| 现有 [RSS 确认、下载和重试](../src/OpenList.Media/Endpoints/MediaRssEndpoints.cs#L58-L69) | 已有 RSS 候选 | 使用原候选 ID 和原状态机，禁止再建一份普通下载 |

[MediaDownload](../src/OpenList.Media.Domain/Domain/MediaDownload.cs#L37-L56) 具有 WantId，已入库剧集不应伪造想看记录。建议提取共享的下载器提交和查询逻辑，新建分集任务关联，字段包含 LibraryId、ItemId、Season、Episode、ResourceRef、Version、TargetPath、TaskId、Stage、RequestId、ReadyAt、ExpectedRunId。按库、条目、季集和阶段建立查询索引。禁止将带凭据的外链直接作为日志或幂等键。

确认时在同一目标范围串行复核并预留在途任务，先持久化提交意图，再调用下载器。同库同条目同季集已有任务则定位原任务，版本差异提示核对。仅凭片名相同的旧下载不能自动关联。若进程在提交后、写回任务 ID 前退出，先查外部任务，无法判断时请管理员核对。此流程不增加自动追剧、订阅或自动补集。

<a id="later"></a>

## 9. 首页回归与 P2 候选项

**决定 5**　[媒体首页](../frontend/src/pages/media/Home.tsx#L268-L279) 保留继续观看、稍后看、最近入库、最近收藏。延续浏览器内排序与隐藏偏好，空分区和原“查看全部”过滤条件按现有行为回归。筛选预设留在媒体库。不增加动态分区、布局编辑或跨设备同步。失联状态只影响可用性，不能抹掉收藏、进度或用户偏好。

以下每项均为独立验证提案，未纳入 P0、P1 实施承诺。详细参考见[审计 11–14](project-audit-and-roadmap-2026-12.md#p2)。

| 工单 | 验证内容 | 可进入后续排期的证据 |
|---|---|---|
| F1 / 11 任务问题清单 | 汇总扫描、刮削、补集和任务恢复的失败原因，按库与问题类型筛选 | 一条问题能定位到具体文件和原任务，只重试失败步骤，同一失败不会重复显示 |
| F2 / 12 外部播放进度 | 评估 Windows 桌面端托管 mpv，沿用文件级进度与播放会话 | 外部播放退出后网页能续播，失去连接不写零值，不支持回传时明确提示 |
| F3 / 13 云存储扩展 | 对用户实际使用的驱动建立读写、分页、Range、限流、刷新与断连能力矩阵 | 候选驱动通过隔离契约测试与授权实盘验证，报告受限能力和运维成本 |
| F4 / 14 标签建议 | 先验证用户主动发起、预览后采纳的标签建议，记录来源与撤销范围 | 用户拒绝不落库，确认后不改手工资料。外部服务涉及的数据范围和成本单独评审 |

<a id="migration"></a>

## 10. 迁移、兼容、上线与回退

### 10.1 数据库变更清单

| 批次 | 数据变化 | 旧数据策略 |
|---|---|---|
| A1、A2 | 先用失败状态与进程内挂载快照保护数据 | 无需先改旧库即可阻止不确定移除 |
| A3、A4 | 见 3.2 的可用性、扫描证据、人工维护、确认决定、执行结果 | 新列允许未知或安全默认值，旧库只回填确凿证据。无证明的旧失联记录进入待确认 |
| B1、B3 | 首选进程内覆盖证明和既有任务信息。若持久化索引覆盖、刮削游标或原因码则单独迁移 | 重建前走实时查询。无游标时从首个候选开始，不丢弃待处理项 |
| C2、C3 | 持久化已确认选择和执行明细，重联复用原记录 | 未确认预览不恢复为任务，不重写旧文件 ID |
| D1、D2 | RSS 核验批次、就绪时间及分集任务关联 | 旧候选缺证明则重新核验。已有下载不按片名批量猜测季集 |

每次 schema 变更同时更新 EF 实体、配置和两套模型快照。按仓库 [AGENTS.md](../AGENTS.md) 在 Windows PowerShell 中使用各自 provider。下例为首个迁移的**开发命令示例**，模型完成后才执行，生成文件需审查。

```powershell
$previousProvider = $env:OPENLIST_DB_PROVIDER
try {
    $env:OPENLIST_DB_PROVIDER = 'sqlite'
    dotnet ef migrations add MediaRetention --project src/OpenList.Migrations.Sqlite --startup-project src/OpenList.Server
    if ($LASTEXITCODE -ne 0) { throw 'SQLite migration generation failed' }
    $env:OPENLIST_DB_PROVIDER = 'postgres'
    dotnet ef migrations add MediaRetention --project src/OpenList.Migrations.Postgres --startup-project src/OpenList.Server
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL migration generation failed' }
} finally {
    $env:OPENLIST_DB_PROVIDER = $previousProvider
}
```

禁止在 DbInitializer 添加手写建表或改列。检查两套迁移的外键、索引、默认值和已有数据。对早期 EnsureCreated 库单独演练接管，直接核对目标库实际列与已应用迁移。空迁移历史表不能证明升级成功。

### 10.2 分开验证升级与恢复

[BackupSchema](../src/OpenList.Infrastructure/Backup/BackupSchema.cs#L36-L55) 从 EF 模型发现表和列，[FullBackupService](../src/OpenList.Infrastructure/Backup/FullBackupService.cs#L241-L266) 校验 provider、表和列。旧库可迁移，并不保证旧备份能被新版本直接导入。

| 输入 | 处理 | 验证 |
|---|---|---|
| 同 provider 的旧数据库 | 复制到隔离环境，再用新服务运行迁移 | 主键、关联、手工证据、待确认数量、首次写入和首次完整扫描 |
| 同版本新备份 | 同 provider 的空白隔离实例预览后恢复 | 保留决定、书签、分集进度、标签和任务阶段逐项对账，恢复后再新增记录 |
| 旧版完整备份与新结构不匹配 | 保持预检阻断。用匹配旧版本和同 provider 在隔离实例恢复，停旧服务，再按数据库升级路径迁移 | 原库不变，升级成功后生成新版备份并试恢复。禁止跳过结构检查或伪造缺列 |
| 不同 provider 或损坏备份 | 预检拒绝 | 目标库不发生写入 |

完整备份[不含源媒体、缩略图、字幕等磁盘资产](../src/OpenList.Infrastructure/Backup/FullBackupService.cs#L69-L77)。恢复演练禁用对真实盘的外部写入和自动任务，使用替身或只读夹具。单独保留原配置与必要文件。恢复后使旧预览、覆盖证明和挂载快照失效，先核对在途任务再放开后台执行。

### 10.3 发布与回退顺序

1. **发布前**　保存可恢复的版本、配置及同 provider 数据库快照。登记库、条目、文件、收藏、书签、个人状态总数与代表性 ID。准备可在迁移后运行且禁止清理的兼容修复版本。
2. **发布中**　暂停扫描、整理与下载提交，等在途写入结束。先部署兼容旧客户端的服务端，再部署界面。先对一个隔离样本库执行只读预览和完整扫描，核对差异后再开放确认。迁移前后禁止新旧服务并发写同一库。
3. **暂停条件**　不完整扫描出现移除、受保护 ID 消失、重复下载、目标路径误关联、访客可见性回归或恢复失败任一出现，立即停止相关写入及调度，保留日志和故障快照。
4. **回退**　纯界面问题可回退 SPA，保留后端保护。数据结构已升级时优先关闭新入口并向前修复。确需恢复旧版本时先保留升级后新增数据，在隔离库验证配套旧快照及增量处置，获得覆盖确认后再切换。旧版本恢复后继续暂停自动扫描与清理，防止原问题重现。禁止直接对生产库执行破坏性降级。
5. **发布记录**　按 [发布约定](../AGENTS.md) 在实际发版时同步 CHANGELOG 和 Release，明确保护策略、兼容影响、旧备份路径和已验证环境。同步校正 [README 已知边界](../README.md#L233-L241) 中与 S3 直传和实验性 Jellyfin 能力不一致的描述。

<a id="qa"></a>

## 11. 验收与交付（E1）

### 11.1 夹具和证据

用隔离数据库建两个挂载和一个嵌套挂载。分别准备同名《海岸》S01E01、E01 两种清晰度、E03、另一个季的 E01、分段和花絮。另建私有库与受限目录。为失联样本分别设置单一保护理由，避免多个保护条件互相掩盖。故障用可控文件服务、驱动、时间源、下载器和元数据提供方模拟。每轮记录提交号、provider、初始与末尾 ID、状态差异和实际外部调用次数。

以下均为**待执行**用例。每项既要验证用户可见结果，也要检查数据库和外部副作用。

| 用例 | 输入与操作 | 必须满足的结果 |
|---|---|---|
| T01 扫描不完整 | 根或子目录 404、空载荷、第二页失败、重复页、总数漂移、取消、挂载替换 | removed=0，旧 ID、个人数据与成功时间不变，失败可定位。已落库批次重跑不重复 |
| T02 空目录与范围 | 完整空目录、伪成功空盘、规则排除、局部 PersistAsync 分别执行 | 仅有完整证据的全库扫描可产生缺失候选，均不直接移除 |
| T03 挂载 | 成功、禁用、未知驱动、抛错、无文件系统、先成功后离线，另测虚拟根丢子挂载 | 配置、挂载与访问状态区分，旧代结果无效，失败原因无凭据 |
| T04 单一依据 | 分别仅有收藏、已看、备注、稍后看、评分、历史、列表、进度、书签、轨道偏好、片头片尾，另测空状态行 | 每种有效依据单独触发保护，空状态行本身不触发。只有一集失联时其余集可播 |
| T05 并发清理 | 提交第 3.4 节样例，另测旧客户端全选、并发新增书签、来源掉线、超时预览、重复提交 | 样例仅移除 1 项，另 2 项逐条说明原因。无越权移除、无重复写、源文件零变化 |
| T06 人工与旧库 | 分别测试未锁定编辑、明确清空、人工指定、导入、自建标签、锁定、人工复核、来源未知、纯自动资料 | 前七类保护，旧库未知待确认，确认保留后重启不再询问，纯自动且无个人状态可确认清理 |
| T07 索引 | 开关对照、根覆盖不足、递归、同名前缀、图片、排序、特殊字符、受限子目录、清空重建 | 两路径可见集合、顺序、父目录、total 一致。有效索引查询不触发递归列盘 |
| T08 搜索交互 | 媒体先空、文件稍后命中、业务码失败、快速换词、关闭一个访客开关 | 无错误空态，失败组可单独重试，禁用组无请求，迟到响应无效 |
| T09 枚举 | 0、500、501、10,001 项与多层目录，混合 NFO 和封面 | 稳定目录单次逻辑枚举，通知最多一次，无漏项和重复。记录远端请求、内存和耗时差异 |
| T10 刮削 | 仅编号源，前 2,000 条无编号，第 2,001 条可执行，另测取消、限流、补配置 | 首轮尝试可执行项，待配置可筛选，人工字段不变，下一轮不会卡在同一页 |
| T11 播放 | 详情和列表中第 3 集 750 秒链接失效、连续重试、重试中切集，另测相邻和非相邻版本、不同季、分段、队尾 | 回到原文件附近或保持新选择，会话不重复。手选版本保留，同集不重复播，跳过的文件进度不变 |
| T12 双向定位 | 两盘同名、跨页返回、关闭开关、访客组合、隐藏目录及私有库、手机卡片 | 高亮正确文件，无自动播放和误选。关闭后列表关联请求为零，访客看不到受限资源信息 |
| T13 局部入库 | 六文件样例、取消、重复确认、预览后文件变化、并发扫描、嵌套库、任务中断 | 初始可新增 2 项，取消零写入，变化行跳过。恢复只处理原范围，未选记录和全库时间不变 |
| T14 重联 | 外部改名、同名不同内容、多个候选、目标已入库、部分集丢失 | 明确确认后保留原 ID 和个人数据。冲突不覆盖、不自动合并，想看和下载历史仍可用 |
| T15 RSS 时序 | 旧扫描经过目标后两个候选就绪、维护冲突、部分文件缺失、重启 | 同批仅补扫一次，按文件核验，维护等待，已完成下载和移动次数不增加 |
| T16 补集 | 只有 E01、E03，依次模拟失联、在途、候选、无来源、重复确认、提交后崩溃、核验失败 | 仅确认后建任务。未知总集数不外推，不因清晰度报缺集，失败从未完成步骤恢复 |
| T17 首页与路由 | 原有排序与隐藏偏好、空分区、游客、深链刷新、手机与桌面、明暗主题、中英文 | 首页原分区与“查看全部”目标不变，媒体库筛选可用，刷新保留正确入口，无横向溢出 |
| T18 双数据库 | SQLite 与 PostgreSQL 分别验证新库、旧库、历史接管、备份恢复、首写、重扫、结构不匹配 | 迁移后主外键与保留决定一致，恢复可写。错误备份预检不改目标库。模型检查不能替代真实 PostgreSQL |
| T19 工程交付 | 保存后端、前端、E2E 和性能结果，复核能力说明、日志脱敏和版本回退 | 关键用例可独立复现，标明未实测驱动和电视客户端，不把跳过或零测试记为通过 |

### 11.2 开发阶段验证入口

建议先扩展 [MediaCodeDomainTests](../tests/OpenList.Tests/MediaCodeDomainTests.cs#L296-L325)、[MediaCleanupTests](../tests/OpenList.Tests/MediaCleanupTests.cs#L90-L109)、[SearchServiceTests](../tests/OpenList.Tests/SearchServiceTests.cs)、[MediaRssServiceTests](../tests/OpenList.Tests/MediaRssServiceTests.cs#L732-L766) 与 [FullBackupTests](../tests/OpenList.Tests/FullBackupTests.cs#L652-L655)。旧清理用例要改写为“有收藏或文件已恢复时拒绝移除”，并保留确实缺失、无保护且确认后仅删除库内记录的正例。前端扩展 [MediaCleanup.spec.ts](../frontend/src/pages/manage/media/MediaCleanup.spec.ts)、[mediaCatalog.spec.ts](../frontend/src/utils/mediaCatalog.spec.ts) 和 [mediaLinks.spec.ts](../frontend/src/utils/mediaLinks.spec.ts)。

在 Windows 仓库根目录、依赖就绪的隔离开发环境中执行。实际命令应按改动范围选择，示例参照 [CI](../.github/workflows/ci.yml#L65-L105)。本次文档整理未运行这些应用测试。

```powershell
dotnet build OpenList.slnx -c Debug
dotnet test --solution OpenList.slnx -c Debug --no-build --report-trx
pnpm -C frontend typecheck
pnpm -C frontend test
```

若测试桥报告零测试，直接运行 `dotnet tests/OpenList.Tests/bin/Debug/net10.0/OpenList.Tests.dll`，核对实际用例数与退出码。前端按项目锁文件安装依赖，构建和 E2E 在隔离副本中完成，避免清理本地已部署资源。使用 Windows 原生 Git Bash 按 [AGENTS.md](../AGENTS.md) 准备单独端口、数据库、夹具、Edge 及已构建 SPA，再运行 [原有回归轮次](../frontend/scripts/run-regression.sh#L395-L409)。

```bash
bash frontend/scripts/run-regression.sh media media-manage scrape backup phone playlist-queue
```

这些轮次仅覆盖既有流程。新增断连、旧库待确认、关联与入库、补集重试等用例后才可宣称对应需求通过。性能结果按同一机器、同一数据集、冷暖缓存分别记录。以数据库结果一致和枚举次数作为首批硬指标，耗时与内存先保留原始数据再设阈值。

### 11.3 每批完成标准与记录

- [ ] 合并前逐项对应工单和用例，提交可复现的失败样例与修复后结果。
- [ ] API 如有变动，同步 DTO、路由、前端请求层、权限与错误展示，旧客户端通过兼容验证。
- [ ] 涉及数据库时两套迁移与恢复演练完成。涉及外部副作用时核对重复提交和崩溃恢复。
- [ ] 检查真实路径刷新、访客可见范围、手机和桌面、中英文文案及无障碍键盘操作。
- [ ] 记录发布前基线、上线观察结果、异常停止条件和可执行的回退路径。未实测环境明确标注。

| 工单与提交 | 数据库、驱动、客户端 | 用例与证据 | 未验证范围 | 结论 |
|---|---|---|---|---|
| 本次文档整理 | 静态源码与规划核对 | 开发手册与验收设计 | 应用构建、T01–T19、实盘和恢复演练 | 待实施 |
| A1 扫描保护（工作区改动，基线 `49bcf74`） | SQLite 内存库 + 脚本化文件系统替身（未含 PostgreSQL / 真实驱动 / 前端） | `MediaScanProtectionTests`（T01–T02 故障注入、空盘、规则排除、成功扫描不删旧记录）、`MediaCleanupTests`（保留判定与旧接口整批拒绝、来源不可读）、`MediaCodeDomainTests` 扫描中断用例；`dotnet build OpenList.slnx -c Debug` 0 错误 | 未跑 PostgreSQL 实机、真实网盘故障注入、前端与 E2E；T03–T19 属后续批次 | A1 已实现；A2–E1 待实施 |
| A2 挂载状态（工作区改动，基线 `49bcf74`） | SQLite 内存库 + 假驱动/真实 `Local` 驱动 + 内存文件系统（未含 PostgreSQL / 真实网盘 / 浏览器 E2E） | `StorageRuntimeTests`（16 项：T03 成功/禁用/未知驱动/抛错无凭据/超时/无文件系统/先成功后离线/旧代结果失效/虚拟根丢子挂载/扫描拦截）、`MediaCleanupTests` 清理确认来源不可用手工用例、`StorageRuntime.spec.ts` 存储页分列展示；`dotnet build` 0 错误、`pnpm typecheck` 通过 | 未跑 PostgreSQL 实机、真实网盘驱动故障注入、浏览器 E2E | A2 已实现（未改表结构）；A3–E1 待实施 |

### 11.4 实施记录

#### A1 扫描保护（2026-12-26）

- **失败传播**：`MediaLibraryScanner.WalkAsync` 改为返回 `WalkCoverage`（目录数、条目数、规则排除路径），并逐页校验响应、总数、去重数量与分页连续性；非 200 / 空载荷 / 缺页 / 重复页 / 总数漂移都会抛出 `MediaScanIncompleteException`（稳定原因码 + 失败目录），沿递归向根传播。
- **收尾条件**：`MediaScanSession.FinalizeAsync` 引入显式 `ScanScope`（默认 `Selection`）与覆盖证据，**不再自动移除任何文件、条目或个人状态**；只有 `Full` + 完整覆盖时纳入排除路径，失联判定与确认清理留给 A3/A4。`PersistAsync` 默认无全库证明。
- **扫描服务**：`MediaScanService` 对不完整遍历与 `unverified_empty`（整树为空但库内已有记录）按失败收尾：保留已落库批次与旧记录、不推进 `LastScanAt`，日志错误带原因码与失败目录。
- **旧清理入口**：新增 `MediaRetentionPolicy`（可用性 → 个人数据 → 人工资料 → 来源不明/纯自动），批量读取条目/文件级个人数据、人工字段证据与来源推断。`ListOrphansAsync` 只返回 `eligible`；`DeleteOrphansAsync` 逐项重查，只要任一条不可清理即整批 `409` 拒绝且零写入；库根不可访问按 `availability_unknown` 保守处理。
- **已改测试**：`tests/OpenList.Tests/MediaScanProtectionTests.cs`（新增）、`MediaCleanupTests.cs`（按保留规则改写并扩充）、`MediaCodeDomainTests.cs`（扫描中断用例改为断言不再自动移除）。
- **未验证**：PostgreSQL 实机、真实网盘/驱动故障注入、前端与 E2E；A2–E1 尚未开始。

#### A2 挂载状态（2026-12-27）

- **运行时快照**：`MountService` 维护进程内挂载记录（不落库、不含驱动 `Addition` 与原始异常）：配置 `Enabled`、挂载 `MountState`（`pending / mounted / unknown_driver / no_filesystem / failed`）+ `Generation` + `ChangedAt` + `MountReasonCode`、访问 `LastAccessState`（`unknown / ok / failed`）+ `CheckedAt` + `ReasonCode`。失败原因按异常类型/响应码映射为稳定脱敏码（`init_failed / invalid_config / timeout / access_denied / network_error / cancelled / not_found / access_failed`）。新增 `GET /api/admin/storage/runtime`（管理员批量），只读内存快照，不触发加载、重载或远程访问。
- **代次与旧代结果失效**：重载、卸载、替换与路径归属变化都会递增全局代次并重置访问状态；`InitAsync` 完成后在锁内核对记录代次与路径占用，过期结果直接释放驱动，不得覆盖新配置。驱动发现改为只接受带公共无参构造的类型，避免测试/异常程序集干扰解析。
- **访问记录**：`MediaLibraryScanner` 在每次目录读取成功/失败/异常时调用 `MountService.RecordAccess`（记录到实际服务该路径的最长前缀挂载点）；扫描失败写入脱敏原因码，不吞异常。
- **挂载范围核对**：`MountService.CaptureScope` / `ValidateScope` 按扫描根路径核对范围内的已启用配置挂载，虚拟根（`/`）必须核对全部子挂载，缺失即 `submount_missing`；遍历后复核配置集合、代次与路径归属，变化即 `source_changed`，`MediaScanService` 按失败收尾（不推进 `LastScanAt`、保留旧记录）。清理确认（`DeleteOrphansAsync`）同样核对库根范围内挂载，缺失时返回 `409 source_unavailable`。
- **前端**：存储管理页新增配置、挂载、最近访问、脱敏原因四列（读取 `GET /admin/storage/runtime`，不触发重载；禁用显示「已禁用」，从未访问显示「未验证」）；媒体库页扫描失败行提供「查看存储」「重新扫描」按钮；中英文文案同步。
- **测试**：新增 `tests/OpenList.Tests/StorageRuntimeTests.cs`（16 项，覆盖 T03 全场景与扫描/清理拦截）、`MediaCleanupTests.Delete_Orphans_Rejects_When_Source_Mount_Unavailable`、前端 `frontend/src/pages/manage/storages/StoragesRuntime.spec.ts`；`dotnet build OpenList.slnx -c Debug` 0 错误、`pnpm typecheck` 通过。
- **未验证**：PostgreSQL 实机、真实网盘驱动故障注入、浏览器 E2E；A3–E1 尚未开始。

### A3 数据保护实施记录（2026-12-27）

- SQLite 和 PostgreSQL 增加 MediaProtection 迁移。历史来源默认为 unknown，旧文件未核验前仍可播放。人工匹配、复核、清空、导入、字段锁定和标签变更随业务写入保存证据。
- 完整扫描按文件分类，保留原 ID 和个人状态。旧清理入口要求最新日志为成功全库扫描且每个文件的核验批次一致。失联后同路径再次出现时等待身份核验，不能仅凭路径自动恢复。
- 详情页展示失联文件，管理身份可看保护理由。管理台扫描历史展示分类计数。播放取址、续播、播放列表和客户端流接口跳过失联文件。
- 验证通过：Media*Tests 267 项、SchemaAdoptionTests 8 项、FullBackupTests 17 项、LibraryProfileApiTests 1 项、JellyfinClientTests 5 项。另在独立 PostgreSQL 18 实例验证迁移与无历史接管 2 项。前端类型检查及 553 项测试通过。
- 尚未覆盖 PostgreSQL 备份恢复、真实网盘和浏览器端到端。逐项确认保留与清理在 A4，文件身份确认和重联入口在 C3。

### A4–F4 工作区实施与回归（2026-12-27）

详见[功能入口、大目录基准、隔离契约矩阵与验收边界](media-workflow-verification.md)。本轮解决方案构建通过，后端选定测试 222 项、隔离 PostgreSQL 两项、前端 554 项通过。此前“尚未开始”和“未验证”仅描述对应批次当时状态。

| 工单 | 已实现范围 | 尚未闭环 |
|---|---|---|
| A4 | 按库分页、分组复核、预览、逐项保护复查、保留与移除回执、旧接口保护 | 逐行保存点隔离写入冲突已验证。事务级中断仍整批回滚，未穷举并发时序 |
| B1–B4 | 索引分发、覆盖范围持久化、分组搜索重试、扫描专用读取、按 ID 分批、原因记录、播放取址与相邻分集 | Edge 取址失败再重试已通过，未测真实远程性能 |
| C1–C3 | 登录用户文件批量关联、手选文件局部入库、指定目标重联、原 ID 及状态保留 | 已增加目录递归去重、同大小候选排序与定位高亮。Edge 手机视口定位与返回已通过 |
| D1–D2 | 就绪时间与完成批次核验、分季缺集、库内 RSS 候选确认下载与原任务重试 | 已增加独立分集任务表及手动搜索、下载、转存与核验重试。支持按季分页和单条任务查询。隔离模拟提交后丢失任务 ID 并恢复，未对真实下载器断电 |
| E1 | 保留四个分区和浏览器偏好，跳过全失联续播，双库迁移、备份恢复与恢复后首写 | Edge 四分区显隐和排序刷新后保持已验证 |
| F1–F4 | 任务问题筛选、Windows mpv 托管入口、隔离云盘契约、题材标签建议与最近一次撤销 | 问题清单已增加补集和逐页加载。Windows mpv 中断和播完实测通过，云盘仅做隔离契约验证 |
