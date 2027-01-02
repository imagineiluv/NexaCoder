# NexaSwarmer V4 — reviewed plans, isolated failures and scalable operations

V4 extends the V3 preview. No web or multi-user server, no automatic commit integration or release, and no new protocol-specific functions. Preserve the same trusted project policy, exclusive database ownership, and explicit human approval.

## Operator workflow

- Open Workflows, choose an enabled planner project and an exact project allowlist, enter a goal, then explicitly request an AI plan. Review the generated DAG and its dependency types, edit or discard the draft, and explicitly save a new template revision. Proposal generation never saves or executes a template; it never grants job/release approval. A stale configuration must be re-reviewed/re-generated. See [proposal contract](nexaswarmer-proposals.md).
- The dashboard uses bounded pages and retrieves full history only for the selected job. Global status counts are distinct from filters, old responses cannot enable stale actions, and a clear next-action/QA gate describes approval vs actual integration. Workflow levels, role/outcome details, and the consistent neutral/semantic palette support the WPF UI; no new web UI.
- Known stopped or never-launched infrastructure failures are terminal for that job and recorded as unmeasured, not model failure. Confirmed independent jobs may continue. Ambiguous ownership, failed process-tree stop, restart with outstanding lease, and persistence uncertainty remain fail-closed; no automatic replay. See [containment](nexaswarmer-process-containment.md).
- A bounded generation-keyed performance sample avoids repeated exact-filter scans, and expensive projection is outside the durable writer lock. Cold scans are still O(history), the store still loads full history, and live offset pages are not a repeatable multi-request snapshot. See [local synthetic benchmark](nexaswarmer-history-performance.md).

## Qualification limits

Actual GLM 5.2/Muse-Glimmer inference, visible interactive aesthetic/DPI/multi-monitor acceptance, extended soak, actual customer repositories and multi-user/web operation are not certified by synthetic/local tests. Preserve original repositories, avoid real credentials or equipment in qualification, and distinguish model output quality from the deterministic validation gates. No automatic execution or permission escalation is introduced by the planner.