# P2a: isolated official SDK text boundary (fixture only)

## Scope
The new boundary uses the actual compiled official manifest/descriptor contract and an explicit synthetic text-only transport interface. It is unregistered: no PluginHost production adapter, DI, route, settings credentials, artwork, external request, DB state or permission changes. The original directory-only Primary resolver and earlier standalone pipeline remain unchanged.

- Validate exact official built-in source/version/identity/capability, loaded and dispatchable status, current authority and synthetic host/config stamp; re-capture before and after search/detail, reject stale/changed scope.
- Project bounded candidate identifiers and four typed fields only. No URL/path/ticket/people/artwork/genre inventory. Reject duplicate/foreign IDs and invalid fields; unknown bounded scalar extras are not returned.
- Strictly compare and confirm one to three explicitly selected empty, unowned fields; title and manual clear remain protected. Once-only in-memory proposal, not a persisted operation or entitlement.
- Typed fixed synthetic outcome categories; null is invalid result, explicit empty is success. No HTTP classification invented from null or catch-all; no raw exception message or automatic retry.

## Actual acceptance
Product and tests commit c12d50c22332d6c537ba6883ecc0a29d280c0bb4, tree 8e6709752f7b45040dd97d2888fae7cfa2cd9e98, tested with exact pre-commit source SHA256 D10BDD0DAB4129DF12DEB32358635CEED062895258067651112BFAD8EAB532D1 and 317ADDB4282201E5F2B9278D55A3C9FE55AA0F41DFA23D0ED28891BC4DE36DBB. Windows Release single-worker took 114.83 seconds, 0 errors, 79 warnings (including one new test-only unassigned DetailError field). New 5/5, original text pipeline 5/5 and field candidate 3/3 = 13/13, no failures/skips. All processes exited, no service/database/browser started. G free 24,261,775,360 bytes.

Local evidence directory `OpenListQA-P2a-4d68d217b9f04c9d9088114b14d73c58`:

| Log | SHA256 |
| --- | --- |
| release.log | EBBF6AAD0C1E2B427B8782BE87BEDF66B5B93D61F5B18E006E059672FB5CD685 |
| StandaloneOfficialTextSdkBoundaryTests.log | 11FE9002E9156C4DE8239F689662514E53DE5FCDACEDFE0E12F1E8C405235ADB |
| StandaloneProviderTextPipelineTests.log | 85D9D9833F960C688D7A4E07E04DCCA7C7564AE9EA9C0FE7F94223C1D0D92169 |
| StandaloneProviderCandidateFieldsTests.log | 00EFBF40E41520F01D2EE24909D4A50DB8AF93249FB11947C58B9FFE1EFDE127 |

## Unfinished gates
P2b actual host binding with strictly synthetic SDK implementation and nonsecret synthetic config epoch requires separate design and tests; production legacy settings have no trustworthy revision equivalent and must not be read/hashed here. P3 typed durable/admin API and integration remain separate. No real provider, asset, access grant, network, production registration or release has been tested or enabled. B2 still depends on independently verified C-text mixed reader entitlement. Capacity/concurrency B1.2c2 remains paused; S3 remains separately designed.
