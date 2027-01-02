# NexaSwarmer Implementation Plan
> Execute task-by-task with tests first.
**Goal:** A working end-to-end initial software-development workflow and safe foundation for web.
**Architecture:** Classic .NET 4.8, common API contracts and durable task store, separate server and headless worker, WPF HTTP client.
**Spec:** docs/superpowers/specs/2027-01-02-nexaswarmer-design.md
## Steps
- Durable store: create, claim with lease, verify next step, reject stale completions, recover interrupted run without automatic replay, cancel, require exact QA evidence before release. Add restart / concurrency / failure / mismatch tests.
- Worker: use NexaCoder DLLs and safe scoped per-stage tools; independently invoke planning, coding, review. Git worktree permission boundary and trusted owner-configured test executor with commit evidence. Add fake model and process tests.
- Local server: loopback token, bounded authenticated REST API, background scheduling, cancellation, no secret logging. Test endpoints and interruption.
- WPF: server connection and status, job creation and list, job history, review and cancellation; no server business logic in UI. Build solution and actual local entrypoint.
- Verify regressions, exact commits, limitations; no remote main integration until separately approved.

## Milestone 2: owner-controlled team and profile configuration
- Add explicit per-stage model/endpoint/credential reference, no inheritance for overrides; validate nonempty model, absolute HTTP(S) endpoint without URL credentials, named environment reference; prevent configured credential references from leaking to Git/test children. Never store actual credentials.
- Add opt-in independent read-only QA planning stage for existing profiles, enabled by default for newly created profiles. QA design informs development but is never deterministic pass evidence. Record role/model, returned token counts (unknown if not supplied), steps and elapsed duration; keep TRX verification authoritative.
- Server-owned atomic config catalog, revision compare-and-swap, reject enabled profile changes while nonterminal jobs depend on its revision; local token auth, server port immutable online. Real settings dialog with add/edit/remove, selectable roles and explicit trust, not raw JSON; no agent-controlled shell.
- Commercial-quality gate: test default/override credentials, malformed inputs, concurrent stale saves, persistence/reopen, revision change, role failure, no false approval, actual native WPF routes and synthetic distinct endpoint/model requests; unchanged original checkout. No readiness score from synthetic models. Document remaining full security/isolation, deployment and real model/long-run limitations.
