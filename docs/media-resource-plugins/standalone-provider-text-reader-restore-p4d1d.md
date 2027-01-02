# P4d1d provider 文本阅读授权独立恢复保护

## 范围

延续 P4d1a/b/c 的 durable epoch 与 append-only 文本 grant ledger。只允许数据库当前完整、精确已存在的 `standalone_text_reader_epoch`/ `standalone_text_reader_events` 同库档恢复；不是历史档/跨库迁移功能。两表均空继续旧恢复路径，不初始化 epoch；缺表（既有 missing_table）、只有 epoch、外来新增/删改/旧 revision/旧档/rehashed evidence 都拒绝，不采用旧档作为新授权源。现有 A2/C2c、B1/poster、Graph ACL、publication、source/播放守卫原行为保持。没有注册生产 writer/reader/route。

## 精确链与恢复

- 当前已进入实际 maintenance restore gate/Serializable transaction，guard 绑定实际 context/transaction/gate。捕获当前全部新账本、严格 typed chain、全局 epoch revision↔GUID 唯一对应、current latest allow epoch 必须匹配、historical admin/library/work creation/owner identity、原 provider applied terminal exact operation/request/revision/snapshot、request/epoch 与现有 provider/poster/Graph receipt / preview namespace 冲突检测。不会重新计算旧 RootRuntimeDigest/旧 scope，也不读取账户密码或文本内容来恢复权限。
- 只为新 grant event 表添加导出实际 EF PK 顺序 ReaderId,LibraryId,ItemId,Sequence ASC，manifest 原 alphabetical metadata 不变。Preview 与 actual decode 双重严格顺序/连续序列校验；不将其它表重新排序。当前 event 自FK RESTRICT 保持启用，DELETE 使用当前实际确定行/key+digest DESC 顺序逐行 affected=1；按原备份表优先级/column mapping ASC 插回，owner/epoch 与其它旧表顺序保持。
- 同事务 compare exact captured epoch/rows/identity（包括所有撤销历史），在其它原 guards 后再次核对；无 evidence 不写。已初始化 epoch 生成新的 random GUID、checked revision+1，规范 UTC microsecond。每条末尾 allow 追加一条 restore_revoke，ActorId=0，previous seq/digest、old ScopeJson/ScopeDigest 原样，new epoch/seq/new globally unique request；旧revoke不重复。旧每行 byte-level typed serialization exact 不变，校验完整新链、epoch、无 active allow 同事务实际读回。没有启用授权/授予 source/asset/poster。真正提交后才按既有 RestoreAsync 返回；不自动 regrant。
- 原 BeginRestore Busy 不改变 process generation 或 durable epoch；实际进入后即失效旧 live plan，取消/拒绝/异常且 rollback 保留原 durable ledger。若已有 reader evidence 且 CommitAsync 尝试后抛出，不能判断真实数据库提交结果，返回失败、maintenance gate fault closed，即使驱动报告 rollback 成功也不重试。独立 readback/恢复后的 fresh actual JWT 才能判定真实持久结果；已实际恢复的 grant 永不复活。新表安全恢复范围上限沿原 guard 的有限证据范围（不开展容量/并发专项）。

## 静态候选针对的真实小样（待独占窗口）

| case | 实际断言 |
| --- | --- |
| two_chains | 两个独立真实 reader，interleaved allow/revoke/reallow，ASC export，RESTRICT FK 正常存在；新 epoch/仅active链append，原rows不变，真实 fresh JWT、parent library显式重授也不足，独立文本另显式重授后才读 |
| fully_revoked | 同exact连续两次真恢复，epoch均换且revision增长，原revoked链不追加 |
| old_removed_added_rehashed | 旧allow档、不完整chain、合法重hash替换/新增、逆序、missing_table、旧epoch档均拒，实际rollback保持旧历史 |
| foreign_store | SQLite实际另一 independent store/备份导入拒；PG有限role无CREATEDB，实际同库非同epoch备份拒，不能声称第二PG库 |
| cross_namespace | 真实事务插入graph receipt request冲突/foreign preview冲突双负例均回滚 |
| busy_cancel | 实际background slot Busy无epoch变更；实际进入后原Grant row import前取消，原 rows/epoch 还原、live generation变、旧plan不再确认、原合法allow仍可读 |
| precommit_fault | DB interceptor实际观察新epoch+restore_revoke已在同transaction写入，进入CommitAsync前端异常（对产品外部不可确证即fault lock）；确认原事务实际未提交、旧证据完整，恢复/真实重启后旧原grant仍合法，不假称已撤销 |
| unknown_commit | DB interceptor实际已完成commit后故障，调用失败/维护闭门且不重试；独立same-store读回真实新epoch/追加撤销；真实重启fresh JWT，旧grant不可复活，parent再授权仍无文本权限 |

旧回归另跑 schema-only空档/非空import及epoch-only拒绝（原断言保持）与 C2c completed/pending恢复守卫之一。仅合成 SQLite/独立 PG17.12，真实 fixture/非真实provider。所有结果待实测；当前仅静态候选，不承诺生产开启。

## 精准 SQLite 实证（2027-01-02，Windows）

- 实际产品源码 `f314d43c2c6b52ee6c53cd58b1a0104edcd489c0`，tree `7cbd57e12ca70b1ffd84bbad3354338c5ced5a5d`。SDK10.0.405、单worker Release合法本地缓存，0 errors/77 warnings。
- 实际 8 新 + 2 旧（P4d1a schema-only empty/foreign/epoch-only guard，C2c completed restore guard）真实 TUnit 10/10，实际 exit0、0 failed/skipped。涵盖真实两reader交错链、全撤销二次恢复、旧/删/增/重hash/乱序/缺表/旧epoch拒、真实第二独立SQLite库迁入拒、graph request/preview冲突、Busy/取消、进入commit后precommit拦截真实rollback+restart、真实已提交未知+独立same-store读回和restart后不复活。未运行实际provider、正式库或真实账号。
- 过程仅专属合成SQLite/JWT; process-only env清理36。真实全部退出 own PID0、已精确清理10SQLite/1临时JWT/1空锁11,370,528B；未单独记录Kestrel端口。
- Evidence ZIP 14日志 9,128B SHA256 `7A7436DC453B01EF1B2F69B27EA0CD212F3489B5804BA3C1952117C950F4C764`，Library `libfile_fde3_f-70599c9a57cc8191a5702b9606c42861_3ff19058bffc8191853cb2dd5fdfac3b`。
- PG8静态计划：相同7实际assembly、SQLite build/run SHA，真实每例fresh PGDATA/limitedrole/empty high loopback、已知精确清退；PG第4无第二PG库，不冒称SQLite独有分支；需另独占许可，不已运行。

## 精准 PostgreSQL 实证（2027-01-02，Windows）

- PG17.12 portable SHA256 A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08，actual源码 f314d43c2c6b52ee6c53cd58b1a0104edcd489c0 / QA docs+launcher 15ea3132f273a76f97d807f12d2d0bcf54386a76，同一已验7实际assembly，未重编。8个具名新用例全部真实通过，0 failed/skipped，每例 TUnit exit0。
- 每个独立fresh PGDATA/有限role/实际empty DB/high loopback 验证；实际双reader链恢复/新epoch、全撤销第二次恢复、旧档/旧epoch/缺表/重hash/乱序、namespace冲突、busy/cancel、真实precommit故障rollback/restart及actual committed-unknown/restart后拒旧授权均通过。第4项目PG仅同真实库非同epoch拒，有限角色无CREATEDB；独立第二库导入拒只在SQLite实际证实，不冒称第二PG。
- 每例准确独立高位55643/49319/63897/51354/55815/58768/53298/52757 已拒绝，最终 own PID0/已知owned监听0；专属 PGDATA/temp 清理，脱敏证据保留。106日志 ZIP 33,809B，SHA256 7ABB6867984C5566AFE413D81FBE0F0E0E9AFE4494D5935DF52B50E5E2962A11，Library libfile_fde3_f-7ad1f0e28ea88191b65aab453c41cf86_3ff19058bffc8191853cb2dd5fdfac3b。
- 双库实际18/18（SQLite10含2旧guard、PG8新），当前产品reader/grant仍独立未注册、无真实provider、poster/source/播放授权、无正式部署；后续综合分支回归/B2独立事务桥接需单独验收。
