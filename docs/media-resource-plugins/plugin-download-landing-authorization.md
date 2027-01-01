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