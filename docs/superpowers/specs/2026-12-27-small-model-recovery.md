# Small-model repair and stream recovery

Base: stage 1 `69cae74`. Windows/.NET Framework 4.8 acceptance remains required.

## Changes
- Default small-model bug location vote can stop at two exactly identical valid, single-file C# previews. File text, path and starting content must match; no conflict or multiple tool calls, no changed behavior to explicitly configured vote counts. This is not proof the fix is correct.
- Compiler diagnostics retain project, source span, code and message identity; repeated observations are grouped without conflating different sites. If enabled, the existing bounded rollback keeps a previous compiling candidate rather than an objectively non-compiling later candidate. Compile success is not business correctness.
- When the deterministic fix pipeline observes an initial failing case, verify the exact test identity (including assembly and data-row identity), unchanged original test source, and a separate default-target full regression test result. Missing, skipped or unrelated success is not sufficient to claim verified repair.
- The SSE client rejects truncated/malformed responses. Before generation, transient connection/5xx/429 errors retain bounded retry. After any generated text, reasoning or tool-call fragment, replay is unsafe and automatic retry is suppressed; the incomplete response cannot execute a tool or masquerade as a completed answer.

## Recommended evaluation profile
Keep existing product defaults for pipeline and rollback unchanged until their actual model performance is validated. To enable both explicitly for the next controlled small-model comparison, set:
```json
{
  "agent": {
    "profile": "small",
    "pipeline": "bugfix",
    "revertWorseEdits": true,
    "maxSteps": 20
  }
}
```

Run the stage-1 and stage-2 binaries against the same profile, synthetic fixture inputs and model. Compare exact reproducer + independent regression pass, timeout rate, tool calls, total tokens and elapsed time. Do not mix pipeline-on results with previous pipeline-off measurements.

## Verification
Portable .NET 8 CLI build succeeded. Combined selected portable test run: stage 1 408 pass/17 fail (425 total); stage 2 425 pass/17 fail (442 total), exactly the same failure names. The failures are pre-existing platform/Windows-specific expectations under Linux, not new failures; 4 legacy MCP tests excluded in both. New targeted deterministic tests exercised early vote conditions, invalid SSE responses, repair rollback and exact regression evidence. Actual stage-2 model benchmark still pending API health.
