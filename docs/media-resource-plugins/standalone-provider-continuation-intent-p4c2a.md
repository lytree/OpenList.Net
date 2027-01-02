# P4c2a — independently gated durable continuation intent

## Implemented subset

Default-off internal confirmation wrapper owns its separate C1 planner,
immutable normalized review candidate/selection and separate private,
one-attempt confirmation nonce (future operation ID); ordinary C1 displayed
digest/nonce cannot be submitted as a durable proof. The issuer's private
marker, same exact clock, monotonic expiry (five minutes), and one-time journal
consumption are independently checked. No production routes, DI registration,
real provider implementation, apply seam or reader entitlement.

- Actual current JWT, local administrator, library/root/owner/member,
  current policy/profile/host, restore generation and complete previously
  accepted single-provider/typed mixed manual chain are double re-captured
  under maintenance → root → library leases, serializable transaction and
  six exact existing no-op row fences. No old C1/first/P4b capture is widened.
- Exact global graph-preview/request/operation namespaces include the
  independent review nonce. Append a single phase-1 text pending intent
  only, with fixed scope/candidate/selection digests and UTC microseconds.
- The independent pending capture refuses any different event, receipt,
  terminal, poster, ACL, asset or physical source. Of exactly three event
  rows it may remove only this actual field-exact unique in-flight intent,
  then verifies the original full two-event completed prefix via P4a and
  compares real current authority, last manual row/receipt and chain digest.
- Known actual transaction commit is necessary but insufficient; an
  independent scoped untracked same-store read must confirm exact pending,
  and full current/pending checks must succeed before a single synthetic
  fresh detail is invoked. No actual provider transport is used. Fresh
  result must equal previously selected candidate, including all text fields.
  Private prepared proof captures immutable pending stamp and expiry only;
  it is not an application, terminal, receipt or reader authorization.
- Unknown commit, cancellation, expiry, mismatch, authority change and
  failed verification cannot dispatch again or retry. Persisted pending
  remains intentionally isolated. The business path writes neither item
  fields, typed revision, GraphReceipt nor terminal. P4c2b atomic apply and
  P4c2c restore (including known exact pending quarantine) remain separate.

## Actual accepted source and Windows tests

Code commit `4f82d1e08579ce4892fd1ad6101fed3007a42b4a`,
tree `7c2deb9663c618cc79915d9b7a41ad839f3ae1f1`.
Only four new files — no modification to existing product/old first, C1,
P4b, ACL, poster or restore files.

| File | Git blob | SHA256 canonical LF |
|---|---|---|
| src/OpenList.Media/Endpoints/Management/StandaloneProviderContinuationConfirmation.cs | 6419b86b5ae012ee0e4ff179adf0b53ef657a341 | 1C7E26BDD94A85E6E21C7EA6DB1765B896F2FE36BE1046A8B575EC6ED2CBEAC4 |
| src/OpenList.Media/Endpoints/Management/StandaloneProviderContinuationIntentJournal.cs | 7afa854f99e24ed2fc1a20aaa8c54e4e14c76da9 | 7AD71649C7999A11D79FDCAA261BAF85691BC01902F1DB81DEDC3DF54ADDE2BF |
| src/OpenList.Media/Endpoints/Management/StandaloneProviderContinuationPendingAuthority.cs | 91294a5fda5a6015fb7b3b1ec8540afb7ddd085e | D009D30A74A621A1E8C389C5EF1FC5E540A9ED502F28650C1A65D0985D58343C |
| tests/OpenList.Tests/StandaloneProviderContinuationIntentTests.cs | 3f1af729c07d13510679f26c4628adfed7fbe1ac | 95E5D811586D93C28CE83EBE0DF3DFAF97139BC9389EE64D28677936E1723D93 |

Windows SDK 10.0.405, existing local NuGet artifacts verified 137/137;
no duplicate restore or cache copy. Full referenced Release build
`--no-restore -m:1 -p:UseSharedCompilation=false -p:BuildInParallel=false
-p:RunAnalyzers=false` succeeded 0 errors, 77 existing warnings (74.04 s).
Verified 36/36 cleared process-scoped QA environment variables before SQLite
was explicitly enabled with an isolated temp fixture; external plugin
loading, FTP, SFTP disabled. Exact single-process TUnit each exit 0,
total/pass 1, failed/skip 0. Four new real SQLite/Kestrel tests and one
previous affected C1 guard, 5/5:

| Test | Duration |
|---|---:|
| Continuation_intent_real_pending_commit_readback_once_and_exact_frozen_prefix | 9.983 s |
| Continuation_intent_real_unknown_commit_never_dispatches_or_reapplies | 8.928 s |
| Continuation_intent_real_bad_fresh_detail_stays_pending_without_redispatch | 8.543 s |
| Continuation_intent_real_cancelled_fresh_detail_stays_pending_without_redispatch | 8.482 s |
| Continuation_real_completed_mixed_authority_and_readonly_nonce_provenance | 9.066 s |

Positive test includes actual restore epoch before the intent, host/expiry,
collision, cross-wrapper and C1-display nonce failures, then actual independent
same-store read showing committed pending before its one synthetic fake
detail; original frozen business/history/receipts unchanged. Real
transaction-committed interceptor then throws to model unknown commit: the
pending is durably present but fake calls stay zero and retry/new plan fails.
Fresh mismatch/cancellation each leaves exactly one pending, one fake call,
no terminal or re-dispatch; prior business/history remains byte-equivalent.
No actual provider, production DB, meaningful asset/grant or user data.

Evidence eight safe files, 6,966-byte ZIP SHA256
`4918709D9292AB15B7CD418767F6C235FC73FAB557A5896EB232DEC642B23890`;
Library `libfile_fde3_f-e5cfdc9c6344819185deaa82424934bd_3ff19058bffc8191853cb2dd5fdfac3b`.
- build log SHA256 `2E2DF78063814615635F4A4EC84ACB7B9384A26A8286A3D72710902334E2F18A`
- run-status SHA256 `D2391286A7C49E19E9CA37CE78F25127A216C1557E0C4B6666D00FFC20F1419C`
- process-env proof SHA256 `FB72E47F586F3E86A50E81B3060943579B7752AC1F2ACD36AE5B7ABEACFA2CF1`

Accepted seven output assembly SHA256:

| Assembly | SHA256 |
|---|---|
| OpenList.Media.Domain.dll | B9BDC237B55D36C029B60CF93962E1D090AFF41BC64A4A0882C0350AB6591861 |
| OpenList.Infrastructure.dll | 0A04BC2B46BF50065032A32EE225C2F095518B693ABBC43A1EB2749C091F7930 |
| OpenList.Server.dll | 079153595C6D41AF48E6E92956E2F1E0CDBF01204F50B26377AABE5C2D1F2DB4 |
| OpenList.Media.dll | 78552C88065E051FADB6F80E7BA453B07C275975F7E3C20F063B59A5A8C4B5EE |
| OpenList.Migrations.Sqlite.dll | 93DC559F9685C2E3C02D2EFEE4FE6DAC117DAF2C895BAA2DEF97069F54D900BD |
| OpenList.Migrations.Postgres.dll | EC1F59913DBB6AC77EFC9E4AF0857ED7974E7ACE0A041C0088B504641886C29D |
| OpenList.Tests.dll | CAA8AD8396A042BC12FDBA83132F2615E30F2F7E09E5011811419D3151455AF8 |

All five test processes returned successfully; exact owned process path
CIM verification found 0 remaining dotnet/test/MSBuild processes. No
individual Kestrel port IDs are exposed in summary logs. Only verified own
temporary directory was cleared (five synthetic DBs, temporary JWT, empty
lock, no content read; resolved absolute path and no reparse point). Original
main `20017eb3710c5f910da6dbb686d6a117d91181e6`, 1131 untracked unchanged.
No merge/push/release or formal service change.

## Planned PostgreSQL narrow run (not executed)

Separate approved exclusive window required. Same exact accepted code
object, 7 assembly hashes and Windows evidence hashes; no redundant build,
cache/restore or five-case repetition. Existing known PostgreSQL 17.12
portable tool binary archive verification. Three exact real tests only:
- `Continuation_intent_real_pending_commit_readback_once_and_exact_frozen_prefix`
- `Continuation_intent_real_unknown_commit_never_dispatches_or_reapplies`
- `Continuation_intent_real_cancelled_fresh_detail_stays_pending_without_redispatch`

Cancellation covers the consumed in-flight nonce and durable pending with
actual cancellation; bad detail already has actual SQLite proof. Each case
uses a fresh independent PGDATA/role/empty database and random high loopback
port, actual limited-role/owner/empty proof, no previously used cluster.
Verify exact own PID/executable/starttime/port, stop and prove refusal
before next; clear only private verified synthetic fixture and preserve
sanitized evidence. First failure stops remaining cases. No real provider
or production access. Atomic application and restore support are deferred.

## Actual PostgreSQL narrow acceptance

The three-case PG phase was executed, after reconnecting Windows and
revalidating the exact accepted source, all seven assembly SHA256 values,
original Windows evidence and the proven portable archive hash
`A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08`.
Actual PostgreSQL 17.12; no redundant build or Windows test re-run.
Source `4f82d1e08579ce4892fd1ad6101fed3007a42b4a`;
docs/launcher-only commit `224f27f640498dab1d2db65d3c896623b4028db3`
(tree `25caf8c76dd32644df036f76f7983a7299385d14`), launcher SHA256
`B4EE41EF58593E53F377C6CCF62D9C6BA6AD5924CECE7D8323E5714F50C1AE1E`.

| Case | Actual PG result | Duration | Exact own QA high port / PID |
|---|---|---:|---|
| Continuation_intent_real_pending_commit_readback_once_and_exact_frozen_prefix | total/pass 1, fail/skip 0 | 15.333 s | 53959 / 28184 |
| Continuation_intent_real_unknown_commit_never_dispatches_or_reapplies | total/pass 1, fail/skip 0 | 13.045 s | 52481 / 36596 |
| Continuation_intent_real_cancelled_fresh_detail_stays_pending_without_redispatch | total/pass 1, fail/skip 0 | 12.433 s | 55605 / 39844 |

Each real case used new independent PGDATA, a unique limited role, new empty
owned database, actual loopback endpoint/identity proof. All three
naturally returned exit 0. All exact own postmasters stopped independently,
pid files absent and high ports refused; subsequent read-only checks found
0 exact owned PIDs and 0 listeners. Three private/temporary fixture pairs
were removed only after verified owned process closure, absolute path and
no-reparse checks. No other QA cluster or production DB accessed; no
real provider, user data or reader/asset entitlement. Original main
`20017eb3710c5f910da6dbb686d6a117d91181e6` and 1131 untracked unchanged.

Evidence ZIP 12,778 bytes, 40 sanitized files, SHA256
`1E659418BB94EB98F3162349D59BFC45CC3E44D79630CC865216BF03BA5A5815`;
Library `libfile_fde3_f-5a82b83126188191a03c74be9335984c_3ff19058bffc8191853cb2dd5fdfac3b`.
Status SHA256
`BDBA07F5311C1A93B3321F7AECA40C6D7A81A7065E68FCB98647E238021A4EDE`.
No temporary DB, credentials, JWT or raw private log in the archive.
C2a selected evidence: 5 Windows (4 new + prior C1 guard) and 3 actual PG
= 8/8 targeted. This is durable pending evidence only; no application,
mixed pending restoration, terminal or new grant is enabled.
