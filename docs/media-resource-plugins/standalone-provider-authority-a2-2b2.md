# A2.2b2 恢复待确认 provider 文本任务隔离

基线 2f541b4；已验产品+测试 9bd6a12e806be2969f8abdded8d1e72f6a7403fe，tree 36abf161cb348e42a83d31c64c11e8a4fcb8f5b3。主分支20017eb保持。未注册、未启用任何真实 provider、用户授权/源/资产入口。

- 私有 FullBackupService 恢复事务在原全部 guard（包括 b1 和 reader ACL）成功后、ResetSequences/Commit 前，严格当前维护恢复态及当前事务，完整有界 event pair；已有任意终态不修改、不再追加。只有孤立 phase1 pending 按原 Operation/Request/Actor/library/work/source/version/expected/三摘要构建唯一 phase2 superseded，ResultItemRevision/ResultHistoryRevision/SnapshotDigest 均 null，实际 UTC（归一恢复时刻与原持久时间中较晚者）。既有18个模型/DDL字段全明示、EF真实映射/BackupSchema类型参数，纯INSERT一行，原intent不写、不伪造 receipt/历史、不重派。逐事务内读回 exact JSON、MatchingTerminal、时间 exact，再 b1 当前完整链验证；异常沿原完整回滚。无新 EF migration。
- 实际隔离 pending fixture 使用 QA-only 独立验证 sibling connection 的 DbTransactionInterceptor，在提交前同一 SQL transaction 查询确认真实新增superseded已执行，抛故障、恢复原唯一pending（无 receipt/history 变动）；正常restore唯一终态，旧intent exact，新archive重复restore不增加，旧pending archive 409（旧 PrimaryEvidence guard）且原终态不消失；fake调用数、手工字段和作品版本不变。已Applied、此前5个manifest有效坏档恢复回滚、正常链和旧ACL禁用以及既有 FullBackup 回归保留。
- Windows Release74.66秒，0错77既有警告；真实SQLite/Kestrel7/7、纯5+3/8、既有FullBackupTests18/18，共33/33、0跳过。进程退出，G11.48GiB。日志 SHA256：release 770C048676B1116E5BD853EE9E361115077455B6286C59D75B6F485394D796E5，capture 0486F01BB36E863C6595278E285939B333FE88C8AC4AD2ED84A52421027821E3，pipeline 5927D8FA4C6283CCF490433FD1BBDE811440107CA62C84609681DAA60A711B26，fields 2D6A586F341A2431D710CFD5BBEE567415833760BE383FD96FE5B8552BD6F6D4，FullBackup CBC613A190918BE8D15CE6ABDBD672EAE6824CC3464123333C12CEEBA81B01D4。
- 真实PG待独占window，QA-only剧本 run-standalone-provider-a2-2b2-pg-qa.ps1 SHA E445ECB66F771A2A0B3A59D5FF30C61157DA99A5EF47D1F98E72CC2FB4F19B57，Plan/AST真实通过，既有首Applied及pending恢复两case，新SQLite exact proof后同一源/程序集实际PG；未运行，不冒称真实PG已验。
- b3 restore epoch、c S2 gate、后续mixed manual及B/S3需独立设计/验收；本批无新权限或真实 provider。

## PostgreSQL 补验（12ee5b127b2d3e9a519ded237d0ba90b6d752c44）

- QA-only tree ca69dc5899ca7115bab7a85cb743bd6711ec72e2；23个源/脚本 SHA、6程序集以及 runner SHA256 8AA1D53EA5FFB82534AE8C020FCD164DBD412FF2FA836E694C7762EB08E72F6C 一致。test-only增量18.88秒0错18旧警告。
- SQLite exact 2/2（前7真实集成的子集，不重复累计）；PG17.12实际首应用+pending恢复2/2，0失败/跳过。每例独立空DB/有限owner/loopback/Npgsql。SQL后commit前故障实际回滚、原pending、正常superseded一次、重复无增长/旧archive409、首Applied及旧ACL规则均通过。没有真实媒体/provider/正式库或权限注册。
- 自己PG PID9008/127.0.0.1:62788已正常停止、无postmaster.pid、监听0、TCP拒绝；独立复核PID不存在/TCP拒绝，G11.48GiB。
- 日志 SHA256：SQLite applied 9E67879E8FDF9FDB4D91364D67077693042616CA82FC8C06EE83F04127AADACC，pending D35C8B306C0C6C2E59C092E926D100C1CDF9615AD23637708988C4BC837C0123，status 88209F90F616294CE0276A4C468401AE05AC2D1D478D55258F975F8F675CFE0C，build 2A818CFE819C9113D8CE3C32230EB8FA15773F212EA004539F773B56917C77C0；PG applied 771A24043D0C6EB6F1B97C4F19328B891BA1E6D6C4E0D7B20E73745631CE8601，pending 1C1E282C51761DABF2C5E637C7B23DDBA84A1ED59FE554F4B62B1A1712A91516，status 829D4E48EE531CECA0630A9F391E715A4AA0AAEF4BD17D285104A4C585D8C5BE，server EEEF812E1D914EAEC76EA1C8536876C536E1F7AB5CEB43869D7948EBE2083392，applied identity proof DE5141569BBCB2077609CF0A6557DD9D3C319A2CA75983E9792A4F59A9CC6B5F，pending proof 1F4EC8A65FDAE0FEC7AC37DA9B73E1CB8E77027CB2D8307F633ED9E9C92D018E。
- b3/c、后续mixed manual、B/S3仍未实现，正式入口关闭。
