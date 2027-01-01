# 插件已核验下载候选：目标授权（第一批）

2027-01-01，隔离实现；默认关闭。仅开放给隔离 ResourceGraph + PluginLanding runtime、Windows loopback 管理端，现有 admin policy 再验证 JWT 与当前用户，以及私有现有 Local 库显式 library-level allow。接口：`GET /api/media/manage/resource-intake/plugin-download/status`、`POST /api/media/manage/resource-intake/libraries/{id}/plugin-download/preview|confirm`。目标候选来自当前 root/mount/ACL/Meta 及筛选约束，不接受外部路径。只接受简单、大小不超过 512 MiB 的单个已验视频条目。

- 来源必须为真实持久任务 PluginDownload、Succeeded+Reconciled、CandidateVerified、同 owner、同 binding/dedupe、receipt.TaskId 一致、全部 Verified 且无重名；以宿主 nonce 摘要确定私有暂存位置，重新验证加密原始请求、实际完整 SHA-256、长度和非 reparse 观察，同时保留只读文件句柄，不向 API 透露 vault 路径。文件系统观察不是可执行写入授权。
- preview 同 JWT、同 requestId、同目标和来源完整证据；5 分钟 + 进程 epoch，撤销或证据变化立即拒绝。confirm 在维护/root/library lease 及串行事务中复核当前证据，唯一 artifact claim 和 request receipt 一起成功，严格同请求重试检查两条 ledger；不同请求不能重复授权。现有 ResourceGraph 恢复守卫拒绝丢失/替换任何已落账证据。
- 响应明确 `authorized_not_transferred`、`transfer:false`、`candidateCreated:false`；**无文件写入，不产生 Queue/Media/ResourceCatalog、不自动扫描或播放**。同 JWT 的历史幂等只表示历史授权，非执行许可。正式配置无此开启路径；能力 `transferEnabled:false`。暂存目录父链属性检查不替代原子 native 路径句柄控制。
- 真实任务中心已验证候选面板下新增目标库/条目/目录，单独 review 与 record authorization；无能力/无授权时隐藏或显示无目标。请求结果未知沿用同键，换账户清空。

验收（独立 Windows .NET 10 Release、模拟本地挂载及合成内容，无真实媒体或供应商网络）：`PluginDownloadLandingApiTests` 2/2（含重启真实 Kestrel、同长 SHA 篡改、跨 JWT、旧 grant 撤销、同键重试、不同键不能重复授权、源文件保持、目标文件和 Queue/Media/ResourceCatalog 全 0）；`ResourceWorkGraphTests` 7/7（含唯一 claim 和完整备份旧版本拒绝、新库导入不创建候选），`MediaManagementMigrationApiTests` 4/4；最终构建 0 错误。前端 typecheck + 6/6 组件、生产 build 通过；实际 Edge 1440x900/390x844 深浅主题四组，每组真实 preview、最终 390 dark 点击实际 confirm，五张截图目录 `openlist-plugin-landing-edge-Ii0tnx`，21 项断言（每组5，另一次实际 confirm），回放 API 验证浏览器确认 ledger。PG 合同待综合复验；物理复制/候选入库仍不宣称完成，须另行证明目标目录原子 no-replace、耐久 attempt 先于 native I/O、同一新文件完整 SHA 和真实 VFS 观察、保留失败/未知隔离与人工复核，避免普通路径 Copy/CreateNew 假安全。
## 第二批：未绑定的 NTFS 落地原语

仅固定本地 NTFS、Windows x64、目录逐层精确句柄/同卷/正常大小写、不允许 reparse/目录别名；独占隐藏的 `ol-landing-<attempt>.olpart` 是非视频名。原生 `NtCreateFile` 相对最后目录句柄、`FILE_CREATE`、`OBJ_DONT_REPARSE`、Share=0，确认实际 FILE_CREATED；持同一句柄完成容量、完整 SHA-256、Flush(true) 后再执行 `NtSetInformationFile(FileRenameInformation)` 同文件父目录 basename、ReplaceIfExists=false。最终重新验证完整 SHA、同文件身份/版本、精确目标与旧暂存名消失；任何不确定只返回 ReviewRequired，原语单次消耗，不清理、不重复、不回退到普通路径复制。此原语尚 **无业务 route/worker/queue 调用**，不得作为正式授权。创建/重命名后的崩溃审计、真实 VFS 观察及资源候选事务还须单独完成。

Windows 原生隔离合成 `PluginNtfsLandingLeaseTests` 4/4：实际 no-replace+同身份/fullSHA、最终检查后真正 native 竞态竞争者保留、错误SHA保留非视频暂存且同attempt拒绝重入、真实重解析/别名拒绝+锁住父目录及中途独占禁止读取；旧 `MediaNtfsRenameLeaseTests` 9/9，0失败。无生产文件操作、无正式开启。
## 第三批：耐久意图、全局路径隔离与实际转存后置观察（内部 fixture 专用）

实际授权回执、唯一 artifact claim、原 preview 与 confirm 指纹、JWT 会话摘要、进程 epoch/到期、当前完整 source SHA/目标根/挂载/ACL/Meta 证据重新验证。串行事务一次写入 request、authorization 派生 attempt、全局目标路径 quarantine 三个键，预留 outcome 容量；同键重启返回历史 review，不再执行，异键拒绝。旧备份不可回滚这些事实。路径 claim 全局大小写统一，不因任务删除/目标消失而放行；普通候选观察、旧 preview/review、扫描进入及持租约复查、Local 物理重叠均拒绝；有隔离目标的库旧扫描整库保守停止，其他正常项仍可人工预览。尚不提供解除隔离，明确不自动消费原生成功。

仅 `PluginLandingRuntime.IsolatedEnabled` 的 internal fixture 可在 fresh intent 同一次调用内持源句柄和维护/root/library lease 执行第二批原生 primitive；无外部 HTTP/worker/config 入口。原生完成后实际 VFS `ObserveIntake` 仅允许完全匹配本次持久 path claim 的专用观察，检查 unindexed、同 Native FileId/version/大小及完整 SHA、挂载与ACL/Meta、源任务，持目标句柄直到追加 outcome。成功仅 `landed_verified_review_required`；原生错误、目标竞争、当前证据失效均 `transfer_review_required`，分别保存原生尝试结果与通过后置核验的证据；缺 outcome（中断/崩溃）始终 `attempt_recorded_review_required`。绝不向普通 Queue/Media/ResourceCatalog 写入、不删除、不覆盖、不自动重试、不授予访问/播放、不开放正式 transferEnabled。后续候选专用人工审核必须重新验证持久结果和目标原生对象、全SHA与权限。

精确独立 Windows 实际 Kestrel `PluginDownloadLandingApiTests` 5/5：默认关闭；普通路径隔离前后无弱证据入库；真实授权三种内部 fixture（耐久意图已落账但未执行/实际 NTFS 完成后真实 VFS 复验/最终检查后真实竞争文件使原生无替换失败）。实测竞争保留竞争者原字节与完整 `.olpart`、失败结果不含验证成功证据、重启禁止任何原生重放；成功同FileId和完整SHA、零普通队列/媒体/资源、旧 scan409。独立原生4/4，旧 native rename9/9；`ResourceWorkGraphTests` 7/7（SQLite 含路径 claim 备份防回退与新库保持隔离），最终 Release 0 错误，PG 待综合复验。Windows 重连后确认旧 DLL 进程已退出，顺序重新构建/测试，无正式服务或真实用户内容。
## 第四批：专用二阶段人工审核与隔离 pending（内部，非正式入库）

内部 `PreviewLandingQueueReviewAsync` 和 `ConfirmLandingQueueReviewAsync` 仅隔离 runtime + Windows；原生成功不是审核许可。重新读取精确 attempt/request/path claim、旧授权唯一 claim 和原生成功 outcome 指纹；当前同一 owner/JWT、目标 ACL/Meta/root/mount 与原证据、源加密暂存完整 SHA、目标真实 VFS 同 FileId/version/完整 SHA、未索引状态重新校验，并持源和目标只读句柄直至事务完成。预览绑定5分钟/进程 epoch、同 RequestId；确认同 JWT 和预览、再次完成证据核验，唯一 review claim、request 回执及真实 `ResourceIntakeQueueEntry` 一次串行事务。成功仅 `isolated_pending_review` + `plugin_landing_review` origin、状态 pending；同键回放不重复，异键拒绝；普通队列 GET 不显示、普通决策/目标选择不消费、普通 upsert 不覆盖，原 path quarantine 仍永久保留，旧扫描仍停止。没有任何 MediaItem/MediaFile/ResourceCatalog 或播放授权。新 JWT 或原挂载 epoch 改变的复核尚保守拒绝，未来须安全独立重新授权，当前不开放执行/正式消费。

独立 Windows `PluginDownloadLandingApiTests` 6/6（实际 Kestrel 和真实 NTFS 合成文件，原生成功后专用 review 与一次 pending、同键回放/异键拒绝/无 runtime/错误 JWT、未知和竞争失败、目标同长度篡改拒绝、真实普通 queue GET 隐藏与 decision409、旧 scan409，源/媒体/资源边界保留）；SQLite `ResourceWorkGraphTests` 7/7 含隔离 pending+review 回执新库导入保持与旧备份回滚拒绝；管理路由4/4；最终 Release 0 错误，PG 待综合复验。正式端仍只有第一批授权操作（默认关闭）；专用 pending 尚未提供对外写入路由。
## 第五批：专用只读管理入口（正式默认不可用）

新增唯一 `GET /api/media/manage/resource-intake/plugin-download/review-status?taskId=…`，任务中心候选卡下独立只读状态。站点管理认证之外再次校验当前登录JWT、同一原任务owner及原始会话摘要、现存任务类型、当前私有库与显式 library-level grant、维护/root/library lease；查询限定8个本任务账本尝试。项目当前 admin policy 为 authenticated user（不存在普通账号独立角色），故不同已登录管理账号即使有同库显式 grant 仍不允许查看原owner任务。返回仅当前授权库名、尝试ID、审计状态、当前原生/VFS完整SHA重新验证 bool 与隔离pending历史 bool、时间；无路径/SHA/原生或候选ID/原始供应商数据、无执行/审核链接。未知、失败、证据变化分别提示；成功当前核验失败不陈述可入库。原grant撤销实时隐藏，JWT logout 原会话失效；默认 `enabled:false`、`readOnly:true`、`transferEnabled:false`、`reviewEnabled:false`，无确认/执行按钮，只有读取刷新。通用扫描/队列/决策仍不消费隔离路径，真实转存与专用候选审核写入口仍未开放。

独立 Windows Release 0 错误，`PluginDownloadLandingApiTests` 6/6（含 opt-in真实 Edge 两组）：授权21/21 + 新状态24/24，1440/390浅暗四布局真实隔离pending可见、GET刷新、无路径操作、无 JS 错误；新状态4截图 `openlist-plugin-landing-review-edge-akqPEr`。真实Kestrel角色/owner、同owner不同JWT无行、不同已登录账号即使有同库显式grant仍业务404、原grant撤回状态无行、logout旧JWT401、无普通队列/决策读取；默认关闭明确不可用。前端三组件9/9、TypeScript和生产构建通过。PG及综合回归待最终源码复验。
## 第六批：旧直接选择、关联与附加根投影防隔离绕过

2027-01-01：持久化 `PLUGLANDPATH1` 路径 claim 在原资源候选/旧扫描拒绝之外，继续约束旧管理 `association` 的显式选择、目录展开、历史文件重链、links 查询、display 可见性修改、资源图状态及关联预览/确认；普通直接选择及重链目标在预览时排除已隔离路径（显式已知路径仅返回 `plugin_landing_path_review_required`、size/stamp=0；目录发现不列出该项），按批查询精确大小写无关 digest，保留 Local 物理路径别名检查。确认在原维护/根/库 lease 及串行化事务内重复检查，旧 preview 和已有 request receipt 均不得重新开放。display 同样使用串行化事务与二次检查，历史图服务独立再次检查 exact claim；损坏/超限 claim 账本拒绝。资源图状态和 links 中不展示旧被隔离记录的路径/关联，普通兄弟文件仍可按原流程关联。已保留额外根 pilot 的旧索引记录，但新增根覆盖隔离检查，旧 generation 或已建 preview 不可投影 canonical/刷新，未来新 preview 也拒绝，避免由附加根路由重入；未启用专用 pending 到正式入库的执行链。

独立 Windows Release 增量构建 0 错误，17 条既有警告；`PluginDownloadLandingApiTests` 7/7（0 失败/跳过，真实随机 loopback Kestrel，57.885 秒）。实际旧直接预览后新增 claim，旧/new confirm 409、目录只显示正常文件、直接选择正常兄弟成原有 MediaFile；随后合成历史记录验证 relink、files/links、display、资源图状态/图关联拒绝或排除。真实 `admin/storage/create` 临时 Local 别名指向同一合成目录，别名路径也由真实 mount 及原物理路径安全检查阻止，正常兄弟仍允许。实际附加根 reservation/初次 pilot 均成功，新增 claim 后旧 canonical POST 与旧刷新 confirm/new preview 全部 409，原 pilot 1 行保留、Media/ResourceCatalog 均 0、原字节不变。仅隔离合成 fixture，未启动正式消费者、未改真实数据、未转存/入库、无自动开门。全量综合回归另记 05。