# A2.0 独立文本操作证据模型与迁移候选

基准 A1.1 6c8e1ab（新2/2及前8/8），专用 work/standalone-provider-assets-20270101；原验收 aee7f45 / main f2b14df 固定。当前仅源代码与静态检查，尚未执行迁移、编译或任何数据库。

## 新增最小持久结构

- 独立 `x_standalone_provider_text_events` ，不写入或复用会被普通 provider worker 使用的 `WorkMetadataOperation`。PK (OperationId, Phase)，unique (RequestId, Phase)，item/phase查询索引，ownership ItemId Restrict保留证据；不记录明文 token、凭据、provider 原始 JSON、路径、图片、文件或源权限。
- Schema v1：OperationId/RequestId GUID + phase 1 intent/2 terminal；actor/library/item/expectedItemRevision/expectedHistoryRevision、SourceAlias仅 tmdb/code、ScopeDigest/CandidateDigest/SelectionDigest，UTC RecordedAt；phase1 pending且无结果；phase2 applied/rejected/superseded/unknown。只有 applied 生出 resultItemRevision=expected+1、resultHistoryRevision=expectedHistory+1、snapshotDigest，其他一律 null。数据库约束检查单行形状、GUID/版本/ID/修订/摘要长度；tracked规则进一步验证大写SHA256、UTC时间、禁止修改/删除已有证据、终态需完整匹配意图（运行时和备份守卫）。数据库角色任意原始写入可绕过tracked校验，不能宣称抗DB全写者；不存在实际写入 A2.0。
- 双库20270102100000/01 StandaloneProviderTextEvidence additive迁移仅建表、索引、约束，前一迁移数据/现有权限和普通行为不变。空表允许Down/Up；非空证据拒绝降级，禁止删除事实。两套独立手工同步的 EF snapshots/target models 需要 HasPendingModelChanges 和真实SQLite/PG迁移证明。
- BackupSchema EF自动发现表，并将排序置于ownership后；PrimaryMetadataRestoreGuard 对新行形状、同OperationId唯一intent/terminal配对、当前记录逐行摘要进行capture/verify；旧档缺失或改写已知事件拒绝，原已有备份/restore检查保留。此时没有实际writer/dispatcher，且未新增恢复自动重派。旧备份若无新表，当前严格schema校验可能拒绝；不自动补入或捏造证据，需要独立兼容决策和验收。
- 尚不能保证新事件与当前MediaItem/完整mixed历史的联合恢复语义；A2.2另实现捕获当前值/owner-map/revision、校验restore后完整链与独立operation/receipt，pending恢复追加superseded、epoch使旧计划失效。不得据此开启业务。

## A2.1/A2.2 后续最小安全事务

- 服务端明确选择、当前授权和plan绑定成功后，在新唯一operation/request意图内记录有限摘要。不得从搜索/预览/崩溃恢复自动发出provider请求；网络期间不持DB事务或租约。现阶段只合成fake、无真实外联。终态可查询，unknown绝不自动重发；后端唯一phase2防双消费，所有请求/字段/候选不同拒绝，最终回执同一当前authority+完整结果revision才准重读。已消费/过期/重启/restore计划不可复活。
- 短持既有maintenance->root read->library lease；Serializable内重捕当前真实权限和root/profile/policy/history及host，现有owner/member/policy/item条件行fence，验证exact current与fresh detail及选择摘要。只填当前真正空且无manual owner的original_title/year/overview，不能填明确清空、覆盖title、人工作品身份、未选字段、当前已有provider值；只write规范字段并增加item修订。独立typed WorkMetadataRevision(既有PK ItemId,Revision)+明确新kind/source alias/安全opaque external id、before/after owner-map/四字段及摘要/operation/request；GraphReceipt只保存最小绑定和摘要，已有8192上限保留。四部分MediaItem+history+terminal+GraphReceipt同事务，要么一起提交，要么一起回滚。实际事件intent先存在但应用失败需明确terminal；不改变旧ordinary pipeline。已存在manual回执不能重写，主数据库未授权。
- Mixed verifier从S1 creation沿完整连续序列逐项区分旧manual(保留现有严格证据规则和旧快照)与独立provider v1(独立event/receipt/source/item scope/选中字段/前后owner-map一致)，人工后续修改provider字段才提升manual，保留原provider快照。单个旧history或同名者不可放行。S2 work grant scope已有item.Revision和双层grant证据；每次metadata revision增加，旧grant失效，不自动授予。未来provider history read需完整独立验证、普通目录/用户DTO和播放源保持不变。
- A2.2备份必须明确已知事件/receipt/metadata current item字段/owner-map/revision不可复活旧记录，恢复老/被篡改档纯隔离DB试验、事务失败回滚。原ResourceGraphRestoreGuard保护receipt/ownership，PrimaryMetadataRestoreGuard保护旧history等，MediaGraphConsumerRestoreGuard禁用所有restore grant；新增mixed proof尚未完成，恢复时不能将合成事件等同真实写入授权。

## 定向验收计划

3项纯合成/临时SQLite/PG复用的测试：纯pair规则和只Applied有结果；真实additive迁移+空降级/升级、原普通数据与原no-file guard不变、backup mapping及snapshot一致；合成独立Work的event唯一性、tracked不可变、DB形状约束、非空拒绝降级、restore guard已知terminal缺失拒绝。当前仅测试源码；PG必须使用后续单独授权专用高位loopback实例、独立DB/role与关闭证明。全程不新增实际权限、不触发provider/asset/source、无生产接口/正式数据。A2.1业务写账、A2.2 mixed/restore及A2.3正式接入未实施，B/S3另批。
## A2.0 Windows SQLite与双EF模型定向实测

Release增量84.38秒，0错误77条既有警告。真实执行3/3，0失败、0跳过，9.441秒：实际SQLite迁移前后、空Down/Up、原普通记录与no-file guard不变；事件唯一、SQL形状、tracked append-only、非空降级拒绝、已知terminal缺失 restore guard拒绝；真实SQLite和Postgres EF relational model均 HasPendingModelChanges=false，连接在检查前后均为Closed。未实际连接或启动PG；后续需独立合成实例真实PG迁移和保护。该模型实测不是数据库双库实测。当前没有业务writer、真实provider/route或新权限，完整mixed/current item restore仍未验，保持默认关闭。前述未执行描述为源码候选阶段，本节为实际阶段结果。

## A2.0 真实双库最终定向验收

实际验收候选 3e5b3d1c0be1aa89e26ce030346f3baff073611d / tree a336783af98bdada12509d305307b51e602a2c87（产品f295263，QA-only launcher），同一Release runner SHA256 47025D8D4EB17C05A548DE1549017DE00FF1DA3561F9A9596E15C96D3701109F，15源SHA及6程序集SHA逐项一致。SQLite证明3/3（含离线双EF模型，非重复累加）；实际独占 PostgreSQL17.12 2/2，每方法独占新空DB和非superuser/非createdb/非createrole/无membership有限同名owner角色证明PASS。真实执行A2 additive空Down/Up、原普通记录及no-file guard仍在；event唯一性、SQL形状、tracked append-only、非空降级拒绝，一项旧terminal缺失的restore guard拒绝，未写任何真实业务字段、grant或asset。新的PGDATA，127.0.0.1:62605，唯一启动日志IPv4 loopback无socket，自己PID28852；结束确认PID和pidfile不存在、listener0、TCP ConnectionRefused、脚本exit0。

已脱敏证据ZIP：24日志/文本、10315字节、SHA256 5E52D0A4F553734DAC80E8C08354CA0B8C3CB651EFA9826E0721DE3CBFA68EB3，不含DB或private凭据。库文件 openlist-a2-0-dual-7d5765bca38f49239a04f48cb435b74c.zip。此结果不是完整应用回归，也未验证整套mixed/current-item restore、真实provider/生产route、A2.1写账或A2.2/B/S3，默认关闭。
