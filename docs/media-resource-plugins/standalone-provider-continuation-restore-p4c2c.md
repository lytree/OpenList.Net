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
