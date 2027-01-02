# P4d1a provider-backed text reader evidence: additive schema only

The new authorization model has **no operational writer, reader, DI, route,
provider, asset, source, playback or production activation** in this phase.
The legacy S2/graph reader paths and previous C2c/poster predicates remain
unchanged. This is durable evidence storage and pure validation, not a
permission.

## Independent two-table schema

- `standalone_text_reader_epoch`: unseeded singleton ID=1, nonempty
  random GUID and positive revision; UTC microsecond update evidence.
  Tracked initialization only when revision=1; tracked modify/delete closed
  until a separately reviewed restore rotation. Ordinary restart persistence
  is the intended future design, not yet a live grant.
- `standalone_text_reader_events`: composite reader/library/item/sequence
  PK, unique request ID, owner Restrict FK. Nullable predecessor identity
  is permitted only at sequence one; alternate key including EventDigest
  and self FK bind the exact prior sequence and digest to the same target.
  SQL shape limits and actor/action checks, tracked append-only enforcement,
  typed canonical bounded scope+event digest. Pure chain validation requires
  contiguous order, no duplicate request, allow followed by explicit revoke
  or restore-revoke, matching prior scope on revoke, epoch transition and
  exact prior hash. It grants no access and is not a signature against a
  privileged database writer. Full cross-table namespace review and actual
  caller checks belong to the later writer.
- Both SQLite and PostgreSQL additive migration/designers; no seeded grant
  or epoch. Empty-only downgrade; either epoch or event must prevent Down.
  Existing rows and historical migrations unchanged.

Backup table dependencies are ordered after ownership, but current raw
export is not explicitly sorted by this new table's PK. Until P4d1d,
nonempty current evidence or new archive evidence is explicitly refused
before/after insertion in the existing restore transaction; no imported
grant or epoch can activate. Old missing-table policy remains strict.
New empty schema archives use unchanged ordinary restore. Future P4d1d
must explicitly sort/verify only the new event rows and rotate durable
epoch with irreversible restore-revoke, never silently re-enable a grant.

## Future authority boundary (not implemented)

Actual reader JWT/account + independent current library-level ACL + separate
new immutable provider-text grant for exact work identity, current revision,
history/provenance, owner/member/profile/policy/root, current durable epoch.
Three supported completed history shapes only: original A2 first-only,
P4b one provider then typed human edit, and exact C2b two-provider last
application. Old S2 remains fail-closed. Poster B2 independently requires
current item/history equality to exact latest applied provider terminal,
object and separate poster grant; a human edit after a provider cannot
borrow the older poster anchor. Live process epoch and JWT recaptured per
request; no raw token, paths, text, source, or provider credentials in
the persistent scope. P4d1b/c/d separately reviewed.

## Exact planned tests (not executed)

1. Pure canonical chain and two provider model snapshots with closed
   connections; tampered JSON/hash, gap, duplicate request, invalid action/
   epoch, and no implicit regrant.
2. Actual old rows and additive empty Up/Down/Up, no seed, backup ordering.
3. Actual FK gap/wrong prior digest/missing owner/duplicate request,
   tracked append-only and epoch modification denial, real nonempty Down.
4. Actual empty round trip and nonempty archive import rollback, current
   epoch pre-insert restore refusal and epoch-only Down.

Real SQLite and PostgreSQL must execute in independent approved windows,
with legal local cache and small synthetic fixtures. No production DB,
actual provider, user ACL grant or capacity/concurrency study.

## Actual Windows pure and SQLite acceptance

Product/source candidate `e72923174946d856524815eb434b9bd763972a4a`,
tree `79de940735895178fd01b633cf9ab0226258cb1c`. Two QA-only corrections
(the single test file, no product schema or guard change):
- `350e5b4718f34183b1e8f3f3d8d28e962aaeac60`: assert the actual EF
  relational PK order separately from existing ordinal archive manifest
  key order. Initial pure model case passed; migration test stopped on
  mistaken archive-order expectation, log SHA256
  `396E8B3E0515096A3207FFBA830A3DEF325B6DBF36888F3DB34D96A07BB61AFE`.
- `06d6462c844f9a548bcea0db8480e50684483469`, tree
  `b93271bee6bc6a3133be3400e216877a6be61d48`: fourth isolated full
  backup fixture invokes existing `DbInitializer.MigrateSchemaAsync` (same
  additive startup initialization as normal server). Prior run's first
  three passed; fourth stopped before restore at legacy missing
  x_metas.WebdavManagement, log SHA256
  `DDD288F737756F5BAFE767AB97B749871E2C69DEC65290108314E92881993A41`.
  No relaxed archive or grant constraint.

Final exact Release SDK10.0.405, one worker, existing local cache,
no restore. 0 errors/77 existing warnings; 1m41.95s. Four exact
cases, all actually passed:

| Actual case | total/pass, fail/skip | duration |
|---|---|---:|
| Reader_evidence_pure_canonical_chains_epoch_and_both_models | 1/1, 0/0 | 2.838s |
| Reader_evidence_additive_empty_downgrade_old_rows_and_backup_order | 1/1, 0/0 | 5.833s |
| Reader_evidence_real_gap_digest_owner_namespace_and_append_only_nonempty_down | 1/1, 0/0 | 6.048s |
| Reader_evidence_restore_schema_only_empty_roundtrip_and_nonempty_import_closed | 1/1, 0/0 | 7.462s |

Third case actual synthetic predecessor gap/wrong digest, ownership FK,
duplicate request, tracked append-only, invalid epoch singleton and nonempty
downgrade refused. Fourth actual ordinary empty archive restore, new
nonempty archive import rollback after inserts, current epoch pre-insert
refusal and epoch-only downgrade refusal. No live grant, reader, route or
provider activation. Model snapshots checked without opening connections.
SQLite foundation fixtures independently cleaned their temp DBs; post-run
owned process count 0. Exactly three empty temporary roots safely removed
after path/no-reparse checks; all original success and failure logs kept.
No Kestrel/server process launched by these foundation tests, no PG.
Original main `20017eb3710c5f910da6dbb686d6a117d91181e6` / 1131
untracked unchanged; no merge/push/release.

Evidence ZIP 22,015 bytes, 22 log/status files across all three attempts,
SHA256 `7AC053C8C524442B50BF8C4B55F76E0A728B8E1325FD10FA98F6000F3D0A0AE3`;
Library `libfile_fde3_f-19e811be87c081919adc7fa886c3252c_3ff19058bffc8191853cb2dd5fdfac3b`.
No DB, JWT or secret. Final build SHA256
`C35A9B247DA1FCBA3C662029A7B1C56CE2D9607C9DF25AFA7C177D794424F795`,
run status `17244F7141D7B094BA10340A582AA31AF76726DDDB00B45EAA51AF61485E25F6`,
cleanup `D09F36BC2DBE46FC902361F6F7ED448451A9D8CDF666750938C8C84700BEAFC7`.

## Planned PostgreSQL narrow tests (not executed)

Three actual database cases (migration/constraints/restore-closed), not
the pure/no-connection case already passed on both provider model snapshots.
The existing validated portable PostgreSQL17.12 QA launcher pins all seven
actual accepted assemblies and final SQLite log hashes. It sets **only**
`OPENLIST_STANDALONE_FOUNDATION_POSTGRES` for the isolated real PG foundation
fixture, not the separate web API QA switch. Each case gets a new PGDATA,
unique limited role, new owned empty database and random high IPv4 loopback
port; actual role/owner/empty proof before test; closes cluster and verifies
owned PID/listener/refusal prior to next; only exact private temp, no-reparse
cleanup. First failure stops. No redundant compilation or SQLite repetition.
Separate exclusive PG window required. No production data or authorization.

## Actual PostgreSQL narrow acceptance

Final accepted QA source `06d6462c844f9a548bcea0db8480e50684483469`
(product candidate `e72923174946d856524815eb434b9bd763972a4a`, no product
changes in two QA fixes). Same seven exact assemblies and original accepted
SQLite hashes verified. Docs/launcher-only
`d7da68e6e8ed4ba3552ae96523edbebe17b76ccc` tree
`c6ef367d3fd3c0946f5845b992f981eb33dba160` launcher SHA256
`4C7A3B8190433FC05507D0029D422C26F1C5D7A507F5570821F6AD683CAA0314`.
Verified portable archive SHA256
`A8CC32B7B87F849FE02F53A07A08F5F3FEA1941BD607D347F1454E0502806A08`,
actual PostgreSQL 17.12. Isolated foundation fixture switch, no API switch,
no redundant build or SQLite repetition.

| Actual case | total/pass, fail/skip | duration | independent port/PID |
|---|---|---:|---|
| Reader_evidence_additive_empty_downgrade_old_rows_and_backup_order | 1/1, 0/0 | 7.718s | 52516 / 1304 |
| Reader_evidence_real_gap_digest_owner_namespace_and_append_only_nonempty_down | 1/1, 0/0 | 6.788s | 57856 / 6316 |
| Reader_evidence_restore_schema_only_empty_roundtrip_and_nonempty_import_closed | 1/1, 0/0 | 9.440s | 61946 / 42804 |

Fresh independent PGDATA, unique limited role, new empty owned database and
actual loopback proof each passed. All three tests exit 0, independent own
clusters stopped, postmaster.pid absent and each high port refused.
Subsequent check owned processes 0, listeners 0 and all three ports again
refused. All three private/temp pairs cleared after own shutdown,
absolute/no-reparse proof; sanitized logs only. Original main
`20017eb3710c5f910da6dbb686d6a117d91181e6` and 1131 untracked unchanged.
No formal DB, provider, user entitlement, merge, push or release.

Evidence ZIP 14,277 bytes, 40 sanitized files, SHA256
`552AA1F368A7DD9C75BE3347A97B8E77BF6663E4DD46D989C2727CA94D746759`;
Library `libfile_fde3_f-4656c81bf0a881918cff9e6e1d077f02_3ff19058bffc8191853cb2dd5fdfac3b`.
Run status SHA256
`FC6E81D4FD8AA4BD135DC255CB47A5ACD5207474A686CBBA5864730B2F63E1EB`.
Total accepted targeted evidence: Windows pure/SQLite4 plus actual
PostgreSQL3 = 7/7. This is schema/pure/closed-restore evidence only.
