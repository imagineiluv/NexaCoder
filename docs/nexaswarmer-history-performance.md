# V4 bounded history reads

Goal: improve history paging and performance analysis under concurrent scheduling; preserve V3 results and storage schema.
Design: capture replacement-only job references while holding the store gate, then filter/clone/project outside. One bounded sample cache per generation with exact normalized dates and filters; never expose cache objects. Board status and global counts are additive, same snapshot.
Test plan:
- Compare old literal search, new board search and exact stage + status intersections; global counts include cancelled-in-flight and persist after reopen.
- Compare projections, pagination, duplicate ownership, nullable measures and explicit date boundaries; mutate returned DTOs, save jobs and workflow batches, verify invalidation and restart.
- Faulted/disposed stores reject cache hits, no durable schema change.
- Benchmark opt-in synthetic database (1k/10k realistic jobs with several events), cold and repeated summary/runs, page filters, and writer contention. No commercial/physical/model claim; do not execute until coordinated with root.
- Baseline V3 and final candidate with the same harness, native x64 serial. Existing test suite remains gate.
 
API addition: GET /api/v1/jobs/page accepts status (all, queued, running, cancelling, approval, approved, failed, interrupted, cancelled), boardSearch (whitespace-separated AND terms across ID/project/goal/candidate/verified/state/stage), compact=true (empty History, same metadata; full detail GET /jobs/{id}). Existing search remains literal substring. Response adds allTotal and counts (all global states, unrelated to filters) from same per-request snapshot, and compact marker. Offset paging remains live; no cross-request snapshot guarantee. Date bounds and filters for performance cache are exact, no rounding. One cached sample maximum 5,000 rows; no durable data or schema changes. The store still loads complete durable job history at startup; this is not an archival/retention solution. A cold read still scans all history and new committed jobs invalidate the cache. Each response is a point-in-time read; concurrent readers can own independent transient snapshots.

Opt-in benchmark: set NEXASWARMER_HISTORY_BENCHMARK to a fresh JSON result path and run only SyntheticLargeHistoryBenchmark in native .NET Framework 4.8 x64 test host. Run identical fixture against baseline and candidate. The regular suite leaves this opt-in benchmark inactive. Recorded timings are synthetic local tests, not model or field-device throughput.

## Local synthetic measurement (2027-01-02)

Baseline product: 0e03df6739ef2ddeb04dcf991248cfa6efe7a94b. Candidate product: 7dd59f4e5c4cdcbd9749a487f8b3fdd34d6fc3a9. Windows native .NET Framework 4.8 x64, sequential isolated clones, /m:1 builds. Both pairs use 1,000/10,000 jobs with 4 owned role receipts per job, ten project identifiers, 512-character goal padding and 2,048-character detail per receipt; test DB seeded in one transaction, production JobStore reopened. MatchedCount and filtered total assert correct. Pair 1 ran baseline then candidate, random identities; pair 2 candidate then baseline, deterministic IDs and UTC times and SHA256 response equivalence. Identical harness source within each pair (pair 1 SHA256 3639C9475690B1F71358C96D609D09AB8B4800396AACBAC860582720D8027522; pair 2 SHA256 77965F814AFD10B497E1B245AD132C7736819622E4EDC6EBFCA5263A065546E0 at time of measurement).

All four native benchmark invocations passed. Milliseconds below; cold is one summary, warm 8 same-filter subsequent run pages, page 8 filtered legacy job pages, writer 4 concurrent creates during filtered summary. P95 is nearest rank; at these small sample sizes it is the observed maximum. Not a load-capacity or statistical SLA claim. Contention harness starts reader and writer close together; it does not guarantee exact overlap ordering.

| pair, jobs | cold baseline → candidate | warm median (p95) baseline → candidate | page median (p95) baseline → candidate | writer median (p95) baseline → candidate |
|---|---:|---:|---:|---:|
| 1, 1k | 66.21 → 66.30 | 25.004 (29.169) → .024 (2.628) | 3.118 (6.318) → 6.063 (15.807) | 6.037 (17.683) → 3.446 (5.387) |
| 1, 10k | 259.05 → 248.11 | 238.880 (270.515) → .015 (0.018) | 4.285 (4.862) → 4.128 (4.861) | 29.158 (38.605) → 4.696 (15.902) |
| 2, 1k | 60.74 → 58.06 | 21.477 (23.466) → .012 (1.571) | 2.989 (6.099) → 2.559 (5.123) | 5.291 (6.502) → 3.065 (4.588) |
| 2, 10k | 260.12 → 211.16 | 200.688 (220.998) → .012 (0.015) | 3.948 (4.774) → 3.629 (4.387) | 29.985 (33.817) → 3.410 (13.615) |

The deterministic pair matched all six logical SHA256 response fingerprints (summary, runs, page jobs for each size). Raw files retain exact hashes and all samples including startup and reader timing. Response page metadata is intentionally additive; hash compares legacy Job[] only. Pair 1's small-page latency worsened and reverse pair did not reproduce; no generalized page speedup claim. Filtered cold summary readers sometimes slower; the principal improvement is repeated exact-filter performance queries and reduced observed concurrent writer latency. No claim about actual model, production load, HTTP serialization, physical equipment, or long-term memory retention. The benchmark exercises the same store methods as local API, not the HTTP transport itself. Native focused functional regression was 30/30 (one opt-in measurement inactive in that run); all four measurement runs separately activated the benchmark.

Raw SHA256:
- baseline-raw.json 18972555206B784AC679DD4E42E0610220A7AB5A5D08B0D5A4FD18F471446CBC
- candidate-raw.json 0CF22283AA6C85956778D7FD3766B349114EC818E29D2CCB1DD942E7E8BE006F
- baseline-deterministic-raw.json 0FBD4A0A3DA5D50FEAB9553FCBBE719476F86DE34472B8E96DF50E1881CBBCC4
- candidate-deterministic-raw.json 76FB5B3FF49F24B7B092E7838A3190AE4DF23FC205EC4D585D2729CF767721C3
