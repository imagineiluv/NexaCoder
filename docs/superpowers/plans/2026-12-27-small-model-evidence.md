# Small-model evidence implementation

1. Add failing tests for explicit no-edit exploratory questions and permitted mixed change requests. Fix classification without disabling legitimate user-requested build/run actions.
2. Add failing tests for bounded source excerpts, Korean query retrieval, and deny/ask path exclusion; preserve old location-only behavior for edits and full profile. Implement evidence pack with deterministic lexical indexing, small budget, line provenance, permission checks and cancellation. Add source evidence before model request; avoid redundant mandatory read when real source excerpts were already supplied, without marking an edit verified.
3. Add context accounting regression tests (reasoning content, minimum exceeding context) and constrain actual requests without truncating instructions. If broader context admission affects unrelated workflows, keep changes focused and record limits.
4. Run portable xUnit tests, original build attempt, and actual SSE Qwen benchmark same tasks and settings. Compare pass count first, then verified task latency and tokens. Never push or merge automatically.
