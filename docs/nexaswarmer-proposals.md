# Workflow decomposition API (V4, local review-only)

Start an explicit generation with POST /api/v1/workflows/proposals:

- name and goal: operator-entered request, not generated routing
- plannerProjectId: enabled configured Plan-role project
- allowedProjectIds: explicit target project IDs (1–32)
- expectedConfigRevision: exact GET /api/v1/config revision
- timeoutSeconds: optional, default 60, bound 5–120 and no more than the planner profile stage timeout

Start returns 202 and a proposal ID. GET /api/v1/workflows/proposals/{id} polls the queued/running/ready/failed/cancelled state; POST /api/v1/workflows/proposals/{id}/cancel seals cancellation. Output ready returns a typed SaveWorkflowTemplateRequest draft, not a saved template. One active proposal occupies its own slot until the underlying model call exits, including on cancel/timeout. At most 16 proposals remain in memory; terminal proposals expire after 15 minutes, and server restart clears them. Failure codes are fixed generic categories, not raw model text.

Explicit operator review and the existing POST /api/v1/templates save remain separate. Preserve expectedConfigRevision from the proposal draft on save; the server rejects stale config. Subsequent template run needs exact revision and owner confirmation. A proposal cannot autonomously save, schedule, run jobs or approve any candidate. Structural integrated dependencies require the same verified standalone repository; a blocked/unverifiable external relationship is not synthesized.

The Plan-role model endpoint is owner configured and policy checked. Prompt includes only goal/name, allowed project IDs and same-repository equivalence groups of those IDs, not repository keys or file content. No tools are registered. Existing client compatibility fallback is bounded by at most 4 sends and role token reservation; no retry of a rejected graph. Transport bounds raw bytes to 1 MiB per response; strict graph bounds 32 nodes/128 edges, 32 Ki characters, and 60 KiB serialized draft. Timeout and user cancellation fence publication. Model ID is configured, not proof of served model or accuracy.
