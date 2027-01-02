# P4a completed mixed standalone text history

Scope: independent pure verifier and tests. It adds no routes, DB reads/writes,
provider dispatch, ACL, authorization, restore integration, assets or source/play
access. The old first-provider verifier and poster anchor are unchanged (one
class declaration becomes partial); the ordinary manual writer, quarantined
verifier, restoration and S2 legacy grant cutoff remain unchanged.

## Candidate contract

- Start from the already-defined canonical creation and contiguous pre-provider
  legacy manual prefix. Provenance limitations for historical old-manual scopes
  remain unchanged. Replay all completed, ordered typed revisions, one receipt per
  revision plus creation, and exact applied intent/terminal pairs; no pending,
  non-applied, orphan or extra records are accepted in this new path.
- Existing provider v1 receipts and snapshot formats remain unchanged; subsequent
  provider actions can only fill selected genuinely empty fields with no owner.
  No provider overwrites a previous provider or human-owned value, including a
  human-cleared value. New mixed manual action is deliberately distinct
  `standalone_provider_manual_v1`, not retroactive evidence using the old manual
  format. It binds prior history, owner maps, actual changed fields, scope digest
  and exact receipt fingerprint. Human overrides/clears take manual ownership.
- Recompute canonical proof digests in fixed chronological revision order:
  existing creation/manual prefix proofs; then a provider row+graph receipt+
  paired intent/terminal proof or a typed manual row+graph receipt proof.
  Input list order is not meaningful. Verify current item, exact revision,
  current owner map, timestamp, record IDs, unique request/preview/operation
  namespaces and typed evidence shape. The output is a history digest, not a
  current permission. Historical scope is not reconstructed from present data.
- A separately reviewed P4b must pair the new verifier with current authority,
  independent default-off writing and restore safeguards. Until then no new
  code path calls it to decide business access. No poster-bearing work mutation,
  provider transport, new mixed ACL, real user data, or paused quota/concurrency
  work is introduced here.

## Actual parallel cloud verification

Source product commit `a4b47872d41eed80f902effa6583850238ac63e2` / tree
`f309932ec2802c6c5c6ccdcf8a0824c240d4689a`; 136 tracked exact Git blobs
(Core, Media.Domain, two verifiers, candidate test, required root project
properties). Source ZIP SHA256
`D13E09CC7AFFF1B0312F013A347CA07CA158C9832C5B025A48D755821D92A545`.
The Windows Git archive applied CRLF; after restoring canonical LF every
file matched its expected Git blob SHA1 and size, no extras. Cloud TUnit
wrapper used the real Core/Media.Domain ProjectReferences and exact original/new
verifier and test sources. It is a reduced TUnit host, not an entire OpenList
Windows/server/SQLite/PostgreSQL test run.

Official Microsoft .NET release metadata: https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
Exact Linux x64 .NET SDK 10.0.405 (runtime 10.0.16), downloaded 243163691 B
SDK archive matched official SHA512
`04194d97c08e371b9a91fa0617ad23dc6b228d3f7c776201c01af1433d569f95f3f30c88c6617c3bbc70f54eb8b4c4333a8b02bdb3ec80fb684dce54e2a37da5`,
privately extracted. Official NuGet restore exact TUnit 1.73.19,
Microsoft.NET.Test.Sdk 18.10.1, Microsoft.AspNetCore.Http.Abstractions 2.3.13
(32.59s), private caches only. First build failed because test fixture assigned
the private WorkOrigin setter; only test was corrected to real domain factory.
First actual TUnit run 4/5, because reversing history also changed the fixture's
derived current UpdatedAt; only the test input was fixed by retaining the
same current item. All product verification/checks and assertions remain intact.
Final rebuild 3.03s, 0 errors, 0 warnings; actual TUnit 5/5 passed (0 failed /
0 skipped), 388ms. No persistent test processes. No DB/provider/actual user data
or Windows heavy test. Exact corrected test blob
`5ba22af6dbe36650c26990ad644fc02d649e47b8`.

Final canonical SHA256:

- old verifier (partial declaration only) `34b18dd56ac107f0a5f94508e985376ec98d7d47bed0fab94d3a2b896ba268ea`
- new verifier `4a60d1ac10e4a5bfbb22a7b00a59f2e94a0345a0c58847a0e13457cf60cc71ad`
- corrected test `cd1034243e72e844d534e7929764d46f8f5042062adc9ef5d2646765c0a8a400`
- final test assembly `025d5921fb3b3a394fce19c0feefe0cdbb9153f1420446705d79fd898488d346`
- final test log `18c719bd1563e0569d91a76ce9251ff713cbcd06787d7e19bbc50b398207df4b`
- full evidence ZIP `openlist-p4a-cloud-evidence-a4b4787.zip` (41644 B),
  SHA256 `be8b516980f5c0f2df658b05eef7fa9c49f75393705ac539c36416e5dab437d8`.
  Includes original failed compile and 4/5 logs, corrected build/test logs,
  wrapper, final HTML TUnit report, and hash summary; no database, credentials or
  user data.
