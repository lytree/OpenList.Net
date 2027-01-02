# A2.2b3 恢复代际与独立文本 plan 失效

基线 95383f4；真实 SQLite 已验产品/测试 a146f45b0e68646becdd9757a6ac21b3fce3130b/tree 3799bb119ae99f5d9274df7c24fa6ab9e85ee66c；main20017eb不动。启动、provider、权限、资产和来源仍未注册/启用。

- BackupMaintenanceGate 的真实 accepted BeginRestore 在现有锁内生成新的非空 Guid；Busy/正在恢复/故障锁拒绝仍按旧行为，不改变 generation。成功、校验失败及回滚都不复用旧代际。旧接口/其他写入、ACL/权限/播放逻辑不改。
- 仅独立 provider 当前捕获验证 HTTP DI 中同一个实际 concrete gate，已有 read permit/roots/library lease 范围内读取 generation 并绑定 StandaloneProviderAuthorityStamp；拒空/替代/恢复中，搜索/预览/确认/intent/apply 既有全stamp精确一致，事务末再次验证。历史已持久scope摘要不重写，不由 generation 授权。
- 两个新增实际合成 fixture：当前合成库实际成功restore、失败archive已经进门后，独立旧search/preview及旧确认被拒、零额外fake、无intent，除generation的其余当前stamp保持exact；Busy拒绝不换，替代gate和恢复中不能capture。真实durable intent后in-flight fake 已经开始的异步callback执行真实restore，b2追加superseded，旧fresh结果拒应用(no receipt/history未增)，fake不能撤回、实际调用量不增加。旧 b1/b2 恢复/故障/ACL、原纯文本字段与既有普通备份测试均保留。
- Windows Release105.14秒，0错77旧警告；真实合成SQLite/Kestrel9/9（2新增+7原）、纯5+3/8、既有FullBackupTests18/18，共35/35，0失败/跳过。测试进程退出，G11.48GiB。日志 SHA256：release 09E54268C70B618AD0DB9EB620DF3E3BD4466A5448039B79BC52A11B90E17C0D；capture 82EB18D97206405E855D09C84EDF7C9D1C1F0CE59B544D433E03F2CBB4AD1568；pipeline B7CE13CAF83B5AECB795F1840CA80A3E66341C9BD95F6891B8D5A7C98A0A4FA8；fields A795A024C1C526CA1C1DB3CEE4D0D3A0127221B33C4D2A3E8EBA72172A0F968E；FullBackup B2EAA398315940FB946BBA13D584757A38CDE3427EA12B4BA73504D97A24BF14。
- 真实PG两个新增 fixture 尚未执行。独立脚本 run-standalone-provider-a2-2b3-pg-qa.ps1 SHA A0E4517E822DE1E7C27186E1583E69CADE4E0E8E82EA50105F2B7A7401F89B0C，Plan/AST实际通过；待独占相同SQLite exact proof及同源PG17.12。
- A2.2c S2 cutoff（不授新grant）、后续mixed manual及B/S3另行审查，正式入口保持关闭。本批generation不是跨进程可恢复的授权或真实令牌。

## PostgreSQL 补验（0d21bbf96bb15d4f644f20a36b779fee02c6e190）

- QA-only tree 291b98309b7fc8bb8c1ded5dbc5e9d9f43cfed77，25源/脚本 SHA、6程序集及 runner SHA256 5C68125BFBCBB286C15FEA6346C10CA9B199A2977869F06AD7D805EE48143C44 一致；增量test-only26.66秒0错18旧警告。
- SQLite exact2/2（前9子集）；PG17.12真实新增restore generation/inflight 2/2，0失败/跳过，每例独立新空DB有限owner/loopback/Npgsql。实际成功/失败恢复、Busy不换、替代gate拒、旧预览零额外fake、inflight恢复后superseded且旧结果不应用，全部双库实证。
- 自己PG PID21880 / 127.0.0.1:61268 正常停止、无pidfile、listener0、TCP拒绝，独立PID/TCP再次核对。G11.48GiB。无正式库、真实provider/权限。
- 日志SHA256 SQLite generation C76E46BBBB59F8BDB554BDD2C5E61C4E2AC0AC9856D231437D93825F096FF0C6、inflight 8A061CEB133806795FF4F7AD169852B90D4C2B4D8405F689C3113EB01BF13EFD、status FC5224B0CB1A5941CE3BC0708A90B0AD93311FD43DBDAC2F7058A900F336FCF4、build 91259E38069B5407DE86EF951E6E948CEACAF8B24727A0583A50D446DB9AE1C0；PG generation 2701D2CE80CEFFA02A9F82C8C99FE72FA9E65ADFD89B5D7C87FBC5CFAF6D3E6B、inflight 675F5B4C332FA08E002DEAE30A1EE792D84E01B242D196388D6B51913E54F071、status CEA247FAD77A71279AB859DA7A0B174C9EB64300F9C1F3DF697DBB1C7EADED71、server 68D960AAD715AD35CC8F3F3D0DFFB7CF835197E7698195FF2F7972CAE1D4F953、generation proof A9DB0E828DF0DC7DBCB27007074E991A2C0204132B6F444B99223DE8926B8F85、inflight proof E79430A0FE8A47A2583444273A3C63ADC510BD4E9A0EC92AA74365EA44DCCD17。
- c、后续mixed manual及B/S3未实施；正式保持关闭。
