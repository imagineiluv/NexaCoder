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
