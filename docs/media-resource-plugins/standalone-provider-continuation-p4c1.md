# P4c1 — independently gated completed-mixed continuation preview

## Contract and boundary

This is an internal/default-off offline preview/planning seam, not a
registered route, DI capability, provider search/detail adapter, durable
intent, application, restore import, text/asset entitlement or playback
permission. No production library, provider or user file participated.

- Independently acquire the existing maintenance → root → library ordering
  and twice recapture P4b's actually verified single-provider completed mixed
  history. Require the latest row to be a genuine typed mixed-manual step,
  its exact graph receipt and current owner/member/policy revision, the
  actual local administrator JWT proof and restore epoch, mount/root/library
  profile/policy and configured selected host. The old first-only
  authorization/history code is not called as a continuation authority.
- The existing read seam checks exact standalone identity and absence of
  physical source/file/unit/path/asset/poster associations; this continuation
  adds denial for any graph reader grant (including disabled history).
  Any pending/non-applied or extra provider evidence cannot pass its strict
  P4b completed-chain capture. No new authorization is granted.
- The candidate and detail are supplied as explicitly synthetic text rows;
  their normalized identity and text values must match exactly. Only
  `original_title`, `year`, `overview` that are both actually empty and
  completely unowned can be selected, in canonical order. Human clearing
  retains manual ownership and is never eligible. Existing/provider-owned
  values and the title are protected. No actual search/transport executes.
- The private instance-limited 64-entry nonce plan expires in five minutes
  (real timestamp + monotonic clock), and the first preview attempt consumes
  it even on failure. The current actual authority must match before and
  after planning/preview. Stale scope cannot revive an attempted nonce;
  another planner instance cannot use its nonce. The digest is explicitly
  review-only and no durable write proof leaves the planner.
- Real second provider dispatch, durable pending/terminal, atomic apply,
  multi-provider restore and independent layered mixed-reader grant/ACL
  remain separate review and implementation work. The old ordinary
  first-only or legacy reader paths are unchanged.

## Actual accepted source and Windows runtime

Code object `267935f541b6b3bf74289acada45ce771e2ec00f`,
tree `db9e07aa535f8bcd38b05c08b32d3c0a6c1dde18`.
Only two added files, no previous product/test files changed:

| File | Git blob | SHA256 canonical LF |
|---|---|---|
| src/OpenList.Media/Endpoints/Management/StandaloneProviderContinuationPlanner.cs | 6e3f9812d7051d1e3ea7f00d4279a848889c7ec7 | 93277BC56233A53429BE3BEA187CE2AC5A70692405D737141FB1AC6DCB581A33 |
| tests/OpenList.Tests/StandaloneProviderContinuationPlannerTests.cs | 3fa9d84673d6e9f48ebe4aa2a95dcbe503c25484 | 963738BE03CBB9F71DA29A08DD88D161D3931C899E8BEB405B9CAB9964A391DF |

Windows SDK 10.0.405: existing validated local NuGet assets 137/137,
no new source restore or cache copy. Same full OpenList.Tests project
Release build with `--no-restore -m:1 -p:UseSharedCompilation=false
-p:BuildInParallel=false -p:RunAnalyzers=false` succeeded 0 errors,
77 existing warnings, 84.32 s. Original test runner (not reduced harness),
process-only env cleared and verified 36/36, SQLite pinned, temporary
fixture only, FTP/SFTP/external plugin loading disabled. Four new tests and
one prior affected P4b guard each ran in separate processes, one at a time;
every actual exit 0 and total/pass 1, fail/skip 0.

| Test | Actual Windows result / duration |
|---|---|
| Continuation_pure_selection_protects_existing_and_cleared_fields | pass / 459 ms |
| Continuation_real_completed_mixed_authority_and_readonly_nonce_provenance | real SQLite/Kestrel pass / 9.513 s |
| Continuation_real_pending_poster_evidence_blocks_without_mutation | real SQLite/Kestrel pass / 9.021 s |
| Continuation_real_restore_epoch_and_pending_text_block_private_plan | real SQLite/Kestrel pass / 9.446 s |
| Mixed_manual_actual_override_clear_replay_and_current_authority | previous P4b real guard pass / 9.096 s |

The real fixture creates the existing first provider result only through
fake text transport and the existing isolated A2 writer, then actual typed
P4b manual edits. Tested: first-only rejection, real JWT/loopback, host
config, profile, owner/policy revision and IDs, candidate/detail mismatch,
single nonce and cross-instance rejection, expiry, actual set+clear
non-backfill, exact unchanged current/history/receipts, disabled ACL reject,
pending-poster refusal, and actual backup restore epoch plus pending-text
refusal. The continuation planner itself did not mutate the test DB or
dispatch any provider; fixture evidence creation and restoration are
explicit test-only setup.

Evidence ZIP 6,914 bytes, SHA256
`864DCD5A60B95CBC796B747B28B724355D531F70988016DE906E895EB4EC18DF`;
Library `libfile_fde3_f-eb5898cc6edc819185e958aff650765f_3ff19058bffc8191853cb2dd5fdfac3b`.
Eight safe files; no test database, temporary JWT, provider credential or
other user data.
- build log SHA256 `420DC76EC67560EBC85CA75412BBC8846D792288DBCD3366A5E316F5F479A887`
- run-status SHA256 `35A4EA9E1CE77F34B258B390BB947480274960A23B9DB97C6AFDE9D9BBCF85D4`
- launcher safety proof SHA256 `FB72E47F586F3E86A50E81B3060943579B7752AC1F2ACD36AE5B7ABEACFA2CF1`

Accepted actual output assembly SHA256 (future exact PG should use these
without unnecessary rebuild):
| Assembly | SHA256 |
|---|---|
| OpenList.Media.Domain.dll | DD36D934411137078DD85AAC2F1CEC67F8F5E9E986A3937178899B50E6F2FB10 |
| OpenList.Infrastructure.dll | 665E53371A3FA1BBBC92CA3B8B1EE4C0556BB93E5B0F340CD47711721EFB9C2D |
| OpenList.Server.dll | 19D25A7BF6E418F6270E577D691BD94E8A75D64636D316C2B933D133EC25FE5E |
| OpenList.Media.dll | C6B59638E83C3751DE189ABCCD4430BB1D2BBD5A23C84BDD1A54D1930A496164 |
| OpenList.Migrations.Sqlite.dll | 817C5474FAE931573936CE3B9E6A0D5010AD679DA2868414B15D895378B8D818 |
| OpenList.Migrations.Postgres.dll | 4FC93312CC00C0E307230BDF90E546B977441C104A0334FC1820139810C1BCD9 |
| OpenList.Tests.dll | D8A2974839FF3463D91B73B82E2A7C194CF8654842B55051C04E5A3AA56F119A |

All five test processes exited naturally. A subsequent exact-CIM candidate/QA
process check found 0 owned dotnet/test/MSBuild processes. The test summary
does not expose individual ephemeral Kestrel ports; no per-port observation
is claimed. Six synthetic temporary files (four SQLite, one temporary JWT,
one empty lock) were removed only after exact absolute path and no-reparse
validation, no content read. Original main `20017eb3710c5f910da6dbb686d6a117d91181e6`
and 1131 untracked files unchanged. No merge, push, release, production
service substitution, or actual authorization change.

## PostgreSQL narrow plan (not executed)

Require separate exclusive Windows approval. Revalidate accepted code,
documentation-only/QA launcher delta, the seven actual assembly hashes and
Windows evidence hash; same actual SDK and previously isolated portable
PG17.12 archive. No rebuild or large restores. Use a fresh independent
PGDATA, random high localhost port, unique limited no-superuser/no-createdb/
no-createrole/no-replication/no-bypass-RLS role and empty owned DB per case,
verify actual loopback/limited-role/owner/empty identity using the existing
real provider-specific helper. Two exact tests only:
- `Continuation_real_completed_mixed_authority_and_readonly_nonce_provenance`
- `Continuation_real_restore_epoch_and_pending_text_block_private_plan`

Each must prove one pass, no skips/failures, then stop the exact own
postmaster/executable/start time, verify no listener + refused high port and
clear only its own synthetic private PGDATA/temp. No connection to a
production DB or another worker's fixture; first failure stops remaining
cases. Preserve sanitized logs. PostgreSQL is pending; P4c2 code is not
implemented by this plan.

## Actual PostgreSQL narrow acceptance

The two-case phase was authorized and executed with no rebuild/repetition of
the five Windows cases. Exact source `267935f541b6b3bf74289acada45ce771e2ec00f`,
launcher/docs commit `b4ff3261025f8f2e8d9e122786070e70f8c05d26` (tree
`c1a7684af69e82af65befe9876c71312114d6dd7`) differs only in documentation
and the new QA launcher. The seven actual assembly hashes, Windows proof,
SDK and official portable archive SHA256
`A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08`
were revalidated. Portable server reported PostgreSQL 17.12.

| Case | Actual result | Duration | Exact own QA high port / PID |
|---|---|---:|---|
| Continuation_real_completed_mixed_authority_and_readonly_nonce_provenance | total/pass 1, fail/skip 0 | 14.655 s | 59501 / 14112 |
| Continuation_real_restore_epoch_and_pending_text_block_private_plan | total/pass 1, fail/skip 0 | 14.229 s | 49682 / 31696 |

Each used a new independent PostgreSQL cluster/PGDATA, unique limited role,
empty owned database and actual loopback identity proof. Both processes
returned exit 0. Both own postmasters stopped independently, pid files
absent and high ports refused; a subsequent read-only check found 0 exact
owned PIDs and 0 listeners on the two high ports. Both private/temporary
fixture directories were removed after exact ownership/closure/path proof;
the 26 sanitized case logs and status summary remain. No other QA database,
production service, provider transport or user data was accessed. No merge,
push, release or external grant.

Evidence ZIP 9,065 bytes, 27 sanitized files, SHA256
`3CA9A193B20BC3A36082DE14689FABD3DA710775F096303250EE48E58F75D836`;
Library `libfile_fde3_f-271c4367abec819187347312c3f29f88_3ff19058bffc8191853cb2dd5fdfac3b`.
Run-status SHA256
`89A3F823E2332F76B3E42DF06EB036D571DB791C01A3E37D6F65D4F557FE3722`.

P4c1 selected acceptance is 5/5 Windows (including prior affected guard)
plus 2/2 real PG, 7/7 targeted total. P4c2 durable confirmation, implementation
of second-provider application, pending/terminal mixed restoration, and
independent reader ACL remain unimplemented by this checkpoint.
