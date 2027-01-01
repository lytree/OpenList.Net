
# A1.0 独立刮削文本 authority 与合成 transport（候选）

基线为已验收独立分支 aee7f45bf1ea3bc7fe57f8321efcc2a2d12471f7 / tree b2447b75c7932ae038503fbe34094c6281ed0483；新候选独立分支 work/standalone-provider-assets-20270101，原验证分支及 main 不动。遵循 da64e12 的后续设计；独立专项不改变已验收产品功能。本记录仅 A1.0 首批候选源码，尚未执行定向编译/测试，不表示正式可用。

## 约束与证据接口

- 新 StandaloneProviderTextRuntime 缺省关闭（false、管理员ID=0），无配置入口、DI 注册、route、真实 SDK host 调用；新 IStandaloneProviderAuthorityCapture 是内部服务器证据接口，不是 capability、客户端输入或凭据，不读取真实DB、授权或用户。当前只由本次纯合成 fixture 提供独立 fake scope，没有生产 capture 实现。
- 每次请求必须精确同一正值 actor=当前隔离管理员=库创建owner、同库同work/revision/policy、合法root identity/version、root configuration+runtime digest、完整历史 digest、当前有效 UTC auth proof、owner/membership/policy/item revision；显式检查独立S1/primary gate、当前环回认证管理员、当前普通未保护私有库、合法当前root、创建及完整历史证明、无文件/unit/source/asset、当前已配置可信 official host 等证据。数值层要求纯 manual chain 的 itemRevision=historyRevision+1。A1.0 的这些字段由合成 fixture 证明，不冒称已完成实际 HTTP/DB 权限捕获。
- 当前 policy 复制为不可变 snapshot，并沿用已有纯字段 planner 的 exact policy digest、已知 source/language、manual owner 和人工明确清空保护；原真实普通 OfficialPrimaryMetadataProviderResolver / PrimaryMetadataService Capture / 旧目录 owner/ACL / 旧worker / mutation/普通源能力均不改。只有 source allowlist、当前官方 host alias/1.0.0/独立 standalone GUID instance/配置 revision+digest 一致方允许 fake transport。当前真实 provider settings/config 实际摘要和可信 SDK binding 未实现；旧 resolver 的 IsConfigured bool 不当真实独立 authority 使用。
- 内部 text transport 接口只有 SearchAsync/DetailAsync，四字段值及受限 ID；没有 credential、settings、URL、图片票据、Artwork、path、file/stream 或写服务。检索参数由当前可信作品 title/year/type/language 派生，不接任意外部 ID；选择必须为该次搜索可见候选，TMDB ID为正整数、其余受限 opaque scalar。任何字段之外的原 provider DTO 不进入 transport。
- 人工步骤：显式搜索一次、显式选择详情一次、显式字段确认重新读取一次，对比仅产生内存 proposal（未应用、不创建 MediaItem/operation/receipt/history/BLOB/ACL）。每次 transport 前后重新捕获严格相同 scope；scope变化或超时后已有计划永久失效，跨 pipeline 不能接受旧对象。UTC/monotonic 双TTL五分钟；字段确认内存一次性消费，即使失败也不自动重发，历史持久重放属于A2。所有 fake异常失败关闭、不切换 source、不自动重试。
- 初批合成五组用例等候独占Windows定向执行：default-off和所有错误证据拒绝且0 transport、纯文本明确链1 search+2 detail且人工clear保护、遍历 actor/session/root/profile/item/history/member/policy/config/host变更前后不复活、错候选/跨 pipeline/TTL/候选内容变更/异常停止、确认前后重捕获和单调过期。现有离线 planner 3项为此前已验的独立基础，预计本批定向回归这3项及新5项，不能在真实运行前称通过。

## 后续分批（未实施）

A1.1 需独立实际 authority 捕获和受信 fake host：以真实隔离数据库的现有 AdminAsync/ManualAdminAsync、CaptureManualAsync、完整创建和manual history链、root config/read lease、当前 source配置/host绑定为证；不以本文件的布尔合成证据当真实权限，不从客户端反序列化 stamp。具体正式 SDK/真实外部操作仍需评估批准，默认不注册或启用。A2独立operation/receipt、mixed history、原子持久与restore；B首版仅管理合成对象独立approval/严格PNG验证，普通用户对象ACL另决策；S3另行设计。独立文本权绝不等于资产、源、下载或播放权。

## A1.0 定向验收结果

Windows 单并发 Release 增量（包含 Media/Server/Tests），85.01 秒，0 错误、77 条既有警告。真实执行 StandaloneProviderTextPipelineTests 5/5（2.805秒）及 StandaloneProviderCandidateFieldsTests 3/3（0.457秒），0 失败、0 跳过。仅合成内存 fake，未启动测试服务、数据库、实际 provider 或网络；无生产 route/DI、ACL、资产、播放、源路径变化。原已验分支 aee7f45 与 main f2b14df 保持原值。前文待执行指编译前候选阶段；本节为其实际验收结果。A1.1/A2/B/S3 仍未实施。
