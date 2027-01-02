# P2b — Actual official SDK host, synthetic text implementation only

This QA-only addition verifies the unchanged P2a boundary with the real compiled official TMDB manifest, isolated `PluginHost.LoadAsync`, `Find` and `BindTrustedScraperAsync`, and real `GuardedScraper` dispatch. It uses a private offline synthetic SDK implementation, fixed synthetic authority and independent synthetic host/config epoch. No legacy provider binding, credentials/settings reads, external provider, artwork, route, production service, DB access or new authority is introduced.

Four new actual tests: exact manifest and real six dispatch admissions (three binds/three text calls) with one confirmation and manual clear protection; closed/scope/invalid context, genuine drain and disable/re-enable/fresh host, retained old guard and old plan rejection; actual admitted results discarded after synthetic config epoch change or real disable during call; typed exceptions/null/empty/detail failures with no retries, raw diagnostic or artwork. Actual dispatch/resource counters assert closure.

QA source commit `8d3b70752a94423fea5757f9537f1d47ec94b5cd`, tree `2b407a00711d876b951ec5afc715699a3edb24ec`, exact source SHA256 `9EFFF3DA1342448757CA2C234D6AC2F1E31959E84B7AF9B37622A658526B1B01`. Production unchanged from P2a. Windows test-project-only incremental Release `--no-dependencies` reused existing exact production assemblies, 25.47 seconds, 0 errors and 20 old test warnings. New host tests 4/4 plus original P2a 5/5 = 9/9, no skips/failures. All own process IDs 41220,39952,7284 confirmed gone, all four isolated synthetic host temp roots cleaned (remaining 0), no services/DB/browser launched. G minimum 10,883,526,656 bytes, final 10,904,961,024 bytes; monitored 4GiB floor was never approached.

Local evidence `OpenListQA-P2b-f85ef7c043774ae5abdd228675714fcb`:

| Log | SHA256 |
| --- | --- |
| release.out.log | FC39D116F9C920AE5C9B44DEE173828686C4776A8218492F982155473FC79B45 |
| StandaloneOfficialTextSdkHostTests.out.log | 03BF8CB1AC1305BED90111E272FE0B29A97608CFD2174BFCB16D577A44C4B039 |
| StandaloneOfficialTextSdkBoundaryTests.out.log | 493347420A1D2D737E21F386F7901DC0AD4A1DAFD44CEC8BDF8C534ED62ECC3F |

All three .err.log files are empty. This establishes compatibility of the genuine host lifecycle/dispatch guard with an offline test-only implementation, not a production supplier/authorization or external provider integration. P2c nonsecret real configuration epoch (changes/restore/restart) and a text-only adapter design remain open; old directory-primary resolver and legacy provider/settings remain unchanged. P3 durable typed workflow and B2 separate user poster entitlement are later work; S3 separate; capacity/concurrency B1.2c2 stays paused.
