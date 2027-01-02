# B1.1b 独立一次批准与合成 PNG 内存候选

候选 `810fc79f38e322707049959e85c84f01407cc9cc` / tree `07d611e64ee493d9ecbe13d957b10a116da29d49`，main20017eb 保持。未注册/default-off，无真实 SDK adapter、外部 provider、URL/path/ticket、网络图片、资产持久写、任何授权或生产 route。

- 独立具体 B1.1a 当前 authority 每次真实复捕等于同一 stamp；仅显式 poster，prepare 仅 typed descriptor（opaque GUID，exact source/external kind/host+config/chain/snapshot，detail digest）；无图片 bytes 或额外 text 调用。私有 pipeline marker、随机 nonce、同 descriptor id、kind、明确 approve；本 pipeline one-use Interlocked，错确认/取消或过期也消耗，其他 pipeline 不能偷用且不消耗本计划。UTC与单调计划期限5m、每步15s实际取消+单调；先复捕、fresh descriptor 同一、再次复捕，然后唯一允许合成 fetch。非 durable 跨进程保证，不能当实际 provider 调度或写入票据。
- 合成返回必须描述符完全一致、image/png、source SHA合法、≤2MiB；对独占输入拷贝验证 SHA、复捕、真实B1.0 managed PNG校验（跨程序集纯窄验证入口，没有授权）、双SHA、clean canonical；最终完整复捕通过才能得纯内存候选。候选只保留独占洁净字节，读取副本，原输入/传输缓存不持久化。不允许用此候选授权写入/读取，不自动重试、不产生业务 receipt/BLOB/grant，未注册真实读取。
- 新真实临时SQLite/Kestrel合成fixture：真实先首文本链，未授权/默认关/错kind,nonce,id/跨pipeline/重复/过期、当前host/token或fresh detail变化、描述阶段超时，零 fetch；八次 fake fetch 七拒（错descriptor/MIME/digest/超限/坏PNG尾部/restore epoch/fetch超时）、一次实际PNG成功（1×1 RGB、dual SHA、独立复制免外部数组修改），取消不派发且一次消费；旧 text 1 search/2 detail、2历史/2event保持，无新grant/普通asset/operation。
- Windows真实单worker Release102.44秒0错77已有警告，临时SQLite/Kestrel 11/11（新1旧10），text5/5+fields3/3+PNG5/5，共24/24，0失败/skip，全部退出，G10.88GiB。实际日志SHA256：source `BD307D43C84334BAF59593BB6943D3CDE8B2A5FBB0A9EDFCCCB6AECC475DA91F`；release `2D39A401D148663C7A48370DBD551AF25D4C7E3304C369473C7CBB5B4EDE522B`；capture `E724E602944D888445088D9EEFAA50052092E58566FA355927566698CF5DC1D0`；text `51B75ED6DF450C0A95CE920ADF52CBD61B3F43A7BE5D06FE7A1F183DFF295CD2`；field `245F1659868FB56FF745F3F63CE915EFD81CFB7FD21FE1DE1DDA2AB347E695A4`；PNG `B42EC68C0C8B1FD421271D6D9B6334C25B34D24108F7966C56EB4CB003F062DC`。
- 新QA-only exact单例 `run-standalone-poster-b1-1b-pg-qa.ps1` SHA `5931AE491FE91407A2C523794D4C2600F56EBFA6B9EB958CD0A93E3929C3380F`，PS AST及Plan真实通过，32源/脚本6程序集+runner精确；待独占 SQLite exact proof/真实PG17.12新空DB有限owner/高位loopback，未运行。

B1.2 durable append-only intent/terminal、独立海报对象和预算/备份/恢复保护，B1.3 管理读取、B2 用户独立对象 ACL、S3 均未实现。真实 provider 或对象请求/源/播放不能由此内存管线推出权限。

## PostgreSQL 精确补验

- QA-only `f0db0d7bea6edd2864e05799bc508ec3df138163` / tree `6aeeb5b4b5a7f9bf655cfb3336584f7d9086cc10`，32源/脚本+6程序集和 runner SHA `7A00C16F092843322B936915F9BF062EB2C413D9C02B4D0810C370964A986F2D` 同一。test-only26.71秒0错18旧警告；SQLite exact1/1（前24子集）、真实PG17.12合成1/1，独立空DB/有限owner/Npgsql/loopback，显式一次批准、拒复用、同源scope复捕、合成7拒1成功，零资产/权限新增，未触正式数据库/真实provider。
- PG PID16128/127.0.0.1:58116 正常关停：pidfile不存在/listener0/TCP拒绝；再次独立核对PID不存在和三证，G10.88GiB。
- 日志SHA256：SQLite case `847698ABE9327448DEE76141B90F9FFD595926FD72955C7686185A3CA491293A`、status `1B644CA85AB3B21ED6F5247189913455FCBEAC949E5C5C44236F3253F23F4E6B`、build `42177C52D79949A851B67AB143466C78BD59ACB3DB82D558AB7928D484A373C3`；PG case `75FD03BFB3FE0F3F7AD549BF46C9D90AF74AA24522EB5AE8D964BC0D395E438D`、status `09FFFAF6B78AD99D8904CC72A289BE4E1691E3CAE000D3A7947E22BE24F06562`、server `8347EFBEA086377638249E7F7513AE5B960B23C0F9C74C781C1024F5C3D9D3CD`、proof `062001C671D9B8B022AA160EA956DE6CAD2BD6FDFC2DD4E32BABAF59E88817B3`。
