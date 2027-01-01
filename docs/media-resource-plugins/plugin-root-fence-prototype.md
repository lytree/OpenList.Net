# F1-B/F2 前置：可保守证明的独立根租约原型

## 本批范围及启动顺序

基线 6bc62aec，F1-A 已含单宿主SDK调用和长期资源计数。真实启动 Program 以 DataDirectory 创建 PluginStateStore，PluginHost.LoadAsync 在发现/激活前调用 RecoverPendingLifecycle；Installer 多条路径也调用这一恢复方法，而上传预检先写入暂存目录。ReceiptStore 构造可创建根；Settings 读取可能迁移旧记录或生成密钥。WorkflowRuntime/Vault/DB 与其它 worker 不共用同一根锁。当前不能提供全域维护冻结。

本批只提供 internal 程序化原型，**不增加生产配置开关、不在服务器注册、不支持恢复/导出/重放，不承认备份封存许可**。默认服务器路径没有启用原型，不改变既有生产启动行为。原型并不允许实际插件激活：Host.LoadAsync、Installer 构造、RecoverPendingLifecycle、ReceiptStore 构造和 Settings 磁盘访问在原型条件下直接拒绝。StateStore 构造在创建目录前要求有效原锚租约，每次磁盘 gate 二次检查；已开始的操作并不由此强制撤销。未加载插件/业务调用层、Workflow/Vault/DB 仍不能用这个原语宣称所有写入口被封锁。

## 具体协议

- 只允许显式合成空根 provision，检查无旧内容，再 CreateNew 固定根内 journal 文件，不覆盖、不删除、不自动选取既有原锚。Provision 返回 pin（规范绝对路径、原生根身份、journal 原生身份、随机 nonce），调用方须事先从可信原锚持有；启动不从根内容自行接受 pin。未建立可信原锚/权限治理时禁止投入生产。
- Windows 仅固定本地 NTFS：打开目录原生句柄（禁止删除共享、拒绝重解析）及 journal 无共享句柄，GetFinalPathNameByHandle、VolumeSerial/FileIndex、类型/链接数复核；UNC、网络和其它 filesystem 拒绝。Linux x64 仅 ext 原生合同：open/O_NOFOLLOW、openat/O_NOFOLLOW、statx 原生设备/mount/inode、fstatfs 与 flock exclusive nonblocking；journal nlink=1，复核根相对目录项与打开句柄同一身份。其它平台/文件系统一律拒绝。规范路径拒绝 dot-dot、重解析/设备路径、不同路径或复制/替换 root+anchor。
- 只有原始 genesis exact bytes／pin 匹配才可启动一次。持真实排他OS句柄写 generation 1 running（前记录SHA256链），Flush(true)，再次核对原生锚才返回 token。竞争最多等待指定 bounded timeout，取消/超时无许可。generation 2 maintenance 只单向关闭本prototype admission并追加意图，先关内存再 Flush(true)；写失败也闭门。任何格式异常、尾部部分写、既有 running/maintenance、丢失/错的锚、换根、持锁失败或不支持的底层均拒绝。
- 即使正常 Dispose，也不写 clean/reopen 标记：单根 cooperative 句柄不证明其它 writer 已停。实际 kill/restart 后 OS 释放锁仍不能重开 generation 1；没有自动清理、复位或重播入口。StateStore runtime 验证异常将本租约永久关门。token CanSealBackup 常 false。
- journal SHA 链仅校验本协议期望状态，**不是攻击者可重写同一inode、复制原始盘快照或删除/重建可信pin时的防回滚签名**。其部署前提是可信、静止、原生本地目录和受控所有者。Linux flock 是合作式，非合作的 rename/unlink/direct writer 与检查后的TOCTOU未完全消除；跨实例实际DB/write lease、外部程序、启动前持久独立原锚/代际和快照防回滚仍缺。原型故意不支持重启恢复或重用，绝不把备份预检结果解释为全域 freeze。

## 真实进程验收

执行独立合成探针（不传入用户根）：

```shell
dotnet restore tests/fixtures/PluginRootFenceProbe/OpenList.Plugin.RootFenceProbe.csproj
dotnet run --project tests/fixtures/PluginRootFenceProbe/OpenList.Plugin.RootFenceProbe.csproj
```

探针只创建唯一临时夹，子进程只接受本探针生成的 pin，退出前只终止自己启动的子进程；两独立进程真实争夺 OS 句柄、timeout/cancel、实际 kill 后旧 epoch 拒绝、maintenance kill 后持久 intent、正常 Dispose 仍拒绝、部分写不修复、旧和腐坏生命周期记录不读/改、实际根替换及同根锁文件复制、实际目录 symlink alias（若 OS 权限可创建）。若平台不支持所要求的 native filesystem，探针明确退出 77 并报告拒绝，不能计为正向跨进程验收。Windows 和 Linux 独立运行，并补充既有 Host/SDK/备份审计回归，实际结果另追加。

## 剩余施工

1. 真正 F1-B 每个服务的写/读隐写/外部调用全过程持统一 lease，包括 in-flight 和未知回执边界，统一锁顺序；原型并未接管。
2. F2 独立可信原锚管理、跨实例部署及数据库 fencing、防锚回滚、全入口启动重验；受控激活必须另行定义并验证，当前不能 release/enable。
3. F3 全域静止、数据库/文件同截面一致完整、可核验封存；F4 离线恢复、历史单向合并、权限和密钥人工重建。未具备证据前保持关闭。

## 已执行 Windows 验收

- SDK 10.0.405，定向probe构建0 errors / 1 warning，真实Windows NTFS两个独立进程探针13/13通过（含真实符号目录alias与故障latch）；现有定向回归 PluginHost19、TrustedBuiltIn1、ExtraWorkflow13、BackupAudit5、OfflinePreflight8，共46/46，无失败或跳过，增量构建0 errors / 17 warnings；最终运行日志完整且无探针进程残留。未接触正式根或数据，未实现全域freeze或恢复。Linux 独立原生条件及测试另验。
