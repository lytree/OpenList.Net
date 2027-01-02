# P3-S2 管理后台跨 HTTP 确认桥（静态设计，待实施）

**状态：** 已审查设计，尚未修改 A2/C 的任何签发器、writer 或正式路由。P3-U1 前端真实 18/18 + TypeScript 通过；P3-S1a 隔离只读接口已静态提交 `e0ba1fd4b23012ec0b7dd691dbc756f487fb1783`，需实际六项 HTTP 验证。S2 还依赖 C 组当前恢复/独立授撤读权限及各线集成。不是发布承诺。

## 用户已暂停的三个方向

- **真实刮削供应商接入**：停止实际 provider 协议/凭据/出网与配置对接；仅现有明确隔离合成 source，用于管理交互验收。
- **资源库来源与播放联动（S3）**：暂不开发，不增加来源、文件、ResourceId、挂载关联或播放功能。
- **容量与并发专项**：暂不运行大数据量、并发负荷；既有容量安全限制保留。小范围授权、一次确认、原子性与失权保护是真正安全功能，不删除。

## 跨请求问题与边界

A2 的 `StandaloneProviderTextPipeline` 搜索/预览对象绑定其 private `planOwner`，`PreparedDurableConfirmation` 由内部 marker 签发；C 的 `StandaloneProviderContinuationConfirmation` 则保存 request-specific HttpContext/DbContext，并以真实 review nonce 作为持久 OperationId。P2c2 的候选缓存也绑定当前实例和权威。这些对象不允许直接存入跨 HTTP cache，不允许用客户端 DTO、scope digest 或旧权限重新构造 marker。不能在确认时才生成新 OperationId，否则未知结果的精确回执只靠易失内存映射，重启即失证。

S1a 没有 confirm/readback 路由，preview 返回的 operationId 仅隔离显示。**S2 另建服务端 private review：** 预览通过时签发最终 operationId（同一 ID 将落到 DB event/receipt）。有界 64、UTC+monotonic 最长五分钟，不延长 S1 搜索 expiry。存储只包含 immutable 安全合成候选/详细四字段、available/protected、真实当前 authority 摘要、exact actor/token 摘要、origin DB 非密钥身份摘要、恢复代次、scope 和 expiry；不保存请求对象、DbContext、plugin 实例、连接字符串/凭据/原始令牌、外部 ID 或任何用户数据副本。合成 fixture 内部 ID 可作为私有绑定，绝不透传。

跨 HTTP confirm 必须在实际当前 admin/JWT/owner、root、policy/history、当前 host/config/restore 复捕和 origin store identity 一致后，一次取用 private claim；错 caller/session 不能烧掉别人的 handle，合法 owner 的过期、错误选择、变化或取消不能复活。仅服务器内部 marker 可签发 claim，客户端提供 operationId/requestId/selectedFields/expected scope 只是 selector。任何 UUID 与现有 graph、provider、poster、新读授权 event 和相关 preview 命名空间冲突都拒绝；持久写前再次在真实事务及 scope fence 中按现有合同复查，不承诺已暂停容量/竞态专项。

## A2 first 独立适配

在 **原** `StandaloneProviderTextPipeline` 内添加窄的私有 adoption 路径，继续使用原 marker/owner。当前请求中新建实例，实际复捕同 scope，使用私有缓存的合成行与详细值重做纯 projector，精确等同原预览/保护字段/selected；无额外 search/detail。在内部由自己的 private owner 发行与 server-issued operationId 相同的 preview，原 TTL/start 不续期。既有 A2 公开/内部旧入口仍保持原检查，不接受任意 operationId/claim。

严格 S2 顺序：

1. 现有 A2 durable journal 已知提交，并额外由实际独立 DI sibling context **同一 store** 读取精确待处理 event，验证 operation/request、scope/candidate/selection digest、无 terminal/receipt、当前真实权威与余期；未知提交、跨库复制、失权、恢复、取消均不 dispatch。
2. 只进行一次明确合成 fixture 的 fresh detail；严格重新核对原合成候选字段/ID绑定与 scope，仍需独立同库 pending 证据，不使用 S1 “任何 pending 均拒绝”的普通路径处理已证明的私有在途操作。
3. 原 A2 atomic writer 完成四行/事务/当前 scope fencing，已知提交后额外使用 actual sibling same-store readback，严格核对 terminal/history/receipt、当前 item+field owner、相邻版本及 raw/provenance 摘要。真实未知提交不返回虚构成功、不自动重新写入。

A2 已验收的原内部链仅保证其既定合约；额外同库 pending/readback 为新 S2 独立桥，须实际小范围双库验收。

## C continuation 独立适配

仅在合并 C 已验证的 continuation 源码后，使用其现有 `IssuedIntent` marker、private nonce、`PreparedContinuation` origin-store proof 等。新窄 adoption 在当前 request instance 中以 private claim 的最终 operationId 作为合法 server-issued `ConfirmationNonce`，使用已保存合成候选/detail 和现在明确选择的字段重建 ReviewPlan（不外呼/不续期），再进入原 ConfirmSyntheticIntentAsync → C durable journal+actual sibling pending verify → 一次 synthetic Fresh → 原 AtomicApply+actual sibling verification。旧 marker、same-store、全命名空间、proof/receipt、owner/root/epoch 校验完全保留。第二轮仅现已验证的 first+typed manual 历史；第三轮、未知或 pending、变更 scope 和 restore 不授权。

## 只读未知回执

拟议 GET /readback 只接受原 exact operationId/requestId/scope/source/canonical selectedFields，由当前实际 admin、owner、root、history/epoch 再检查，严格验证该 durable event、原 receipt binding/选字段/相邻版本和当前 metadata。只有确证真实 committed terminal/history/receipt + 当前 authority 时返回 applied；pending/notFound/unknown 不是“没有提交”的证明，不触发 writer/任何 provider，不重新签发 operation。若同账号但已换 token、scope/epoch改变、重启后无法证明原 binding，保守拒/unknown；独立当前 admin 历史审查可展示已确证历史，不能冒充原操作返回成功。不输出原始 JSON、路径、token、外部 ID、历史图、文件或播放授权。

## 实际验收计划（小范围，未运行）

- HTTP first round：search=1、preview detail=1、durable pending+真实独立 readback **先于** confirm fresh=1，事务后真正同库 sibling 验证四行/精确字段，原其他数据不动。
- 伪造 claim/operation、wrong actor/session/store/candidate/selected protected 字段、版本/TTL/host/epoch/restore、global identifier 冲突拒绝；原 permission/reader/Graph 路径保持。
- 真实失败前后：pre-commit save rollback、unknown commit/no terminal、实际 commit后失权或 readback不可证、fresh字段变化、迟到取消；任何重复 POST 不二次 fresh、不重派。只读 GET 可证明已实际提交的当前结果时才展示 applied，否则仍 unknown。
- C second round 使用原已验链与严格同库，two history only，mixed/pending/third/旧 ACL 拒绝。测试 SQLite / PostgreSQL 隔离真实数据库、明确 synthetic supplier、无正式账号、真实供应商或真实业务数据。
- 通过后再由根代理决定一次综合真实 Edge 亮暗/窄宽、后台集成/公共 gate 的范围及最终发布，不提前开放。
