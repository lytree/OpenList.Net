# C held proof / B2 独立授权边界（未开启 B2）

实际读者与管理目标审查各自通过独立 C callback 型 internal proof seam，仍不注册任何 B2 route、grant、body，不能读取图片或正文。实际JWT/当前双ACL/typed history/完整C grant chain/epoch的原判据不变。持相同实际 request DI 的 maintenance→root→library lease 到 callback end（未来B2必须紧邻响应写前重核并在callback内完成bounded flush），handle私有构造，无caller DB/任意目标重用，无正文DTO，只能作用域内 fresh recheck，任何证据变化sticky失效、callback退出后不可重用。必须至少一次成功fresh RecheckAsync才报告callback成功；异常/取消/遗漏复核不能成功；不允许用 admin review伪装目标JWT或继承阅读权限。管理员review实际admin JWT、独立指定target account/parent ACL/现有exact text grant，两次真实捕获，Binding无ReaderAuth，仅admin proof供管理审查。First-only raw anchor与C canonical history digest严格独立，P4b/C2b mixed合法文本仍FirstPosterAnchor=null，不授权B2。C与B2新增 own ID/epoch的双向命名空间及B2 restore另综合候选专审；当前branch base尚无B2已映射schema，不提前查询B2表。真实provider/源/播放未启。

## 实证 SQLite

- 原C冻结ref 8f89bd79b9a2e082f25e1fc26b585ba75bd96454。独立held branch base 428b0268cb97585ed1ba7d053b21c022bf0181fa，实际产品/QA commit 3bba5be89a93e6eef033c3aa2575ff329c4c9375 tree dc618334227434761b9cbba8722781867499b3ac。
- SDK10.0.405，Release singleworker本地合法缓存 0 errors/79 warnings。实际合成SQLite/Kestrel 8新+原d1b first guard=9/9，0 failed/skipped，TUnit真实退出0：dual ACL/first anchor/公共锁不重入；未复核/异常/取消release；实际reader JWT替换sticky与实际撤销；独立admin target review/no inherited reader/错误target；target ACL/account变化；current epoch/graph request namespace冲突；真实已完成mixed manual+second各无first anchor。无真实图片/provider/正式权限。
- 精确甲方独立临时环境process-only清除36；own PID0、自然exit0，9SQLite/1临时JWT/1空锁共11文件/10,293,280B已清理，保日志未读临时JWT。未记录单独Kestrel端口。
- Evidence 13日志ZIP 9,044B SHA256 B1E7B6E6EF3D64D01D2BA9976D4659CB9A4E4C2F73B89ECA0AB72A9AD07062F3，Library libfile_fde3_f-d85dd72377bc819192c4eb25d6d5bb45_3ff19058bffc8191853cb2dd5fdfac3b。
- PG8仅静态launcher，相同7实际程序集及SQLite build/run SHA、逐例fresh independent PGDATA/limited role/actual empty/high loopback、精确闭停；等待独占授权。后续与B2已验schema进行综合命名空间独立验收，不能提前开启图片读。

## 实证 PostgreSQL

- 同源码 3bba5be89a93e6eef033c3aa2575ff329c4c9375 / docs+launcher b5456f7275839867600884a1e487e5bf67691e3b、相同7实际assembly SHA，未经重编。实际 portable PG17.12（原archive SHA256 A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08），8新具名全部真实通过，0 failed/skipped，各TUnit真实exit0。
- 每例fresh独立PGDATA/limited独立role/实际空库和high loopback；reader JWT/current ACL/first-anchor、held lease/异常取消、actual revoke、admin target独立复核、target权限变化、C epoch/现graph namespace、mixed manual和second无first anchor全部真实。无实际B2 schema交叉namespace/图片正文/真实provider开启。
- 8专属高位58414/56117/61154/56271/49769/54690/52793/50553均逐例refused，自有PGDATA/temp清理、最终own PID0/既知owned监听0；106脱敏日志ZIP 33,183B SHA256 CC837AB3834CB45C98A2498AE2C5205920DAD212F6A8C18C62E596520730AFAD，Library libfile_fde3_f-07085b4f641c8191b0809ea658c62f9b_3ff19058bffc8191853cb2dd5fdfac3b。
- 双库17/17（SQLite9含旧d1b guard、PG8新）。新综合base后独立C/B2 own ID双向冲突测试与B2独立授权/撤销/restore/body另审，不能将held proof作为独立B2权限。
