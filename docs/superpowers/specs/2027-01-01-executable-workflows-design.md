# Native executable workflows for model-assisted Windows applications

Goal: improve successful, verified task completion on the actual GLM 5.2 deployment, with separate development testing on Muse Glimmer Mac mini. Keep the C# 9 / .NET Framework 4.8 client, no browser or Node.js, no server/model changes and no live equipment operations. The owner approved stages 1 and 2.

## Design

- Bounded C# native batch reads: a small explicit allowlist of independent read-only operations, existing permission/scope checks per call, no arbitrary code/shell/network/MCP writes. Preserve per-call output/error and current reference-read evidence only for results actually shown. Compact schema on unrelated turns.
- Executable versioned JSON recipe: explicit check-only predicates for actual artifact types (CSV, JSON, file identity, current build/test receipts), schema preflight, bounded retry and stop/continue failure policy. Goal integration pins recipe hash so the model cannot change its own checker; check-only never writes. CLI supports local explicit invocation without model calls.
- Explicit `recipe run`/`preview` for a deterministic TSV-to-CSV transform: exact selected row/column coordinates, no guess of missing data (only optional literal UNKNOWN for empty cell), new output only, read/edit authorization, recheck source and manifest digest after approval; output exact UTF-8 bytes, quote CSV correctly, no automatic replay. Do not execute arbitrary recipe content. Any target schema not supplied by the user is not a proof of semantic correctness.
- Do not remove model self-review for arbitrary tasks. A deterministic check can serve as task-level evidence only when the user explicitly defined all required predicates and they pass. Report unfinished run and artifact verified as distinct states. Ordinary approval and crash recovery boundaries remain in force.

Alternatives: raw arbitrary tool scripts were rejected for safety and Windows dependency constraints; extra model stages alone were rejected because of measured timeout and tokens; typed native modules are preferred. Later SDK/ACP, sandbox, scheduler, browser are separate scope; browser explicitly excluded.
