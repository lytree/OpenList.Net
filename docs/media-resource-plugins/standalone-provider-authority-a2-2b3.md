# A2.2b3 恢复代际与独立文本 plan 失效

基线 95383f4；真实 SQLite 已验产品/测试 a146f45b0e68646becdd9757a6ac21b3fce3130b/tree 3799bb119ae99f5d9274df7c24fa6ab9e85ee66c；main20017eb不动。启动、provider、权限、资产和来源仍未注册/启用。

- BackupMaintenanceGate 的真实 accepted BeginRestore 在现有锁内生成新的非空 Guid；Busy/正在恢复/故障锁拒绝仍按旧行为，不改变 generation。成功、校验失败及回滚都不复用旧代际。旧接口/其他写入、ACL/权限/播放逻辑不改。
- 仅独立 provider 当前捕获验证 HTTP DI 中同一个实际 concrete gate，已有 read permit/roots/library lease 范围内读取 generation 并绑定 StandaloneProviderAuthorityStamp；拒空/替代/恢复中，搜索/预览/确认/intent/apply 既有全stamp精确一致，事务末再次验证。历史已持久scope摘要不重写，不由 generation 授权。
- 两个新增实际合成 fixture：当前合成库实际成功restore、失败archive已经进门后，独立旧search/preview及旧确认被拒、零额外fake、无intent，除generation的其余当前stamp保持exact；Busy拒绝不换，替代gate和恢复中不能capture。真实durable intent后in-flight fake 已经开始的异步callback执行真实restore，b2追加superseded，旧fresh结果拒应用(no receipt/history未增)，fake不能撤回、实际调用量不增加。旧 b1/b2 恢复/故障/ACL、原纯文本字段与既有普通备份测试均保留。
- Windows Release105.14秒，0错77旧警告；真实合成SQLite/Kestrel9/9（2新增+7原）、纯5+3/8、既有FullBackupTests18/18，共35/35，0失败/跳过。测试进程退出，G11.48GiB。日志 SHA256：release 09E54268C70B618AD0DB9EB620DF3E3BD4466A5448039B79BC52A11B90E17C0D；capture 82EB18D97206405E855D09C84EDF7C9D1C1F0CE59B544D433E03F2CBB4AD1568；pipeline B7CE13CAF83B5AECB795F1840CA80A3E66341C9BD95F6891B8D5A7C98A0A4FA8；fields A795A024C1C526CA1C1DB3CEE4D0D3A0127221B33C4D2A3E8EBA72172A0F968E；FullBackup B2EAA398315940FB946BBA13D584757A38CDE3427EA12B4BA73504D97A24BF14。
- 真实PG两个新增 fixture 尚未执行。独立脚本 run-standalone-provider-a2-2b3-pg-qa.ps1 SHA A0E4517E822DE1E7C27186E1583E69CADE4E0E8E82EA50105F2B7A7401F89B0C，Plan/AST实际通过；待独占相同SQLite exact proof及同源PG17.12。
- A2.2c S2 cutoff（不授新grant）、后续mixed manual及B/S3另行审查，正式入口保持关闭。本批generation不是跨进程可恢复的授权或真实令牌。
