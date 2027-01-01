# 插件与数据库维护栅栏实施矩阵（F1–F4）

审核基线：综合记录 1453aa80ddeb767c813364f022b87f9a556f01ea（仅实施文档变更，代码仍为 e4b7b73284d16c0d0a7627ea1d299182b3c32529）。承接 01–05 资源/插件计划、[主机只读审计](./plugin-backup-audit-contract.md) 与 [离线预检](./plugin-offline-backup-preflight-contract.md)。

## 写入口与未覆盖范围

04 实施计划要求进入真实维护窗口、暂停扫描刮削整理同步、备份 DB/原图/配置/插件版本/必要凭据并以隔离恢复验收。目前没有统一证明，不能据“一个锁空闲”或“预检通过”导出可恢复包。

| 边界 | 已有机制 | 仍需统一的写/持有或外部副作用 |
|---|---|---|
| DB / FullBackup | BackupMaintenanceGate 单进程 async 计数，BeginRestore 仅无 active 时成功；故障标记仅内存；SaveChanges/TaskService 持 permit；Restore serializable | ExportAsync 逐表读取而非共同一致快照；其他进程/原生SQL/独立连接/DDL 不由此门自动拦截；跨实例和持久崩溃回退缺失 |
| Host / SDK dispatch | 每插件禁用 latch、方法计数、可信桥权限；加载进程内可信CLR代码 | 返回流、挂载会话、读取未结束、插件自行线程/IO；加载/升级/关闭不等于 drain；宿主管理配置不在此局部门 |
| Installer | 单实例 mutation gate、package tree SHA、独立预览/状态锁 | 预览上传临时与最终ZIP/JSON、解包staging、PendingInstall/Receipts、目录 rename/delete、legacy cleanup；重启先处理 intent，不可在同一截面外续跑 |
| Settings / keys | settings.lock、逐文件原子替换、revision、DPAPI/AES-GCM | 读取旧明文会迁移落盘；key生成、独立key目录、密文/凭据续期；不可默认跨账户机器搬运 |
| State / receipts | plugins-state.json.lock、原子替换、lifecycle receipt、pending/legacy记录 | 构造/读取可能创建锁或目录；旧 receipts.json 与删除列表；旧快照不能使启用默认/删除意图复活；需要不可逆历史和启动门 |
| Workflow journal | operations/events 各记录、journal.lock；先Claim写Unknown再外部调用，完成后记账 | 锁不覆盖外部调用；RetryLater的持久授权、取消/恢复结果未知、通知/事件重试；不得把缺失记录当未执行 |
| Download vault / task | vault.lock、加密Source、immutable candidate、stage hash | 流式stage写入期间释放锁，最终rename和任务/候选记录分别持久；source scope、候选与文件、DB任务绑定；保留未知副作用，不能自动重新提交 |
| Workers / media /业务 | TaskService与部分扫描/整理/新ResourceDiscovered/RetryPage持DB gate，已完成资源图谱事务/ACL | PluginBusinessDispatchService Confirm 与其他外部调用、入口设置写、媒体文件和存储驱动直接操作需共同租约；当前不声明全部入口覆盖 |
| 外部可信插件 | 进程内 ALC 依赖隔离，不是安全沙箱 | 插件可自行起线程、IO、启动子进程、访问外部；本地 API 栅栏不能约束任意 CLR/native writer。真正封存须停所有实例并由OS/部署与存储证据约束 |

## 分片实施及验收

| 阶段 | 实施内容 | 必须验证 | 当前状态 |
|---|---|---|---|
| F1-A | 单 PluginHost cooperative admission 与长期资源计数，区分原 ActiveDispatchCount 和 HeldDispatchResourceCount；临时关闭新调用，等待已授予调用/流/会话真实结束 | 实际合成 loaded storage/scraper 与可信桥、fetch；调用返回与闭门竞态、持有流和会话、EOF未Dispose、IO晚于成功Dispose、重复Dispose、async close、超时取消、Dispose失败 | 本批实现，非全域冻结 |
| F1-B | 逐一接入上表的潜在写入口、读取隐含写、外部副作用 → 完整持久回执的scope；确定单进程统一锁顺序 global→store/DB，嵌套租约与失败门 | 每入口冲突、流式/取消/异常释放；多任务等待、无deadlock；未知外部结果持久、不重发 | 尚未实现 |
| F2 | 全实例稳定 canonical host-root / DB 身份原生独占锁 + 持久维护意图，Running→Quiescing→Frozen，启动在RecoverPendingLifecycle前重验；崩溃重启保持保守的闭门证据 | 两真实进程争用、别名/重解析/不同root与共享PG、进程崩溃、锁释放与持久栅栏、旧意图/撤销证据；拒绝未涵盖writer | 尚未实现 |
| F3 | 所有实例/外部 writer 可证明停止后，SQLite/PG 一致快照、文件系统原子封存，绑定 source id / generation / DB snapshot / tree hashes / known irreversible evidence | 真实两库、跨进程和持有文件句柄、网络未知、崩溃每个提交点、原图/设置/journal/vault/DB一致；无法证明即不形成可恢复包 | 尚未实现 |
| F4 | 独立认证加密恢复包、目标先离线 staging 验证、old history/receipt对账、保持目标原权限/信任策略，密钥另行恢复/重新录入；持续维护与事务切换后人工重新授权启用 | 错密码/篡改、旧包、跨机/账户密钥、未知回执0自动重放、落地故障和跨库回滚、所有插件默认关且不自动安装 | 尚未实现 |

## F1-A 具体合同

- 仅跟踪调用经 PluginHost SDK admission 的生命周期。一个已准入调用可以在闭门前后返回受控流或会话，持有计数与调用释放原子衔接，不能瞬时误报零。读流EOF、返回Stream、第二次Dispose、async dispose尚未完成都不释放。真实Dispose成功且在途IO全部结束才释放；Dispose异常置本Host的保守未知状态、保留持有计数，未来drain拒绝。
- 普通/可信桥 storage会话及OpenRead、刮削Artwork流、download fetch流均使用保留lease；字幕/预览返回的是调用内核验完且释放的内存内容，不增加额外持有。原 ActiveDispatchCount/Completed/Failed 仍统计单次SDK调用；HeldDispatchResourceCount 是额外活动资源，DispatchActivity 汇总两个域。
- TryBeginDispatchDrainAsync 只给单Host合作式临时 admission barrier。启动闭门时不强行中断已准入调用、允许既有流/会话清理，阻止新的SDK调用；单一token，成功时 calls/resources=0 且无未知Dispose。超时回 null、取消抛取消、未成功的尝试释放其临时闭门而绝不授予token；真正成功的token释放才恢复新调用。Dispose失败永久不再返回该Host的成功drain；并非可自动恢复或跨进程故障锁。
- token 的 CanSealBackup/IsGlobalFreeze 恒 false，没有接入生产API、Installer/State/Settings/Vault/Journal、DB备份、实际启停、恢复或权限启用。调用者若自行绕过宿主接口或外部插件自行写入，F1-A 不具隔离权限。不能将此合成通过解释为F1-B–F4或真实数据的全域冻结验收。

## 已执行的隔离验收

- Linux SDK 10.0.405：构建 0 errors / 29 warnings；PluginHostTests 19/19、TrustedBuiltInBridgeTests 1/1、ExtraPluginWorkflowTests 13/13，共33/33通过，无失败或跳过。未连接正式服务或用户数据；未验证跨进程、数据库/文件一致性或恢复。

- Windows SDK 10.0.405：相同7个基础Git blob与9个补丁结果blob逐一核对；构建 0 errors / 29 warnings；PluginHostTests 19/19、TrustedBuiltInBridgeTests 1/1、ExtraPluginWorkflowTests 13/13，共33/33通过，无失败或跳过。Windows和Linux是相同源码的独立合成验收，均没有启停正式Host、接触真实用户数据、生成备份或执行恢复。
