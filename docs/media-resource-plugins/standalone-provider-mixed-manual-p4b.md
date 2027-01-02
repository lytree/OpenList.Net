# P4b — isolated mixed manual metadata writer and restore fence

## Scope and evidence boundary

This candidate is an independently gated, **internal/default-off** manual
edit path for a standalone work after the exact existing A2 text-provider
application. It is not a production route, DI registration, provider
dispatch, user-visible permission, poster operation, source/play authority,
or grant. Production, actual libraries and provider connections were not used.

- Validate the canonical P4a completed chain, current real administrator
  session, maintenance/restore generation, mount/root/library, owner/member,
  profile and policy revisions; use the existing ordered leases and exact
  row fences, re-capture authority before writing, and verify the stored
  evidence before committing.
- Only explicitly changed text fields are accepted. Human overrides and
  explicit clearing become manual ownership. The single prior provider
  event pair, its typed history/receipt, old source/ACL fences and old
  first-provider/quarantined verification remain unchanged.
- A successful write atomically updates the current work, appends the
  distinct typed mixed manual history row and appends its graph receipt.
  Exact same-request in-memory readback is permitted only in the same
  live session/epoch, unexpired plan and unchanged scope/current revision.
  A failed/unknown attempt is consumed, not re-applied.
- The new restore-only branch accepts the strictly verified completed
  single-provider-plus-manual chain. It rejects older/tampered replacement
  history without widening the old first-only or quarantined paths. Any
  poster event/object (including pending) bars the mixed writer.
- Multiple actual provider applications, mixed pending/non-applied outcomes,
  management endpoints/UI, real provider, poster continuation and new ACL
  are explicitly not implemented or accepted by this candidate. P4a's pure
  multi-provider chain tests are not evidence of these business paths.

## Source and compile chronology

Base B1.2d `1a974fb0dcb05e44d0a7439eaf742929212fe3a1`.
P4a was independently proven in the reduced real cloud TUnit project
(5/5; see P4a implementation record). The P4b source/test candidate
`1aee4f1cf93632df13f2cf2f25d46ee6d0f05d59` was followed by
QA-only `3c94340357a29cd69a3160f939f1f29b32d50c64` separating the
pending poster test into its own append-only fixture (no deletion).
The first Windows Release build failed at the new writer's missing
`MountScopeStates` namespace (CS0103; two cascading MSB4181, 55 warnings,
61.55 s); no tests were run. The sole product correction was one existing
namespace import `OpenList.Core.Models`.

**Actual accepted Windows source:** `53679607c913e33e48252305ed72d1c81bd72226`,
tree `c1a8748a3c96dbb95b2a338983cc631ece9c569a`.

| Source path (relative to repository) | Git blob | SHA256 canonical LF |
|---|---|---|
| src/OpenList.Infrastructure/Backup/StandaloneProviderHistoryValidation.cs | 900cc0aeb12ba95f31d4586969eb27d7fdc6df81 | 0E42CB7B3B390944C82F32FB4C0F248C38FF0FD68D7A392B007683B01D22390B |
| src/OpenList.Infrastructure/Backup/StandaloneProviderRestoreGuard.cs | 342c73147ea255b534074d56e0082120602e473f | 5E70979D5A5E06DA1F4412790E85B715B85F47F2CC5AD576EA36B3B8D6DAE91C |
| src/OpenList.Media/Endpoints/Management/StandaloneMixedManualMetadata.cs | 7ecf91ecab13539f65aa638363edc373d468774f | 8D43FE4A69C14E9FD4E37B30B85EFA62A310AB2E393606F2DC199B130AD050A7 |
| tests/OpenList.Tests/StandaloneProviderMixedManualTests.cs | 46775f8969a512e78291f2b01fb00b815f8941b4 | EA7C024C70006CCC19E4E45DA35C9F74B2BF538AB3DB27929047F5893CC44CD4 |
| src/OpenList.Infrastructure/Backup/StandaloneProviderMixedHistoryVerifier.cs | 695b3fb6a5e94ef7d061253423731fa7b641ea2f | 4A60D1AC10E4A5BFBB22A7B00A59F2E94A0345A0C58847A0E13457CF60CC71AD |
| tests/OpenList.Tests/StandaloneProviderMixedHistoryVerifierTests.cs | 5ba22af6dbe36650c26990ad644fc02d649e47b8 | CD1034243E72E844D534E7929764D46F8F5042062ADC9EF5D2646765C0A8A400 |

Cloud P4b full project graph attempt: 1097/1097 canonical Git blobs verified,
0 extra; SHA256 source ZIP `4added0c8bf090971a4c5454d431e61363222194646dd8676d52a126524d29bd`.
Initial graph evaluation failed without a concrete NuGet error; serial graph
walk reached real official package download, then the cloud environment
disconnected and reset before the restore exit could be verified. No cloud
P4b build or DB test is claimed. Windows SDK 10.0.405 reused the existing
exact local NuGet cache (137/137 dependency versions present); 21 referenced
projects restored using the local-only source, no external network restore.
First and corrected build logs preserved; corrected full-project-reference
Release build succeeded with 0 errors, 77 existing warnings, 89.58 s:
`--no-restore -m:1 -p:UseSharedCompilation=false -p:BuildInParallel=false -p:RunAnalyzers=false`.
Initial test launcher rejected a process-only unset variable before any test
was started (PowerShell null semantics). The corrected launcher removed and
verified 36/36 environment variables, used a fresh synthetic temp directory,
pinned SQLite and disabled external plugins/FTP/SFTP. No system/user
environment mutation was performed.

## Windows actual nine targeted tests

Actual original OpenList.Tests TUnit project, not a reduced harness.
Each exact case ran in one separate natural-exit process, with maximum
parallel tests 1, first-failure stop. Every summary: total 1, failed 0,
passed 1, skipped 0. P4a pure 5/5 and P4b SQLite/Kestrel 4/4.

| Test | Duration |
|---|---:|
| Legacy_first_application_remains_valid_and_new_digest_is_canonical | 624 ms |
| Provider_manual_provider_clear_and_input_permutations_are_valid | 604 ms |
| Even_recomputed_graph_fingerprints_cannot_authorize_overwrite_or_illegal_fields | 571 ms |
| Complete_history_receipts_events_and_current_item_must_match | 564 ms |
| Cross_namespace_collisions_and_rebased_snapshots_are_refused | 428 ms |
| Mixed_manual_actual_override_clear_replay_and_current_authority | 8.815 s |
| Mixed_manual_actual_refuses_pending_poster_append_only | 8.558 s |
| Mixed_manual_real_three_sql_writes_rollback_and_no_reapplication | 9.048 s |
| Mixed_manual_actual_restore_exact_history_old_archive_and_bad_receipt_rollback_epoch | 12.552 s |

The real tests seed isolated SQLite storage and actual Kestrel admin/login,
perform the existing first text application with synthetic text transport,
and verify override/clear, authority/revisions/default-off, exact receipt
replay/expiry, a pending poster negation, three SQL writes before injected
rollback, and full-backup good/old/bad-receipt restore with epoch rejection.
They do not connect a real provider or test actual multi-provider application.

Evidence (12,315 bytes) SHA256
`F9D6D899043FB2874429F1D8A1442BC8D11C0C835E4FEEBE6185E5A0775226B7`;
includes original restore/build failures, corrected build, 9 TUnit summaries
and launcher/status proof (14 files). Technical Library evidence ID:
`libfile_fde3_f-70b0475ada1c8191a8bc083c6032d5d3_3ff19058bffc8191853cb2dd5fdfac3b`.
No DB, JWT, credentials or temporary files are included.
- restore log SHA256: `DC718CA6627FAC0458B441650CB403B0E161CAA77EA7FE83BEAABB41A8FC4BC8`
- first build log SHA256: `B46211BF9B852E217CB67DAD5D4957F7CE0D1AF1E5B3D3281692A7FEBFADAABC`
- corrected build log SHA256: `1D7C08A53186D949E36191136C5CC656542E06CA1F31FB6582FD0B5F989EB22B`
- nine-case status SHA256: `334A0457A05E376E7BF391EBC8FB3D2791CAA7BAA57D5E41FC30FE2D76A12CC3`
- process-only environment proof SHA256: `FB72E47F586F3E86A50E81B3060943579B7752AC1F2ACD36AE5B7ABEACFA2CF1`

Verified runner/dependency assembly SHA256 (same build output for future PG):
| Assembly | SHA256 |
|---|---|
| OpenList.Tests.dll | 418E47886E06947965DCE0C7532E987C9A216C388CA3A04FF33A782EDAB579BF |
| OpenList.Media.Domain.dll | 33116E524E5F6B400AF884A9A74B7D0060C56112902B02D212CDBE7089550DF7 |
| OpenList.Infrastructure.dll | 0702C7F8BCF0E1FB6E7E2D829E872E21158FAED3E6270E443B84B9C7478FE6F9 |
| OpenList.Server.dll | 05B730FC99C1380C48C6D2E96B93B15E87D0FB46F3FD240C500D96373C5B53F0 |
| OpenList.Media.dll | 0C2F2D058EA9B88AB0E7FDFB1242530A873643DC36F4E41CD1A516F149AD875C |
| OpenList.Migrations.Sqlite.dll | 426E74B0106AD65954083C21B1032323D7CC39A7C55E6F35D5F4778865F99AEF |
| OpenList.Migrations.Postgres.dll | 5599D4D8B1EDBC7FD653E48E3326709F86F0B3EA7CAD2473A1AAD71F658908B3 |

The nine processes returned exit 0 and no residual candidate/QA-specific
dotnet, test or MSBuild process was observed; the summary logs do not expose
specific Kestrel ephemeral ports, so no individual port inventory is claimed.
The exact QA-owned temp directories were verified within their intended
absolute root and free of reparse points; 4 synthetic DBs, a temporary JWT
and one empty lock file were cleared, no content read. The user checkout,
1131 untracked files, other worker tree and formal service were not changed.

## Planned PostgreSQL narrow validation (not executed; separate approval)

Use the same verified source commit and the **same seven assembly hashes**;
if this documentation-only record advances the branch, verify zero source
diff from the accepted code commit and do not rebuild gratuitously.
Use the existing previously isolated portable PG17.12 binaries (read-only
availability checked for initdb/pg_ctl/psql/postgres); never reuse another
worker's database, role, data path, credentials, or production PG.
Select a new private high loopback port, fresh exact temporary fixture root
and unique `standalone_qa_<32 lowercase hex>` database+role **per case**.
One limited non-superuser, non-createdb, non-createrole, non-replication,
non-bypass-RLS role owned only by its selected synthetic database.
Use `StandaloneApiTestDatabase.BeforeHostAsync` actual identity/empty/limited
role proof and `VerifyHostAsync` actual provider and loopback validation;
the rollback test uses its provider-aware sibling context helper.
Do not invoke a test until server/role/db identity matches. Pin all
process-only OpenList DB variables after clearing originals, no real values
read; disable external plugins/FTP/SFTP; only test-specific fake provider.

Target exactly the three following methods, one process at a time, stop at
first actual failure, verify one test total/one pass/no fail or skipped:
1. `Mixed_manual_actual_override_clear_replay_and_current_authority`
2. `Mixed_manual_real_three_sql_writes_rollback_and_no_reapplication`
3. `Mixed_manual_actual_restore_exact_history_old_archive_and_bad_receipt_rollback_epoch`

On closure, remove only new synthetic role/database via its own cluster or
stop the exact owned cluster, confirm owned process and high port release;
verify temporary path remains private/non-reparse and clear only synthetic
credentials/data, preserve sanitized test/actual DB identity proof. No
concurrency/load/capacity QA, no other project or production DB.
P4b PG acceptance and P4c actual writing remain pending.

## Actual PostgreSQL narrow acceptance

The above plan was subsequently authorized and executed without rebuilding or
rerunning the nine SQLite/pure cases. Launcher-only commit
`b4b735001687112ed576ef510314a51c18ccd423` (tree
`0bfec548dd02b1681254d264ad34fa8bb4bc9a60`) differs from accepted code
`53679607c913e33e48252305ed72d1c81bd72226` only in documentation and
the new test-only PG launcher. Its seven accepted assembly SHA256 values,
previous SQLite evidence hash, .NET SDK 10.0.405, and portable archive
SHA256 `A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08`
were revalidated before execution. Actual server reported PostgreSQL 17.12.

| Exact case | Real PG result | Duration | Owned local QA endpoint / PID |
|---|---|---:|---|
| Mixed_manual_actual_override_clear_replay_and_current_authority | 1 pass, 0 fail/skip | 12.411 s | 57439 / 36016 |
| Mixed_manual_real_three_sql_writes_rollback_and_no_reapplication | 1 pass, 0 fail/skip | 12.687 s | 59134 / 25760 |
| Mixed_manual_actual_restore_exact_history_old_archive_and_bad_receipt_rollback_epoch | 1 pass, 0 fail/skip | 13.841 s | 56425 / 35868 |

Each case's separate freshly initialized PGDATA, unique limited role and
empty owned database, actual IPv4 localhost high port and exact process
identity were verified; no external provider, no production connection,
and no reuse of any other QA instance. All three naturally returned exit 0,
total/pass 1, failure/skipped 0. Every own `pg_ctl stop` returned normally;
each postmaster PID file was absent, high port refused, then private PGDATA
and tmp were removed using exact resolved no-reparse paths. A subsequent
read-only check confirmed all three PIDs absent and all three high ports
without listeners. The user checkout remained tracked-clean at
`20017eb3710c5f910da6dbb686d6a117d91181e6`, with 1131 original untracked
files. No merge, push, production deploy, model/schema revision, or new
authorization change.

Evidence 40 sanitized files, 12,404-byte ZIP SHA256
`9B272704D77D1267026A7F104049D0346CE38C59352BBE44DAA80945C906454B`,
Library `libfile_fde3_f-0bfc66d7a798819185dc984fe45c396b_3ff19058bffc8191853cb2dd5fdfac3b`.
Run-status SHA256 `8D8A63FA5D916C7CA0A8CBFB0D504AD5F6599CAF27585CE1E8FD3A62A2AA1F45`.
No private databases, passwords, JWT or raw credential logs included.

P4b isolated subset acceptance: 9/9 Windows SQLite/pure + 3/3 real PG
(12/12 targeted total). P4c actual second-provider continuation, mixed pending
and restore policy, provider dispatch, management UI and user-facing grants
remain separate work; no full regression or production enablement is claimed.
