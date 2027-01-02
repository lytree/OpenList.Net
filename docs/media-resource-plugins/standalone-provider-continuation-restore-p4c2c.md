# P4c2c continuation restore guard (static candidate)

The new narrow restore shape is exactly the completed second provider emitted
by C2b (four applied-pair events, two provider snapshots, typed mixed manual
immediately before the second provider, exact P4a digest and graph evidence),
or the one exact already-known C2a mixed pending prefix (three events, one
provider, final typed mixed manual). Neither branch adds a grant, asset,
source, provider call or third round. Preserve the old first/quarantined and
P4b single-provider manual predicates and hashes. For extended evidence,
verify current owner/membership/profile/policy and exact last receipt,
strict item/history/receipt/operation namespaces, and refuse any poster or
reader grant row (including disabled/pending). Historical opaque scope is
never rebuilt.

The restore transaction's existing pre/post irreversible map compares the
entire prefix plus exact pending row evidence. New, changed, removed or
terminal-converted mixed pending is refused. The legacy pending supersede
step skips ONLY the pre-captured exact mixed pending row and re-verifies it
inside the same restore transaction. Legacy first pending supersede still
appends its old terminal as before. Restore epoch invalidates old in-flight
authority; no retry or automatic operation resumes.

The former C2b test intentionally asserted refusal of even exact completed
second-provider archives. C2c changes only that expected behavior to exact
round-trip success, epoch invalidation and no reapply; all prior four-row,
ownership and no-third assertions are retained. New real fixture tests
verify completed good/old/tampered graph and ledger/disabled grant/pending
poster rejection and known pending exact round-trip against external pending,
old archive, changed scope and invented terminal, plus old proof/fresh plan
refusal. Archive mutations are synthetic in-memory bytes with refreshed
manifest hashes, never changes to a live append-only row. Planned real
SQLite/PG test selection includes old single-provider supersede and P4b
mixed manual restore regression. No build or database tests have been
executed for this candidate yet.

## Actual Windows isolated SQLite acceptance

Source `e3596973c4bac8a0bbd0f87a6f6a9dfd6a0f51e9`, tree
`a39508fc392003fa07c2a9027ac7d14246b51b3d`. SDK 10.0.405
actual complete Release build, one worker, no restore, original legal
local package cache. Exit 0, 77 existing warnings, 0 errors, 1m32.90s.
Process-only environment removal verified, isolated synthetic database only;
exact cases one at a time and stop first failure.

| Actual case | total/pass, fail/skip | duration |
|---|---|---:|
| Continuation_restore_completed_good_old_bad_receipt_and_bad_event_rollback | 1/1, 0/0 | 13.587s |
| Continuation_restore_known_pending_exact_foreign_old_and_changed_rejected | 1/1, 0/0 | 14.162s |
| Continuation_apply_real_second_provider_exact_four_rows_manual_clear_and_no_third | 1/1, 0/0 | 13.041s |
| Actual_restore_during_inflight_fake_detail_supersedes_intent_and_rejects_old_result | 1/1, 0/0 | 11.450s |
| Mixed_manual_actual_restore_exact_history_old_archive_and_bad_receipt_rollback_epoch | 1/1, 0/0 | 12.279s |

5/5 actual pass, including ordinary legacy first pending supersede and P4b
current/history/receipt/epoch old guards. New completed archive and mixed
pending good restores and rollback negatives actually prove the narrow
extended path, not just syntax or preview. Archive-only disabled ACL and
pending poster are refused; prior pending is preserved exactly and
foreign/changed/old/terminal-converted pending refused. No mixed user
entitlement or actual provider. Exact own dotnet/test/MSBuild processes 0.
Individual Kestrel ports not exposed by summary diagnostics. Only verified own
five synthetic SQLite files, one temporary JWT and zero-byte lock removed;
absolute/no-reparse checks, isolated temp absent; evidence retained.
Original main `20017eb3710c5f910da6dbb686d6a117d91181e6` and 1131
untracked unchanged. No PG, merge, push, release or formal service change.

Evidence ZIP 7,237 bytes, 9 log/status files SHA256
`1468D6A83A1C06690026698B5FFE3EB150F509C49B9D6E2AC68121470F31D67D`,
Library `libfile_fde3_f-a0923cb2bea08191831ec78256d4249f_3ff19058bffc8191853cb2dd5fdfac3b`.
No DB, JWT, raw private temp/credential. Build
`E5483CA39BFB7751DE1D0D028FB70D597A9D53669B5CA661212DD61EC4362DEB`,
run-status
`45140A511226B47FE0C9DFE1FA70827EC1D6092FB902E8B8BC48E1256733DB9D`,
cleanup
`BABD080073C7F58F4B48F359B56721511FA47E75EF21F80411EEF0F35AE1C5EC`.

## Planned exact PostgreSQL narrow tests (not executed)

Two exact new actual cases only: completed good/old/tamper/ACL/poster,
and known pending/foreign/old/changed/invented terminal. No redundant
build, SQLite repetition, or old guard repetition. Launcher binds original
seven accepted assembly and Windows evidence SHA256 values and verified
portable PostgreSQL 17.12. Independently fresh PGDATA, unique limited role,
new owned empty database and high IPv4 loopback port per case: actual empty
and owner proof, own PID/executable/starttime/listener and refusal after
shutdown; exact private/temp path cleanup, no reparse, logs sanitized.
First failure stops. Separate coordinator-approved exclusive window.

## Actual PostgreSQL narrow acceptance

Same accepted source `e3596973c4bac8a0bbd0f87a6f6a9dfd6a0f51e9`;
seven exact accepted assemblies and SQLite build/status hashes verified.
Docs/launcher-only commit `c70ea90b88ba1d0b2f45753b6642f3a6d6faa30c`,
tree `aad4607236f636b7d2decf2c68bc06f059bb712e`; launcher SHA256
`6A8ED29F9F1BF534FABA1EA00A5756C6CE3029C23410FC1E816395C94C4C754B`.
Portable archive SHA256
`A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08`,
actual PostgreSQL 17.12. No redundant build or SQLite tests.

| Actual case | Total/pass, fail/skip | Duration | Independent port / PID |
|---|---|---:|---|
| Continuation_restore_completed_good_old_bad_receipt_and_bad_event_rollback | 1/1, 0/0 | 22.418s | 61659 / 32804 |
| Continuation_restore_known_pending_exact_foreign_old_and_changed_rejected | 1/1, 0/0 | 19.662s | 51504 / 14652 |

Every case: fresh independent PGDATA, unique limited role, empty owned
database and actual loopback proof. Both process exits 0; own clusters
stopped, postmaster.pid absent, each high port refused. Independent
subsequent read-only proof exact owned processes 0, listeners 0 and each
high port refused. Both private/temp fixture pairs removed after verified
own closure and absolute/no-reparse checks. Sanitized logs retained.
Original main `20017eb3710c5f910da6dbb686d6a117d91181e6` and 1131 untracked
unchanged. No formal DB, actual providers, entitlement, merge/push/release.

Evidence ZIP 9,347 bytes, 27 sanitized files, SHA256
`A3DC1CE7BA4DD9FDA412CF15179003253D9D79730CCB2D5004F366A1A3DB46F2`,
Library `libfile_fde3_f-17c302e68484819191f7c5c5c3073d2c_3ff19058bffc8191853cb2dd5fdfac3b`.
Run status SHA256
`352F66361A1EA1D6EDC9885A37F4FACB77E0B86341B601E0C1EF780135ADC97A`.
Total C2c selected coverage: actual SQLite5 plus PostgreSQL2 = 7/7.
No mixed reader grants or production provider activation are enabled.
