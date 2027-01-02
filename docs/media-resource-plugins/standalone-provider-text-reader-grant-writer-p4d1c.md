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
