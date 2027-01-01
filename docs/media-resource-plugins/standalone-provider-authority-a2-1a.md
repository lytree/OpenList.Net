# A2.1a 已授权合成环境的独立持久 intent 候选

基于已双库定向验收的 A2.0 3a136e0（产品f295263），当前仅源码与静态核对；未编译/测试、未启动数据库。原验收分支和 main 固定。

- 新 `StandaloneProviderIntentRuntime` 默认关闭且指定管理员必须同 A1.1/S1 当前授权。真实 journal 为封闭的未注册内部实现，供隔离测试直接构造，未注册生产 route/host/DI、无真实SDK或真实账号。既有 A1.0 纯文本比较入口不变。
- 独立 new confirm 从当前 pipeline 内已明确选中的 preview 获取 server-generated OperationId、用户明确 RequestId、有序字段列表（先冻结副本）、candidate digest。仅允许同pipeline、非过期、当前双门/管理员/根/策略/完整旧人工证据且 preview single-use；只选真正空且无manual owner 的 original_title/year/overview。保留人工清空和已有值；不写候选字段。
- 先由真实journal短持 maintenance->root read->library lease + Serializable，私有持锁 A1.1 capture core，原外层认证仍比较进入前和结束后的证明。因 MediaLibraryLease 非可重入，不能嵌套调用外层capture，也不公开无锁core。独立intent另外要求显式非offline正profile revision、owner/member/policy/profile/library root/item条件 no-op fences（业务字段不变），实际当前scope/配置/完整旧历史反复重捕；同OperationId/RequestId、已有任一GraphReceipt request或同item尚未解决的pending拒绝。提交独立pending event后才释放租约且二次重捕，才允许fake fresh detail。
- ScopeDigest / CandidateDigest / SelectionDigest 局部摘要绑定，不保存 raw provider detail、JWT、路由、凭据、原配置或媒体路径。A2.1a只落已确认pending intent；无结果revision/terminal applied、无MediaItem/历史/GraphReceipt/asset/grant写入。fresh detail后严格比对同source/已选候选/字段、当前scope，成功返回仅内存proposal（不是持久应用）。失权、未匹配、异常、commit未知或取消不自动重派；已提交的pending保留隔离，后续即使新pipeline/新请求也不能绕过 unresolved pending。A2.1b会另做原子 terminal/history/receipt/apply 与明确失败审阅，不提前启用。
- 两项合成测试新增于 A1.1 既有真实隔离SQLite/Kestrel fixture：真实已有登录、建库、创建/手工编辑生成证据，确认fresh fake detail进入前可查已提交pending且不存在DB transaction；相同request/preview与新request unresolved不再发fresh detail、人工字段及历史/授予不变。负例错误字段、默认门、已有GraphReceipt、scope变化皆在确认dispatch前拒绝；dispatch中scope变更保留pending且新pipeline不复活。此处“重复零调用”指确认fresh detail；明确新的搜索/预览可以产生各自合成读取，不算重派确认。

A2.1b、A2.2仍未实现：独立typed history/receipt/terminal与item字段原子提交，混合链及恢复验证、S2每work revision失效与真实权限入口审查必须先完成；现有旧manual capture拒绝provider混合历史，S2旧读路径不具有新增mixed verifier，因此只能在隔离fixture准备代码，绝不注册/开放真实provider/API/grant/资产/源/播放。PG A2.1a 实际验证另排。B/S3另批。
## A2.1a Windows定向真实验收

Release增量83.19秒，0错77条既有警告。新2+原2项临时SQLite/随机高位loopback Kestrel真实fixture 4/4（32.278秒），A1.0纯pipeline 5/5（0.401秒）、fields 3/3（0.469秒）；合计12/12，0失败/跳过。实际证明pending独立提交且DB transaction已释放才fake fresh detail，已有GraphReceipt/重复operation-request/失权与未解决pending拒绝进一步确认dispatch；同库新pipeline无法复活，原四字段/人工历史/grant与asset未变化。全部临时host和测试进程退出；未测真实PG A2.1a，未连接真实provider、生产DB/route或用户权限。前文未实测是候选时记录，本节为实际结果。
