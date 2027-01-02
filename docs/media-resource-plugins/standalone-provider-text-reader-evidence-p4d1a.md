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
