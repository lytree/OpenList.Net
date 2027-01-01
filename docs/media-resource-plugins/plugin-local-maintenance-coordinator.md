# F1-D 局部 A/C 维护协调前置（程序化实验）

基线 c316210d8fae0f12b3c946652f825f03778b992b / tree 32ab72e1cb269889957e0fa4d53173950fc7aadd。核对 `plugin-maintenance-fence-plan.md`、`plugin-root-fence-prototype.md`、`plugin-workflow-maintenance-admission.md` 与05：F1-A 支持单Host SDK准入、真实返回流/会话持有，F1-C 支持单显式workflow gate真实账本操作准入；F1-B native root 原锚模式出于安全明确拒绝实际 Host 激活和 WorkflowRuntime 构造。不能把三者串联成跨进程全域冻结，本片只验证 A/C 局部顺序。

## 受控身份 / 顺序

- 仅 internal `PluginLocalMaintenanceCoordinator.TryBeginAsync(host, workflow, timeout, ct)`。无正式配置、路由或注册。工作流 gate 现在通过实际 PluginWorkflowRuntime 构造绑定同一具体 Host 引用，且核对其配置所持 gate 引用和规范根字符串。相同根/Options 不等于该 Host；未绑定 gate、不同 Host、不同 gate、改变根、F1-B root prototype flag 均不授予组合许可。再次绑定允许同一 Host；不能把同一个 gate 移交给重启后的另一个 Host。这个字符串/对象身份检查不是 F1-B 原生路径锚或跨进程凭证。
- 单一 Stopwatch 的有界预算。按 **C先关准入并排空获准 workflow → A再关准入并排空 SDK 已获准调用和返回资源**。C 等待期间不提前关闭 A，已经持久 Claim 的 provider/authorization/journal 完成必须能继续进入 SDK；否则人为制造不可收敛 Unknown。C 阶段新 workflow 已拒绝，而其他直接 SDK 调用尚可开始，A 阶段才禁止新的 SDK 调用并等待真实 Dispose/IO/Session 结束。绝不强行释放用户或插件持有的资源。两原 token 都获得且身份/预算再核对才返回局部组合 token。
- 超时或取消不能获得组合 token。不在已有独立 C/A token 持有时窃取或释放对方；只逆向释放本次取得 token：A 先 release，C 后 release，避免 workflow 先重开写 Claim 再撞未打开的 SDK。重复 Dispose 无作用。若 A 获取异常无法确定状态，或 A token release 本身意外失败，保守不打开 C；无自动猜测 thaw。正常 timeout/cancel 沿原 API 约定清理本次 attempted barrier，不会取消既有 workflow 或 provider。组合 token 的 `CanSealBackup`、`IsGlobalFreeze`、`HasNativeRootFence` 均恒 false。
- 原语的 fault 不被改变或清理。C journal IO 不确定永久关闭 C 新工作且拒绝 drain；A Dispose 不确定保留真实资源计数且永久拒绝该Host的成功 SDK drain（A 原有常规 SDK 准入语义没有被扩大或改变）。正常持久 Unknown 继续是已记录且不可自动重发的待对账状态；组合 token 不意味着 Unknown 变为已完成，也无任何 recovery/backup 授权。其它配置、安装、媒体文件、Vault、DB、后台、外部插件非合作IO与生命周期均未统一。外部 host Dispose 仍不受此局部协调约束。

## 正反验证

真实加载离线 sample、真实 SDK provider body 延迟、真实持久 claim/result 与真实 download 返回流：C先闭，旧 claim 能继续完成，A后闭；持有流仍计数且可读，Dispose 后才获两 token。验证单一预算（确实到达第二阶段，不重启timeout）、取消时仅本次 token、重复/既有独立token保留、反向释放以及释放误差时不打开C、不同Host/根/F1-B拒绝、实际 SDK Close 失败保持资源计数、合成 journal 写冲突永久 C fault。另独立 synthetic child probe 在真实持久 Unknown Claim 后、局部协调等待 C 时真实 kill 自己启动的子进程；新Host和新gate只能读取同一 Unknown，不回放，不提供恢复/封存许可。这是 durable Claim 的已知崩溃边界，不是局部 token 的持久化或跨进程 freeze，不能认为所有潜在写者停止。

验收命令：`dotnet run --project tests/fixtures/PluginLocalMaintenanceProbe/OpenList.Plugin.LocalMaintenanceProbe.csproj`（只创建唯一合成根）；定向 ExtraPluginWorkflowTests / PluginHostTests / TrustedBuiltInBridgeTests / PluginConsumerApiTests / PluginBackupAuditTests / PluginOfflineBackupPreflightTests。实际 Windows/Linux 结果另追加。F1-B真实原锚子进程验证是前批独立证据，本片不合并 native root 与激活。F1余下独立 State/Settings/Installer/Vault/业务 DB 等写入门、F2全域多实例冻结及 F3一致封存、F4恢复仍未实现/关闭。


## 已执行 Linux 隔离验收

- SDK10.0.405，完整后端构建0 errors/28 warnings，独立probe0 errors/1 warning；ExtraPluginWorkflow29（21已有＋8新增）、Host19、TrustedBridge1、Consumer5、BackupAudit5、OfflinePreflight8，共67/67，无失败或跳过；真实进程kill probe另外2/2，共69/69。probe和测试实际Hosting DLL一致（SHA256 5dd4c61c15f1c986e2b4935695cf4ddbed8d71ff118b00727892a60954b41ca0），未重复计数。未触正式数据、服务、全域冻结/备份恢复，Windows待验。

- Windows SDK10.0.405：精确核对4个旧Git blob、8个后像blob，后端构建0 errors/28 warnings，独立probe0错误1警告。ExtraPluginWorkflow29（21已有＋8新增）、Host19、TrustedBridge1、Consumer5、BackupAudit5、OfflinePreflight8，共67/67通过；真实独立child在持久Unknown且局部协调等待时kill/restart probe2/2，合69/69，无失败或跳过。Windows两份实际Hosting DLL SHA一致 fee7cde6b73e677fb9f96cd2ea6efabfbd00ea4aa900ecf9dd4813bc560ca36c。双端合计138/138，不是跨进程维护持久化或全域freeze证明；无正式数据/服务/恢复/备份。
