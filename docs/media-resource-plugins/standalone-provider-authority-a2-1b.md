# A2.1b 第一条独立合成应用事务候选草稿

基于 A2.1a产品 f0bf76c、QA-only 6c3c577。原先独立C盘临时草稿不影响A2.1a真实PG验证，PG已完成并封存19c9741。现轻量落独立验证树，尚未编译、未启动数据库。旧manual/S2、普通provider、真实账号、source/asset/播放均不修改。

- 现有A2.1a确认调用保留，复用其私有durable core：当前唯一preview、明确字段、真实已提交intent、同当前fake fresh detail、scope重捕后才发server私有marker的一次性申请证明。外部/普通内部无marker对象无法申请；应用额外独立default-off runtime必须同管理员/text/intent runtime，且证明仍在同一UTC+monotonic五分钟内。未注册任何新route/host/DI，既有旧权限不变。
- 再次检查真实当前A1.1全人工链、冻结scope，短维护/root/library租约与Serializable，复用原条件行fence。exact pending同context/request/operation/field/candidate摘要，无terminal/旧receipt，重算fresh detail比较。仅首条明确选的无owner空值original_title/year/overview可填，人工清空/未选/title/type/origin/createdAt等不改；provider owner显式standalone-provider:source。
- 原子提交 MediaItem revision+1、独立typed WorkMetadataRevision、最小GraphReceipt和applied terminal；snapshot/receipt均有8192限制，共同UTC微秒时间，DB实际persisted四行精确读取及post actor/root/profile/policy/owner/member/无源检查，证明仍有效才commit。异常/失权、scope变更、未知结果不重派，已提交pending仍隔离。没有资产、文件、grant、public/ordinary route或worker写入。
- 旧manual capture在provider产生后应拒绝而非放宽；旧S2此前同ItemRevision的真实合成双层grant因当前revision变化而失效，不授予新grant。不存在正式mixed read/replay/restore，A2.2需完整独立verifier并与现有S2/restore衔接；不能以该隔离首条应用作为生产可开证据。
- 预备三项真实临时SQLite fixture：正常四行、Applied exact、已授权的旧合成双层grant应用前可读、应用后原grant不改但404、旧人工history404、无源/资产/新grant及marker伪造/关闭runtime/重复拒绝；另一仅QA SaveChangesInterceptor在真实SQL已写、Serializable尚未commit时主动抛错，证明item/history/receipt/terminal全部rollback，原pending保留，product不引入可被fake绕过的fault hook。另测fresh detail期间host变化时pending保留且无字段/receipt/terminal，旧plan不复活。测试当前只是候选源码，实际结果尚无。

A2.2混合人工+provider历史/恢复、新grant/合法精确readback及B/S3另批；禁止真实外部调用和正式启用。
## A2.1b Windows实际隔离SQLite定向验收

2027-01-01 23:46:44 Release增量94.55秒，0错误、78警告（77既有及1条新增test nullable警告）。23:47:37真实临时SQLite/Kestrel新3+原4 capture/intent 7/7（49.503秒），23:47:39纯pipeline5/5（0.465秒），23:47:43纯fields3/3（0.419秒），合计15/15无失败或跳过。原测试工具预览中断未能即时返回最终session，但独立4个完整实际日志均已写出并核实；随后Get-Process dotnet/OpenList.Tests无结果，测试host使用await using，未猜测未记录的端口。

新3实际证明四行同一Serializable事务、原合成双层grant因item revision变化拒绝404且记录不变、旧manual history拒绝、未新增grant；真实QA SQL已完成后在commit前抛错四行rollback、原pending保留；fake中变更scope无字段/terminal/receipt和不复活；默认关闭和伪造marker均拒绝。实际日志SHA256 Release 493F652DD806EC78FB85290DA5F8FAF5B4CB0DC65FD651EFFF4857D26B975CAB，7项capture B400647629C672C8475DA9672AC53B901C70CDA136C37D9877BAD67F982641E5，纯5项 6F64DD3E0D6A5A6DADFAF3EC67BA560143CBCECD38FC1B93B5F976D30FC826BB，纯3项 A76ABDE3C1227D1503D43A06F96CEDA5C0ACCE03ED79E656F1D06E9E651A81B3。没有新的正式route/host/权限或真实provider。真实PG A2.1b、A2.2 mixed verifier/恢复及新grant仍未验证/未实现，默认关闭。2027-01-02用户指令使正式本地main已合并至此前19c9741综合基准，未包含本批独立候选。前文未实测为源码阶段记录，本节为实际结果。

### 真实PG补验准备（尚未执行）

仅QA接线：三项新测试允许已有独占合成PG proof，rollback用同一已核验工厂数据库的test-only sibling interceptor（再次证明实际role/owner/loopback），不允许替代端点、真实库或新权限。修正原1条test nullable警告为既有非空断言后的plan!，测试判据不变，尚未新编译。专用launcher 	ests/OpenList.Tests/run-standalone-provider-a2-1b-pg-qa.ps1 AST零错，Plan精确3项；后续获准窗口先test-only增量+SQLite3 exact proof，再真实PG三API独立DB/role，不接真实provider，关服三证。原ced1cde实际15/15证据保留。

## A2.1b 真实PostgreSQL补验

实际候选07870e3c1085b88efea5805bbc541ec724baba08 / tree77850ee777e39e3e558cadfd5bc1a55ca2cba099（产品ced1cde，QA-only接线）。test-only增量17.97秒，0错18既有warning，原新增nullable已修正。SQLite新3/3建立精确证明（前15/15不重复累加），随后官方PG17.12真实Npgsql/Kestrel三项3/3：四行原子与旧S2 grant revision cutoff、真实SQL后故障rollback四行/pending保留、fresh变更pending；每项独立空合成库/非superuser/非createdb/无membership有限同名owner角色证明PASS，rollback sibling同身份再次校验。同一20源码、6程序集SHA和runner SHA067BE47FBD2FC7D40001EB8BDE198F6177A31238D68A79D935C0BF1FB03E47FA。自己新PGDATA/127.0.0.1:50994/PID17988，独立启动日志IPv4 loopback无socket，关停pidfile无/listener0/PID无/TCP refused/脚本exit0。

30脱敏日志ZIP 13197字节、SHA256 94CC789E4A9FC2A9E5FCE573183E750BD4D57A6B5E533E2BFCEDEF5E2AD46CEB（openlist-a2-1b-dual-a8ae7f1a2bd043f69240607ae5eb6208.zip），不含DB或private凭据。仍未完成A2.2 mixed history/restore和新grant验证、真实SDK/route/B/S3，功能default off。本地main19c9741保持，原先验收aee7f45固定，未自动合并。
