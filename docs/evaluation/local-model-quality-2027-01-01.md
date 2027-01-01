# Local OSS task quality — January 1, 2027

## Scope

Client-only changes on NexaCoder; no model/runtime, server settings, production data, equipment, or permission-policy modifications. Native Windows .NET Framework 4.8 Release source `6e5262ba73dd8c2b3de2bfb6dd262910d2b79603`: 3,820/3,820 selected serial non-foreground tests passed, zero failed/skipped. Foreground UI/clipboard classes were excluded. Earlier integration failures in output-budget and exact tool-schema assertions were fixed without changing the expected output-limit behavior; final regression passes. This does not resolve all previously reported intermittent timing failures under parallel load.

## Implemented

- Reuse bounded C# TSV and clipboard table parsing for files and CLI pasted data, preserve logical row/column locations and exact cells, require re-paste for expired in-memory handles, keep raw physical-file view. Unsupported direction is not invented. Summary/validator results cannot serve as read-before-write evidence. Use source revisions for paging. Offer expanded table schemas on relevant small-context turns only; aliases resolve via tool registry. Guide exact CSV extraction to raw data and TestBench scenarios to scenario mode.
- Muse Glimmer defaults reuse existing named-file requirements, bounded 800-char request map, Roslyn evidence and corrective hints; no new model role, explicit settings override. An explicit all-tests request in named-file work requires fresh full, unfiltered, nonempty test evidence rather than a previous/scoped/failed receipt.
- Atomic durable ordinary-task checkpoints and receipts, an explicit unknown-outcome state after interruption, persistent review-required Plan mode, no automatic replay of side effects, no delegation or on-demand provider startup while review is pending. Explicit user review is required before Build. See recovery-checkpoints.md for scope and limitations.

## Native preprocessing measurements (synthetic, rough estimator, not server tokenizer)

| Input | Old | New | Reduction |
|---|---:|---:|---:|
| 166 x 3 ordinary TSV file, full range | 959 tokens | 703 tokens | 26.7% |
| 184 x 42 mixed prompt, initial prompt plus full raw table page | 2,370 tokens | 936 tokens | 60.5% |

All 184 rows available in one raw page. No raw export required. Estimates exclude tool definition/call overhead; ordinary read schema is unchanged when a request is unrelated to tables. Do not infer a model accuracy gain from this preprocessing alone.

## Actual paired model trial: single observation per case

Mac mini M4 16 GB, Muse-Glimmer-1.5-30B-oQ2e, native OpenAI-compatible streaming/tool mode, context 7,936, low reasoning, max output 1,536, seed 5212, one task at a time and 240-second request budget. Baseline `5602604`, candidate `4250cc8` (before later conditional schema and guidance corrections). Same synthetic holdout prompts/graded artifacts; no hidden answers exposed to the agent. Order was baseline then candidate, server timing/cache not controlled. The two successful matched cases below should not be interpreted as a population estimate.

| Task | Baseline outcome/time/tokens | Candidate outcome/time/tokens |
|---|---|---|
| Exact single-file edit | PASS / 228.8 s / 38,602 | PASS / 98.1 s / 11,770 |
| Exact multi-file edit | PASS / 228.5 s / 30,868 | PASS / 168.9 s / 25,550 |
| 184-row sparse Excel workflow CSV | FAIL / 240 s / 4,589; no artifact | FAIL / 240 s / 29,100; all expected artifact checks passed, final-turn timeout only |

Strict score 2/3 on each arm. Two successful matched tasks together: 69,470 to 37,320 tokens (-46.3%); 457.3 to 267.0 seconds (-41.6%). The candidate did more useful work on the failed task, so the failed-case token/time numbers are not a fair speed ratio.

## Final targeted repeats (not combined into the paired score)

- `045105a`, same Excel prompt, 360-second budget: no output artifact, tool argument rejected then corrected, multiple page reads and two prunes, timeout (28,670 tokens). This shows unreliability, not a server fault or conclusive regression cause.
- `6e5262b`, same 240-second budget, clearer raw vs scenario instructions: all exact CSV artifact checks passed, including UNKNOWN direction, but final status Cancelled during self-review (33,533 tokens, 6 tool calls, zero tool errors). No general success-rate increase may be claimed. Longer budget alone did not ensure success; repeating inference is not a substitute for deterministic tests.

## Remaining gate

Local verification is green, but actual long-task completion is not reliably proven. Keep the branch isolated until an explicit merge decision after stable matched-model trials. Prioritize task-specific deterministic scenario/CSV compilation or an evidence-based bounded finalization path rather than adding more model reasoning/tool turns. Avoid inlining arbitrary untrusted spreadsheet cells into user-command text; current memory-table tool boundary remains intact. Actual closed-network GLM 5.2, real equipment and foreground UI have not been verified. No paid CI run or remote merge was performed as part of this evaluation.

Integration decision: the owner subsequently accepted merging this locally verified client improvement while keeping unstable real-model task completion as an explicit follow-up. This is not a model-accuracy release certification or evidence of a completed long task.

Next design: select artifact-specific deterministic checks (e.g. exact file identity, schema/row/column evidence, explicit UNKNOWN for ambiguous direction, canonical validation for TestBench and current build/test receipts for code). Once all required checks are satisfied, avoid a redundant full-model review; otherwise run a bounded targeted recheck with enough remaining time, or report incomplete with verified artifacts and unresolved checks. Never replace semantic correctness with mere file existence or weaken approvals. Measure strict completion and artifact correctness separately on repeated identical tasks.
