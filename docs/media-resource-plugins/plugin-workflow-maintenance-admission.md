# F1-C 一片：PluginWorkflowRuntime / durable journal 协作式 admission

基线：51ea9bf34134874205289d067bedb05bc6ee011d（tree 844222aa8c18d12f19281a68ed80d3b14b556d64）。F1-A 单Host SDK调用/返回资源计数、F1-B root native anchor prototype 均不代表全域冻结；本片只推进工作流 host journal 的单进程写/隐写入口。

## 代码审查与边界

实际 PluginWorkflowJournal 的 Gate() 每次创建 workflow-journal/operations/events 和锁文件，并以 FileShare.None 序列化单个 Claim、Complete、PlanRetry、RecordEvent、RequireRecord、FindEvent/ListEvents。Claim 先写 Unknown（文件 flush、rename），随后释放 journal.lock、调用 provider；Complete/PlanRetry 在另一把 journal.lock 内提交结果。现有独立锁不覆盖 provider/授权 await；读取也可能创建元数据，Provider.Binding 可能经设置隐式迁移，不能把读取视为纯只读。

本片新增 internal 程序化 opt-in 的 PluginWorkflowMaintenanceGate，在同一显式 gate / configured root 的多个 PluginWorkflowRuntime 实例共享。没有 Server 配置绑定、没有管理API、没有生产开启、没有全局注册，也不改变未传 gate 的常规调用。gate 绑定的是规范配置路径字符串，不是 F1-B 原生身份或跨进程证明；F1-B root-fence 模式本身不授权 workflow 实际执行。不能用别的 prototype token、别的 gate 或已经释放的 permit 通过 opted-in journal 的 Gate。直接构造未参与的 Runtime/Journal、其它实例/进程和非合作写者不在此片证明内。

## 准入与锁顺序

- 入口级 using permit：download Submit/Recover/Cancel、自带账本的 OpenArtifact（初始打开阶段）、notification Deliver/ReadReviewed/CaptureBinding、event Record/Find/List/Deliver/ReadReviewed/CaptureBinding、明确一次 ResourceDiscovered proposal Capture/Read/Deliver。CaptureResourceEventProposalBinding 不再嵌套 public CaptureEventBinding，避免闭门中的二次申请。VerifyArtifact 经 OpenArtifact 取得原始流，后续流和IO由 F1-A 的 dispatch/resource lease 覆盖，不把本片 drain 解释为已释放流。
- 顺序为短暂 gate monitor 登记、立即释放 → SDK/设置/状态访问 → 一个 journal.lock 转换 → 释放 journal.lock → provider/授权 await → journal.lock 实际完成/重试记录 → permit release。monitor 不跨 await/IO，等待从不持有 journal.lock；已获 permit 在闭门时仍可完整储存回执；新入口（包括名为读取的隐写入口）被明确 nonretryable 拒绝。
- TryBeginDrainAsync 原子关新入口、等待本 gate 的 active counter 为 0，支持有界超时/cancel，失败无 lease；成功 token Dispose 才重开。普通 timeout/cancel 不强中断既有操作、不写恢复/启用记录；永久 fault 不重开。是否取得本 gate token 与 F1-A 持有流/其它store、F1-B根租约、正式服务停止完全无关。CanSealBackup/IsGlobalFreeze 恒 false。
- Claim 的原有 Unknown、attempt/id/digest、Reviewed retryOnly 授权条件不变；provider 取消/异常仍保留已写 Unknown，绝不凭新维护状态重发。Complete/PlanRetry 或实际写/锁文件/目录创建/锁Dispose/清理无法确定的故障，opt-in gate 永久 latch；未确认完成的 event catch 不允许再以 retryable 异常自动 PlanRetry。已有 permit 可尝试完成自身证据，但 latch 不再签发 quiescence token。正常外部 Unknown 是账本中的保守已记录结果，不等于 journal IO 已知失败；二者必须区分。
- 此内存 gate 无独立持久跨进程 generation。进程崩溃后的唯一已有 durable 约束仍为 Claim 先写 Unknown、已有精确记录不被自动重发；没有证明操作系统目录同步、供电故障后的跨店原子性或历史回滚耐受性，不产生可恢复包。

## 验收矩阵

新增实际合成/账本覆盖：多个 Runtime 共享 gate；真实离线 proposal provider body 在途等待至持久 Complete；所有新写及隐写读取、无/外来/失效 permit 拒绝；timeout/cancel 后旧尝试保持 Unknown 并精确不重发；真实已审核 Retry 完成；实际 CreateNew/Move 目录冲突永久 latch；合成已持久 Unknown 后账本受损，Complete 拒绝且不 PlanRetry；F1-A 返回流仍在途时局部 journal drain 不是全域冻结。独立直接 journal PlanRetry 在已获 permit 内闭门后可持续，并拒绝其它 configured root。常规 ExtraWorkflow、Host、TrustedBridge、Consumer、BackupAudit、OfflinePreflight 回归。Windows/Linux实际结果另追加。

## 未覆盖

所有 Installer/package、独立 State/Settings直接操作、Vault外部文件/下载任务、DB/EF/SQL/外部调用、扫描和后台 worker、跨进程/非合作写者仍未统一。F1-C 只是一个实际可证局部共享准入协议，不替换 F1-B 的明确原锚拒绝；F2 全实例全域冻结/防历史回滚、F3 一致快照、F4 恢复授权依然关闭。


## 已执行隔离 Linux 验收

- 同一 SDK 10.0.405 验证最终源码增量构建0 errors/18 warnings；ExtraPluginWorkflow21（14已有+7新增）、Host19、TrustedBridge1、Consumer5、BackupAudit5、OfflinePreflight8，共59/59，0失败/跳过。实际离线provider、真实journal文件及合成IO故障；原型内部无正式调用、备份或恢复许可。Windows验收待独立应用。

- Windows SDK 10.0.405：精确核对3个旧Git blob、5个后像blob，最终构建0 errors/29 warnings。ExtraPluginWorkflow21（含7新增）、Host19、TrustedBridge1、Consumer5、BackupAudit5、OfflinePreflight8，共59/59通过，无失败或跳过。连接中断后仅续未完成3类；同一已校验编译。Windows/Linux合计118/118，仍是局部协作协议，不代表正式全域冻结、备份或恢复。
