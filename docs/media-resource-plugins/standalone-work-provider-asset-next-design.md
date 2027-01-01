# SW-05 后续设计：独立作品 trusted provider 与独立图片对象

状态：设计草案，2027-01-01。基线 5a0309e23bace8fb3d66e05ebcef90e7208eeb72 / tree acd5ad002dc7f33281e87976e277e6d2b2cb313e。本文只给出最小后续接口、权限与验收条件；没有开放功能、添加授权、迁移、调用外部服务或实现真实资产，不改变原 standalone gate 和普通目录路径。真实接入及 BLOB 分两批评审；S3 真片源按原文另行设计。

## 1. 当前事实与冲突

| 现有代码 | 已有保证 | 下一步不得破坏 |
| --- | --- | --- |
| StandaloneWorkEndpoints.AdminAsync、VisibleAdminWorks、CaptureManualAsync | 默认隔离关闭，指定本机管理员与当前会话；由普通非保护私有库、root/profile、创建回执、唯一有效归属/主库关系和无文件、Unit、ResourceLink 等限定 | 不把 root.Path 当成作品路径，不以创建回执或管理员身份推导外部读取权限；无真实账号操作 |
| PrimaryMetadataService.EligibleItems/CaptureAsync、OfficialPrimaryMetadataProviderResolver | 现有 resolver 每次可信 SDK 调用都重取普通 DirectoryWork 当前 authority，校验 policy source、host dispatch 和 provider 配置 | 保持 DirectoryWork-only；不向现有 resolver 注入伪造的目录 identity，不复用普通开放端点、不 fallback |
| PrimaryMetadataWorker.TickAsync/RefreshOneAsync | Tick 从 owner+policy 枚举，RefreshOne 通过普通 Capture 排除无效作品 | 候选准备批可以另外显式过滤 DirectoryWork（保证普通候选行为不变并避免让独立作品进入刷新队列），不能让后台 worker 自动刮削 standalone |
| WorkMetadataRevision/Asset/Operation、PrimaryMetadataConfiguration | revision 由 (ItemId,Revision) 唯一，Asset 由 (ItemId,Revision,Kind) 唯一并依赖对应 revision；Operation 独立 GUID；旧普通 apply 涉及图片、布置同步意图 | 不调用旧 Apply/Refresh/SyncTarget 作为独立 apply，不建立同步目标，不写普通 PosterPath/BackdropPath/TmdbId/Code/MetadataProvider 字段 |
| StandaloneManualMetadataEndpoints | manual owner 字段严格，历史只认 ManualAction 和对应 GraphReceipt，拒绝非 manual revision、资产及 operation | 不能把 provider 变更标记 manual 或把任意普通 history 放行；后续需新类型回执验证器，并兼容旧 manual 记录 |
| StandaloneMetadataEndpoints.Capture/HasEvidence | S2 普通用户同库+work 双层 grant，且绑定 root、profile、item revision、owner/member、库 grant及用户摘要 | 修改元数据产生新 item revision，旧 work 读授权依原设计自然失效；不自动授权或更新旧 grant，不用 S2 文本权限自动取得 BLOB |
| PrimaryMetadataRestoreGuard/ResourceGraphRestoreGuard | 比较历史/资产 bytes digest/operation、保存不可逆回执和 authority；恢复会 supersede pending operation、禁用旧 sync 目标 | 新对象必须加入同等备份证据并作 SQLite/PG 真实验证；旧备份缺失新证据不能抹掉现在记录，恢复不得触发网络或恢复/放大授权 |
| StandaloneProviderCandidateFields | 已实现纯字段投影、指定 source/policy/版本、显式候选/字段选择、手工清空保护，3/3 | 只做比较，不是可持久化事务、权限或真实 transport；后续调用者不可用 proposal 来代替服务器当前 authority |

## 2. 文本 provider 最小闭环（待评审 A）

### 2.1 入口与 trusted host

- 新独立运行时 gate 的缺省/旧服务均关闭，只有明确隔离接受环境且 S1 与 primary 的既有隔离 gate、当前指定管理员、环回和同会话 proof 都有效时才考虑打开文本能力。只在当前管理员有当前普通私有主库权限且有有效创建/历史证明时进行管理捕获；对所有输入同一条约束，不存在普通用户 provider 接口。
- 使用目前 PrimaryMetadataPolicy 的 exact revision+digest、明确配置 source、language，拒绝缺 policy、未知/重复 source、配置或插件状态变更。独立 provider 即使 ordinary policy 为 automatic/confirm_first，也一律人工搜索、人工候选、手工选择、人工最终确认；创建/读列表/读历史/恢复永不触发 provider。不能用客户端给的 URL、key、provider settings、路径、外部 ID 或普通 grant 当授权。
- 独立 authority context 提案字段：当前 actorId + actor/token digest（不保存明文 token）、libraryId/owner、rootIdentity+rootVersion+canonical root 配置 digest、profileRevision、itemId+birth/created UTC timestamp、origin=Standalone、itemRevision、ownershipRevision、membershipRevision、policyRevision+policyDigest、historyRevision、metadata/owners digest，另含当前受支持 source/instance/config 摘要。每次允许的 SDK 请求前后独立重捕获，信任由服务器做，不能直接接受客户端 stamp。网络期间不持有 DB transaction；先后均短持 maintenance->root read->library lease，apply 时再按原锁次序获得并回验。
- 仅经审核确认的独立 resolver/受信 official host binding 与当前 provider 配置，沿用官方只读搜索/详情契约，明确关闭图片请求。现有 OfficialPrimaryMetadataProviderResolver 保持普通 DirectoryWork-only；独立 resolver 上线以前仍关闭真实 provider。先以隔离 fake HTTP transport 证明当前 authority 且请求计数正确，不使用真实凭证/外部站点。对未知 provider/类型组合、SDK 停止、时间超限一律失败关闭，不切换 source、无自动重试。
- 决策 A1：是否批准上述专属 authority + 受信 SDK binding，具体支持源和隔离 host 的当前资格。仅已有 S1 管理权/S2 元数据读权限不自动批准真实外部操作。

### 2.2 DTO/API 和人工步骤（建议，不是已存在端点）

统一在现有管理地址 /api/media/manage/standalone-works/libraries/{libraryId}/works/{itemId}/metadata/provider 下新增独立子路由，当前实现仍不注册：
- 能力：现有 standalone 管理 capability 仅对当前管理员返回新增 providerFieldsEnabled（缺省 false）；不返回凭证/secret。独立 GET policy view 只投影已允许 source alias/语言/revision，不新增 provider 配置入口。
- POST /search：请求 {expectedItemRevision,expectedPolicyRevision,source}；只用当前作品人工标题/年份/类型进行查询。返回短时 server searchId、expiresAt、最多50个候选 {id,title,originalTitle,year,overview}；不包含图像、图片 ticket/URL、person、路径、源、评分、原始 provider JSON 或任意授权。候选 id 只能为已选 source 的受控标识，不允许客户端传任意额外 ID/URL。
- POST /preview：{searchId,candidateId} 必须当次同会话同作品候选；重新查详情并核对 source/ID/current stamp，返回 operationId、expiresAt、对照 current/proposed、protectedFields、availableFields，未确认不改变 MediaItem。失效后重做明确搜索。
- POST /confirm：{operationId,requestId,selectedFields,expectedItemRevision}，字段集合明确、非空、去重、仅批准的未保护字段；当次当前同源同 ID 新详情投影和原候选必须精确相同，变则409要求重新比较。成功 {work,historyRevision,changedFields,fileCount:0,sourceGrant:false}；未知 outcome 只接受原 operationId/requestId 和完全相同选择，查权威结果，不自动生成新请求 ID，不重发真实 provider 操作。异会话/旧 revision 不能读回此前结果。
- GET /history：继续现有管理 history 当前权限和分页，返回初始创建、当下已验证字段、来源/变更字段/前后 revision/记录时间和已公开审计状态。provider 凭证/ticket/URL/路径/原始响应、未确认的候选及会话摘要不对外返回。S2 用户 DTO 只允许实际元数据值，绝不暴露外部候选或历史。
- 通用反馈：400 无效参数/未知字段，403 gate/当前授权关闭，404 不可见或不可用的库/作品/对象，409 authority、revision、候选变更或重复确认冲突，429 来源限流，502/503 插件/网络/维护忙或结果未知；统一 Resp envelope，避免 raw exception、provider URL/路径/ID 枚举或 token。旧端/403/404立即收起操作面板，页面的 account/library/item 变化同步取消并清理候选，不触发重试。

### 2.3 事务、provenance 和历史互通（待决策 A2）

建议沿用已有不可变 WorkMetadataRevision 作为同一作品统一历史序列，保留现有 manual revision 和原始 create receipt；为独立 provider 操作增加明确类型/隔离记录（独立 operation 表，或在全面审查普通查询/恢复/并发后明确判别字段），不要默认塞入旧普通 WorkMetadataOperation。provider snapshot 建议 version/kind、source alias、受控外部 identity、priorItemRevision、resultItemRevision、changedFields、当前实际字段及 owner map、candidateDigest、authority/policy/member/root 摘要与 request/operationId；实际 snapshot 有长度约束，GraphReceipt 只存最小摘要/ID、符合现有8192限额，不存 raw providers/票据/图像。

- operation 一次性随机 GUID，候选/preview 有限容量、5分钟 TTL（UTC+monotonic）；搜索及未提交 preview 不能成为授权或可重放写意图。服务器 session/actor 绑定、唯一请求/操作消耗、明确字段和候选 digest。正式记录若不只是内存，需明示状态 pending/applied/rejected/superseded/unknown and revision，恢复后所有非终态失效，不自动继续；未知结果读回精确 receipt，不能再次出站。
- 最小应用策略只填真正为空且无人工 owner 的 original_title/year/overview；title 人工不可覆写，人工此前明确清空仍保留 manual owner，不能填回。provider 无值不擦除，未选择字段不改，候选变化要求再确认，不自动更新其旧已填字段。记录受控 provider 来源而非冒记 manual；之后明确手工编辑可覆盖 provider 值并提升为 manual，原 snapshot 不改；区分无来源、人工空值、provider来源和 provider 旧值。不改变 type/createdAt/WorkOrigin/DirectoryPath、media source、任何 file/unit 或普通 fingerprint。
- 持锁按现有 maintenance->root->library 顺序，Serializable 事务再 capture + 条件 row write fence：owner/member/policy/item/operation rev。验证精确当前会话、库 root/profile 与历史连续性；使用唯一索引保证操作只消耗一次，原 requestId 语义明确。MediaItem 字段+revision、WorkMetadataRevision、operation terminal、GraphReceipt 同事务提交；失败无部分写。重放先验证当前 authority、当前确切结果、receipt/历史摘要/当前相同 result item revision，再返回，否则明确需审核。禁止复用旧普通 apply 或迁移已有授权。
- 旧 manual 历史验证保持逐记录；新增 v1 provider snapshot 验证器必须验证 origin、source、scope、receipt、prior/result item revision 以及前后 owner map。完整 chain 以 S1 创建证明为根，按顺序、同库/ItemId/birth、rev 连续，无重复/断链/未知来源、快照摘要与当前字段一致才可供混合历史读写。旧纯 manual 路径及原记录不改。仅查询旧 history 或名字相同的 provider 不能放行；S2 用户读已有文本权限之外，新混合历史数据需验证链，任何损坏关闭；metadata revision 变化后旧 exact work grant 仍失效，不自动重授。
- 恢复：先明确哪些新 operation/evidence 表纳入 FullBackupService guard。现有 PrimaryMetadataRestoreGuard/ResourceGraphRestoreGuard 在 restore 前 capture 和 post-restore verify，不足以自动证明新增表。扩展不可逆证据、同一当前 metadata field/owner/asset digest、恢复代次/epoch；非终态 supersede，关闭独立 gate，旧备份缺真实 provider 记录/操作/历史或回滚 current item/owner/grant 必须拒绝，原有旧目录备份仍兼容。SQLite/PG 正常恢复、旧档损坏和跨 provider 恢复需要隔离真数据库测试。

## 3. 独立 BLOB 最小闭环（单独待评审 B，依赖 A）

- 现有 WorkMetadataAsset 独立 BLOB、关联 revision、kind，历史 bytes digest 已有备份 guard；但普通 AssetAsync 以普通 authority 和 latest-by-kind 读取，不能用来显示 standalone。新对象 ACL、data provenance、current revision 与不可逆证据先评审。候选/字段 API 永远不含原 URL、图片 ticket、provider host、路径或客户任意 ID。当前未建立新对象授权；文本能力不隐式增加图片请求。
- 只在独立 BLOB gate 明确隔离打开、A 已验证且管理员对当前精确作品、源配置/host/权限仍有 current authority，管理员另行显式选择所要批准的具体作品 poster/backdrop（首版建议只 poster）。不能从背景/候选搜索、预览、创建、文本确认、恢复或用户浏览触发图片访问。官方 SDK artwork ticket 只在当前 fresh detail binding 内用，不能持久化、暴露、接受外部 URL、从普通路径取图或扩大到 person、file/source。
- 建议资产验收首版仅 PNG：限16MiB以内且受单次总预算/超时限制，严格内容类型+解码验证（不仅只检查魔数，明确最大像素、宽高、压缩文件大小，限制解压资源），只接收已获准的同源同 detail 的内容，重新验身份/描述与配置；保存 bytes、SHA256、MIME、kind、metadata revision、绑定 source/provenance/authority 与收到时间。过限、SVG/HTML/未知 MIME、截断、坏 digest、描述变更、网络异常或权限变化全部拒绝，不回退、不写路径、不发放播放/下载权。PNG fixture 与 decoder/bounds 的选择需事先评审，不把现有 DetectImage 等同安全解码。
- 持久化推荐借现有 asset relation + 明确 standalone 类型/receipt，或专门资产表后同等 guard（待设计选择）；必须关联同作品确切成功 revision、独立资产批准 receipt、可证明当前活跃对象版本，不以旧 asset latest-by-kind 或孤立 bytes 推导权限。更新图片也要保留历史并明确 item revision/读权限失效策略；不能自动为当前文本 revision 继承旧图。旧图对象需要重新确认当前对象授权，否则默认隐藏。不要添加存储目录或源文件关联。
- 管理读路径候选：/api/media/manage/standalone-works/libraries/{libraryId}/works/{itemId}/metadata/assets/{revision}/{kind}，只读且 current authority/精确对象/receipt、内容类型+bytes digest/限额复验。普通用户路径候选：/api/media/standalone-metadata/libraries/{libraryId}/works/{itemId}/assets/{revision}/{kind}，但**首次只实现管理 read**，普通用户必须另外证明 S2 当前双层 grant+专门对象 ACL，当前 exact item/asset revision、当前 authority、独立资产 receipt 均有效；普通元数据 grant、老媒体 ACL、路径 grant 一律不能单独当图片权。没有得到对象 ACL 决策前，普通用户接口和 DTO asset 字段均不实现。
- 响应同现有 S2 隔离读：no-store、nosniff、same-origin CORP、no-referrer、无 CORS/Range/外部重定向或匿名 token，不给公开直链；不存在、跨对象或过期一律不泄露对象。旧普通图路径和播放 /files 完全不变。管理员与用户端图片 UI 使用单独验证后的当前对象响应，不保存到 localStorage/持久缓存，切换账号/库/作品撤销 blob URL/abort；403/404立即隐藏。用户可见图不授权下载或媒体源。
- 恢复依照独立 ledger 追加资产对象 proof 与 bytes digest 关联；旧 backup 缺失或被篡改的对象/许可不覆盖当前，恢复后关闭专门 gate 且对象授权不复活，历史可保留但不得据历史直接读取。当前条数/每条限额/总预算必须沿用现有或更严验证。

## 4. 最小验收矩阵（全部未做，除已标明的离线基础）

| 编号 | 必验项目/预期 |
| --- | --- |
| P1 | 目录型 primary 现有 fingerprint、查询、worker、metadata/image 与旧真实普通 API 兼容；standalone 不进入 ordinary query、worker、NFO、Index、Jellyfin/普通统计；独立关闭/旧服务/未配置计数0、不写数据。 |
| P2 | 隔离 official fake transport 支持当前 S1 作品；创建/列表/历史0次，搜索1次、选择详情1次、确认重取1次、图片0次；拒绝错 actor/token/库/owner/member/root/profile/policy/item revision/host instance、受保护/非ordinary/有源对象，失效前后的调用次数与状态可证。 |
| P3 | 候选ID同 source/可见集合、显式字段和手工标题/年份/清空保护；变化后409且无写入，纯文本成功后实际 MediaItem/owner/revision/receipt 原子；并发/同键/重复键/unknown outcome/auth changed 支持精确重放或拒绝。当前仅无网络离线规划3/3，不代表 P2/P3 的数据库和 SDK 验收。 |
| P4 | Manual→provider→manual混合历史与老 manual 合法链，篡改/未知类型/空 receipt/不连续 chain 关闭；普通用户旧 grant 随 revision 变更失效且不能旧授权复活；当前授权文字 DTO 不含 route/token/源，旧普通列表/统计不变。 |
| B1 | B gate关闭、文本操作/历史0图片；经明确管理选择、当前同源 fresh 对象仅1个 PNG；坏 MIME/超限/压缩 bomb/错 descriptor/digest/权限变更拒绝、无BLOB写。合成 buffer 与实际 SDK fake transport 请求计数独立证明。 |
| B2 | 管理与用户分别验同一 current object；没有新对象 ACL/错用户/跨库/错版本/恢复/撤销均拒绝且不泄露对象；无普通 img/source fallback、无 public URL、无图片授权变成文件或播放权；退回/退出/换号/换库/403/404释放 blob。 |
| R1 | 隔离真实 SQLite/PG 双 provider 正常迁移与备份、旧档丢保护、篡改/恢复、pending operation supersede、旧 grant 不复活；真实 user 数据、正式 gate、真实 provider 未参与。保存实际记录、迁移/恢复矩阵与 log。 |
| U1 | Admin 显式搜索/比较/字段确认/历史以及 BLOB 另行 UI：Apple HIG/后台紧凑，Edge 1440/390 浅深模式、loading/空候选/401-503/取消、同 requestId unknown/readback，原列表和 S2 折叠面板保持原义。无真实凭证、图片素材使用合成 PNG。 |

## 5. 优先工作与阻塞分类

- 已实现：S0/S1 schema/no-file identity、S1 手工编辑/历史、S2 独立 metadata-only API 与候选用户面板、纯离线 provider 字段计划。各自的定向证据分开，严格发布回归仍未完成。
- 在已有安全契约下可继续：纯离线 planning/管理对照 UI 的静态或 mock 原型（默认隐藏，不能冒充可用功能）、明确不扩大普通 DirectoryWork 的 worker 候选排除保护、现有旧接口/默认关闭/无源/旧历史的合成保护测试，以及最终仍需统一进行的 SW-06–09。优先新功能不必为此重复全量编译和回归。
- 依赖新决策 A1/A2：真实 provider 专属 trusted authority/host binding；独立 operation/receipt 及混合历史/当前 item revision/恢复语义；对应管理 API/UI 真实接入及 P2–P4。未评审就保持原接口关闭，不以 offline fixture 声称已连 provider。
- 依赖新决策 B（资产对象格式、明确选择/当前授权、独立管理读取）；普通用户另需独立对象 ACL 方案和恢复/撤销设计。没有真实凭证/资产授权或获批准的隔离 provider 验收，不执行实际外部网络或真实资产操作；现有 S2 纯文本权不扩大。
- SW-06–09 最终综合验收另列原实施记录，当前 Edge真实交互、S1/S2真实 PG API、跨 provider restore 以及普通全部消费者仍未完成。S3 第一个真实片源/ResourceId/claim/storage/native identity 必须另行设计，不在当前实现范围。

补记：P1 的 worker 轮转候选显式排除部分已独立实现并验收2/2，见 standalone-worker-origin-protection.md（源码5afc830）；其余 P1、A1/A2/B 和全部后续验收仍未完成。
