# P4d1c standalone provider-backed text reader grant writer

Independent, default-disabled and unregistered internal writer. No production
route/DI, actual source/provider, poster grant, old S2 permission or restore
rotation. Existing P4d1b reader entry still authenticates its own current
JWT/account before and after private neutral target data capture. A writer
review authenticates exact configured real admin and separately loads
identified reader account; never forges, borrows or requires target JWT.
Review contains only exact target/action/sequence/scope digest/nonce/expiry,
not metadata, tokens or credentials. No text is returned by writer.

Private once-only bounded nonce, five-minute UTC + monotonic expiration,
exact actual originating request DbContext/Mount/gate and real admin proof,
explicit expected sequence, whole ledger hash, actual scope & current live
generation and durable epoch. Global exact request/nonce conflicts against
all relevant graph/provider/poster/reader request & preview namespaces
refuse. Any failed/cancelled/expired confirmation consumes its nonce.
Allow requires no prior event or explicitly revoked latest state;
stale old allow cannot itself renew authority. Explicit revoke can copy the
prior immutable scope without reading original text or loading target
account, root eligibility or current library reader grant. It requires
current rightful admin and exact library/item identity/ownership, current
epoch and last allow. It cannot cross changed ownership or borrow old scope
for access; no automatic repair or system restore-revoke writer.

Confirmation serializable transaction, maintenance/root/library short
leases, exact identity/admin/current ownership and optional target scope
row fences, twice current authority/entire-chain recapture. First explicit
allow only may initialize one unseeded durable epoch if ledger empty; event
(and initial epoch if needed) atomic. Pure chain exact previous hash/seq,
timestamp and epoch validated. Actual stored whole chain and current scope
twice reverified before known commit, then independent new actual DI sibling
same logical store readback with original private origin/admin/session,
current epoch, grant digest and complete event equality before report.
Cancellation or uncertain commit never returns success or retries. If the
administrator's expressly approved event truly committed and all current
independent reader proof remains valid, a reader may see that durable
grant; if scope has changed it is denied. Unknown commit remains unknown
to caller; no reapply or nonce reuse. Existing nonempty restore closure is
unchanged; P4d1d will add explicit new durable epoch, ordered export/restore
and irreversible restore-revoke separately.

## Planned exact real tests (not run)

- Real independent admin/target, existing library ACL + new event, no old
  graph or S2 grant, request collision, no duplicate, actual restart same
  isolated DB/storage and fresh JWT; actual durable epoch/event stable,
  fresh live process and mount runtime changes, same stable config.
- Real explicit revoke after target disabled/ACL revoked, SQL probe checks
  revoke projects identity and never text fields, immutable prior scope,
  fresh explicit regrant after renewed actual current library ACL.
- Expired/cancelled nonce, actual library scope change, process maintenance
  generation change (not full restore), fresh actual admin relogin, foreign
  writer and actual copied SQLite fixture cannot borrow nonce/origin;
  original approved current request still usable exactly once.
- Actual initial two-row transaction rollback and actual revoke rollback,
  prior chain unchanged.
- Actual unknown allow commit, unknown revoke commit, known commit followed
  by caller cancellation, and actual postcommit target state change making
  independent readback refuse success. No repeat application.

All tests use isolated synthetic identities/storage/local fixture providers
only. Proposed actual SQLite9, PostgreSQL selected same test names in
separate approved window; physical SQLite copy branch is SQLite-only,
not PostgreSQL evidence. Actual same-store host restart tested only if
the exact real fixture succeeds. No strict full regression, formal DB,
real provider, production grants or capacity/concurrency testing.

## 精准 SQLite 实证（2027-01-02；Windows）

- 实测产品与用例对象：`ee47caa3a6392ee6cebf78b7a66d5eda9c197ca8` / tree `1f8e501a166a71a0806c2fde8e183a7d674629fb`。
- .NET SDK 10.0.405；Release 单 worker 本地合法已还原缓存，0 错误、77 warning。真实 TUnit：9 新用例 + 1 旧 reader guard = 10/10，0 failed/skipped，实际退出 0。首用例实际 RestartFixture 同库与稳定根、fresh JWT、不同运行时根摘要，grant 持久可读；第3用例 SQLite 独立库和跨 writer proof，另覆盖 nonce、取消、过期、scope 变化。真实 revoke 后账号/库ACL缺失与显式再授、SQL 不读文本、两类原子 rollback、已提交取消及未知 allow/revoke、目标变化拒绝同库独立成功读回均通过。未启动真实 provider、正式库或生产权限。
- 实际环境变量 process-only 清除36、独立合成文件11 SQLite/1 临时 JWT/1空锁在真实自然退出后精确清理 12,488,736B，own PID=0；未记录单独 Kestrel 端口，不冒称逐口验收。
- Evidence ZIP 14 日志，9,214B SHA256 `D293E7B18464FF6D40FC0409C7377DABE681B86162987175157086DF4FFB3934`，Library `libfile_fde3_f-75deb951cc08819187834d6789c14942_3ff19058bffc8191853cb2dd5fdfac3b`。
- PG17.12 launcher 仅静态准备：固定相同7程序集及实际 SQLite build/run SHA、逐例 fresh high loopback PGDATA/有限role/空库；需独占窗口授权方可运行。PG 第3用例不将 SQLite 的复制库断言冒称PG复制；共同的跨writer/epoch/nonce/权限逻辑仍实测。未执行PG。

## 精准 PostgreSQL 实证（2027-01-02；Windows）

- 实际 PG17.12（官方 portable archive SHA256 A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08），同一已通过的 7 assemblies，source ee47caa3，QA docs+launcher 7d59315。未经重编，9 个具名用例全部实测通过，0 failed/skipped，每例 TUnit exit 0。
- 每例真实新独立 PGDATA/有限独立角色/实际空库/高位 loopback；真实 host restart、撤销/再授、未知实际 commit、取消/rollback、独立读回变化均通过。PG第3例不声称SQLite独有的复制DB分支。
- 9 个各自高位端口 63691/56411/57300/49868/65401/65278/60093/54664/54337 已拒绝且专属进程/单独监听均0，actual PGDATA/合成临时文件清理，只有脱敏证据。ZIP 119文件，37,659B，SHA256 303203245DF563FBD1914C2EB8D557765375D9A502AC502889DC2213D06A13CB，Library libfile_fde3_f-0e89cc63e3c48191a96e37895051dde5_3ff19058bffc8191853cb2dd5fdfac3b。
- 总计双库 19/19（SQLite10含旧guard，PG9新）。仍未注册生产writer/reader、未开放旧S2/真实provider/任何source或poster，restore仍仅旧schema gate，P4d1d另行。
