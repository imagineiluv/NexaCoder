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
