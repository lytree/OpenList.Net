# A1.1 服务端独立文本 authority 捕获候选

基于 A1.0 bc3df8a 的定向合成8/8，继续独立 work/standalone-provider-assets-20270101。原验收分支 aee7f45、main f2b14df 固定。本记录当前为源码候选，尚未编译/实测。

## 实际只读证明及明确边界

- `StandaloneProviderAuthorityCapture` 未注册到任何 DI、route、实际 provider 或正式 host。仅在隔离测试进程手工构造。独立运行开关 default off，当前请求必须经现有 `ManualAdminAsync -> AdminAsync -> AuthenticatedAsync` 实际重复验证同本机 HTTP、当前有效登录 token/actor/epoch、指定管理员与 S1/primary 运行门；不接客户端 stamp，也不产生新角色/用户授予。
- 短持既有 maintenance -> root read -> library lease；复用原 `CaptureManualAsync` 真实私有、非保护、非 offline、owner/member、当前有效根、独立 no-file/no-source 工作、创建证据、四字段 manual owner 及旧操作/资产拒绝；额外拒绝 sync receipts。当前确切库/作品/版本、policy/source/language/实际 profile 内容 digest、root 当前 catalog/configuration/runtime 双摘要，在临界区内再捕获。释放 lease 后才允许 A1.0 fake text transport；pipeline 每次前后重新执行捕获，未改变旧接口。
- 当前历史限制128条，严格创建回执唯一、同 actor、原创建 revision 1/类型/身份/实际时间、合法字段、连续 manual 行与回执一一配对、requestId/preview/绑定动作/ordinal、快照摘要与 owner/membership/policy 证据形状、完整 manual owner-map 逐项重建（明确清空仍由 manual 持有）；末尾必须精确等于当前 DB 四字段和 owner-map。多条/缺失/不规范/损坏或超预算历史关门。旧回执 fingerprint 只验证已有格式、绑定和不可分离行的一致性，不宣称可重新计算所有历史运行时/原政策状态或能抵御拥有数据库全部写权限者同时重写历史；任何真正 provider 结果持久化/恢复须 A2 新独立 ledger 设计。
- Host 仅固定合成配置证据回调（无真实设置、凭据或实际提供者），必须使用 A1.0 原有具体 official alias、版本1.0.0、独立 GUID namespace、配置 revision/digest/source/type 校验；配置变化废弃本次内存计划。实际 SDK/host settings 可信摘要和实例隔离仍须独立设计与审批，既有 DirectoryWork-only resolver/真实 provider Capture 不改，不接外部请求、图片、真实文件或播放。
- 新两项合成测试使用既有隔离 TestWebAppFactory 的随机高位 loopback、临时 SQLite、既有登录/建库/创建/人工编辑真实 API 产生证据；测试专用 DefaultHttpContext 保持实际登录 token 且 capture 再验证，不新增 route/正式请求。只调用未注册候选+计数 fake；正常明确三次文本调用且不落业务；负例真实 scope/host/policy/profile/root/member/历史变化，拒绝后不得复活旧计划。任何输出与记录不泄露 JWT、真实文件或配置值。当前未实测。

## 后续

A1.1 实际生产 host 绑定、真实外部provider、正式route/DI、应用事实/回执/混合人工+provider历史 A2、B 独立对象 ACL/字节和 S3 真实源均未实现、未授权；不从文本 authority 推导任何资产/媒体读取权。仅等根协调单并发增量 Release + 2 新合成测试及 A1.0 8 项定向回归。
## A1.1 定向实测结果

Windows 单并发 Release 84.11 秒，0 错误、77 条既有警告。实际合成 SQLite 与随机高位 loopback Kestrel 的 StandaloneProviderAuthorityCaptureTests 2/2，21.466 秒；A1.0 pipeline 5/5（0.598 秒）及既有字段 planner 3/3（0.368 秒），均0失败、0跳过。独立测试 host 通过 await using 退出，全部进程结束。成功路径实际只读候选1 search/2 detail；跨 scope/host/profile/history 等负例不发布计划、不写候选字段或新 grant。原证据链不能重算全部历史 fingerprint 的限制仍保留，未测试真实 provider、PostgreSQL A1.1、新生产路由或持久资产。前文待实测表述是源码候选阶段，本节为实际完成验收。
