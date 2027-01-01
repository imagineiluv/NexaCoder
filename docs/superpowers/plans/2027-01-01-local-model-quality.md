# Local Model Task Quality Implementation Plan

> **For agentic workers:** Use test-driven development and independent review; preserve existing permission boundaries.

**Goal:** Verified local-model artifacts with fewer redundant tokens and safe interrupted-task recovery.

**Architecture:** Use existing clipboard parser, file contract, Roslyn guidance and native session storage. Keep document, task quality and recovery changes independent; integrate with serial native tests. No additional service or model.

**Tech Stack:** C# 9, .NET Framework 4.8, VS MSBuild, xUnit/VSTest.

**Spec:** docs/superpowers/specs/2027-01-01-local-model-quality-design.md.

## Global Constraints
- No model, inference host, real equipment or permission weakening.
- No original checkout changes or concurrent branch overwrites.
- Actual model comparison uses synthetic fixture copies and same budget; missing/timeouts remain visible.

## Review Focus
- Quoted multiline cells, ragged or invalid TSV and raw-range exactness.
- Unknown direction must stay unknown, no synthetic address invented.
- Explicit tests: no stale, scoped, zero/skipped or failed receipt accepted as all tests passed.
- Crash between writes/receipt commits: unknown outcome shown, no automatic replay.
- Checkpoint failure must prevent unsafe mutation; healthy session resumes unaffected.

## Tasks
- [x] Document parity: red existing ReadTool behavior, reuse ClipboardTable/ClipboardScenario with bounded logical rows, native focused tests.
- [x] Task guidance: red unsupported explicit file contract defaults and false completion; activate bounded existing guidance for Muse and require matching current verification receipt, native focused tests.
- [x] Recovery: red lost/ambiguous receipts and atomic storage collision; checkpoint request/intent and successful receipt, inspect-only crash resume; native focused tests.
- [x] Integrate exact commits in isolated branch, review diff, native Release full non-visible suite and focused real entry-point smoke. Report timing failures unmodified if they recur.
- [x] Actual model same input validation: grade exact three four-minute holdouts at seed 5212, record each outcome, tokens, elapsed; no extrapolation from three samples.

Verification disposition: the scoped implementation and native tests are complete; actual Excel completion remains unreliable, so remote merge is not approved by this report. See docs/evaluation/local-model-quality-2027-01-01.md.

