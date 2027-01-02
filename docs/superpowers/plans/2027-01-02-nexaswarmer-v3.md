# NexaSwarmer V3 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox syntax for tracking.

**Goal:** Durable decomposition DAG, finite scheduled execution and truthful role/model performance management.
**Architecture:** Extend V2 immutable QA/candidate workflow with NexaDB schema2 template/occurrence persistence; keep local-only authenticated service and distinct WPF operation screens. No external operations, model switching or approval bypass.
**Tech stack:** C#/.NET Framework 4.8, WPF, NexaDB Aggregate, Windows Job Object, Git, VSTest.
**Spec:** [V3 operations](../../nexaswarmer-v3.md); user authorization Jan 2 17:23:50 KST.

## Global constraints
- Stable V2 branch separately qualified. V3 local isolated branch; no actual GLM/Muse/equipment or automatic remote integration.
- Every node remains full approved run, same repo integration requires actual Git-candidate ancestry and exact worker base fence.
- Immutable template revisions, transactionally materialized occurrence/jobs/cursor; no duplicate/manual replay on restart, explicit finite UTC schedule approval.
- Keep outcomes/metrics provenance and missing coverage explicit; no fabricated model ranking.

## Review focus
- Candidate approved but not integrated, stale source revision or missing QA evidence.
- Partial occurrence commit, empty/corrupt migrated DB, stale profile and repeated request.
- Clock rollback, overlapping active occurrence, missed slot, finite job budget, pause/resume races.
- Model/cancellation attribution and partial token data.
- UI stale snapshot, duplicate request after ambiguous response, disabled action while disconnected.

## Gates
- [x] Core DAG and scheduler, explicit dependency modes + NexaDB atomic persistence, unit/fault/fixture tests.
- [x] Provenance and model performance read-only projection, dedicated tests and loopback contract.
- [x] Authenticated workflow HTTP routes and typed WPF screens, route and hidden STA fixture tests.
- [ ] Full integration verification: native tests, actual two-node model-fake workspaces, approval gate, schedule persistence and read-only metrics, exact Coder regression, branch only.
