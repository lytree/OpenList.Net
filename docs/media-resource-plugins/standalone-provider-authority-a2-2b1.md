# A2.2b1 简明记录：独立 provider 恢复链完整性

基线 20017eb；真实 SQLite 已验产品与测试 a149e01498e3f006833cab6147386548b291f074/tree de33d231a728048bb45c3cc3e3689d5537c1120e；主分支不动。正式 SDK/入口/权限仍未注册或启用。

- FullBackupService 的既有 Serializable 恢复事务中、删除前及导入后增加独立纯完整性 guard，原 ResourceGraph/PrimaryMetadata/ACL/publication/rename guard 和事务回滚均保留。受限读取 event、typed revision、owner marker 与 receipt action 并集，严格关联 library/actor/work/owner/member/no-file/no-source/no-unit/no-asset/no-ordinary-operation/sync 形状。完整首 Applied 链使用 A2.2a 验证（仅一对 intent/terminal），非应用隔离使用同一旧 manual prefix，仅手工内容、无 provider 字段、无 operation receipt。旧 Media 授权及普通 provider 不变，不接外部 SDK。
- 恢复前后关联 current 四字段、owner map、revision、created/updated UTC、library root/profile 和实际归属摘要精确保存；任何缺失、回滚或非法链拒绝。导入后所有新增完整 provider 链也必须验证。摘要不是全数据库写入者防护；本批不写新 terminal，不变更 epoch，也不获得任何权限。
- 真实合成首条应用后，通过同一实际 FullBackupService 产生五份 manifest 有效但不同的 archive：更改 overview、owners、revision、缺 applied terminal、添加仅合成3字节且 digest 一致的资产。每份恢复均实际进入插入、409 后回滚，原 current/ledger/资产空/ACL 状态保持；正常 archive 完整恢复且旧 ACL allow 全部按旧机制禁用、revision 递增，旧读取仍404。真实 stale pending fixture 恢复后保持唯一原 pending/no provider receipt/history 不增。未在此轮构造真实文件/来源或外部图片。
- Windows Release 78.41 秒，0错78警告（77既有 + 1仅测试的 nullable断言）；真实 SQLite/Kestrel 7/7（含上述完整恢复）、纯 5+3/8，既有 FullBackupTests 全18/18，共33/33，0跳过；测试进程退出、G剩11.48GiB。日志 SHA256：release 9D4E1B1C1ED920846D6567F0EEE40213B72196306DD9E87014B02D564A85C557；capture 49F72E0432899F5ABFE577AC42C0E33003DB9C1C6CBFEDA5686C81D8DFE86421；pipeline 3739D3B452E6EAF5B007BA8F4F7DC8BD51E375EF132C4BC806B1432C685FB4B5；fields 027E7BC813A835FDB994D9D95960470DD2DED1CCA172F8FD2B0F894B9559F670；FullBackup 9AEC36C67870DD45305F687432A7BE9A037269D3E50487E324C930E77FF3D78E。
- 下一 PG QA 脚本 run-standalone-provider-a2-2b1-pg-qa.ps1，SHA256 8411EE5962AD089CDCCD127A599CB7A0E5C901F397D141D20876C29F7366718D，Plan/AST 实际通过、仅首应用及 pending 两个既有真实合成 fixture。QA-only 额外显式 IsNotNull 后消除测试 nullable，仍需下一 SQLite exact proof 编译/重验，再同 SHA 的实际 PostgreSQL17.12 两独立数据库；未运行，不冒称已通过。
- A2.2b2 pending append superseded、b3 restore generation/epoch、c S2 gate、后续 mixed manual、B/S3 另批实施/验收；正式权限保持关闭。

## PostgreSQL 补验（a95c99c1fc230473aebf5c4afd9d6379b53d1cad）

- 同一 QA-only tree 4c53b33ef0594e7b36bee01bf3a52e56e7e5daec；23份源/脚本 SHA、6程序集及 runner SHA256 D9686FCBA9F895B437B1F7547F4F19D3ECF0140C6CF8B506E9220B42641CFE9E 一致。test-only 增量17.31秒，0错18既有警告（新测试nullable消除）。
- SQLite exact 2/2（前述7个合成集成的子集，不重复累计）；真实 PostgreSQL17.12 首Applied及pending恢复2/2，均0失败/跳过。每例独立新空DB/有限owner/loopback/Npgsql，五坏archive实际插入并409回滚、正常restore旧ACL禁用、pending唯一原事件不改；没有真实媒体、provider、正式库、权限注册。
- 自己临时PG PID33720/127.0.0.1:49302正常停止，pidfile不存在、监听0、TCP拒绝；独立复核PID不存在及TCP拒绝。G11.48GiB。
- 证据 SHA256：SQLite applied 62F34CAA4C0F93DEDE4D9DA64EF4844773D2CBF05E573A9D6D3D97E51BAF31A6，pending 780A6676CD0013AD6F17E6B11FFBF1DCB21EB44631A7DD39E0E0E12C657193B8，status 2384E7F8330339BC5D818D451D1BA9E0CD637D6D6420334D90E6136D96727017，build 9C30A27982BF0CE4BD42930CDE7F33B687AF262EE472142222C5B0315FA0EC20；PG applied 986C5ECC71E5A02FC4C6DFA7C176979860D5BBCC68E512CA82F97791DA72D68C，pending 2889503A1691885B3FE37821BDA491E12BA2ACAE8069ACEC28B2E3725A1789FB，status 4DC52E971C3FE0ECE6AE1223F33A145B5CB121D17F02251649046040EFFF4042，server 145B3538A9BC60996B2D1345358FD745E493F52F464B7022ED749940F581A091，applied identity proof 8ED67B506000F171BE80B300E7AA0D4CF8BA50F1CFC796CA9152483FED53C295，pending proof D039817D0B5904A213FBFEF2501FFA0C18F8C5E68622C6059F83BB4A329CA4F4。
- b2/b3/c、后续mixed manual、B/S3未实现，未启正式能力。
