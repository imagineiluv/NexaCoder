# NexaSwarmer V2 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox syntax for tracking.

**Goal:** Commercial-quality local development orchestration preview with verifiable QA, recovery and scalable model/operations controls.
**Architecture:** Extend the existing C#/.NET Framework 4.8 WPF + local server + headless NexaCoder worker split; keep local-only service and SHA evidence boundaries. Use actual NexaDB library for durable storage, not a duplicated driver. Publish only a separate verified preview branch; no automatic remote integration.
**Tech stack:** C#9, .NET Framework 4.8, NexaCoder.Core/Tools, NexaDB compatible pinned library, WPF, Git, VSTest/TRX, Windows Job Object.
**Spec:** User-approved eight enhancements at 17:09 KST and GLM 5.2 + Muse-Glimmer optimization at 17:10 KST on Jan 2, 2027. Pinned preview cb501427ba6a68428615bfe20e4d216b756df1da.

## Global constraints
- Preserve clean preview, original repos and current Logic soak. Isolated candidate/fixture directories only; no actual GLM/Muse calls until endpoint authorized and usable.
- Maintain local 127.0.0.1, authenticated API, owner-controlled test commands, no unrestricted shell/MCP/OS or network tools, no automatic push/merge. No production readiness assertion based on synthetic tests.
- Exact tested SHA, fresh evidence, explicit failure/unknown. No weakening protected tests, no silent omissions, bounded log data without credentials.
- Preserve legacy profile data; explicit migration and fallback only when proven safe; never overwrite original state.

## Review focus
- Multi-target output overwritten or ambiguous duplicate data row names: reject missing lane even if one final TRX is green.
- Timeout/cancel during process spawn or coordinator restart: no duplicate execution; terminate only owned process tree; uncertain state remains parked.
- Large source/diff exceeds prompt/output: complete coverage or explicit refusal; no automatic PASS after truncation.
- Storage migration interrupted or duplicate claim between lanes: atomic ownership/recovery, no destructive repair.
- Source/target branch moves after approval: reject stale release; no automatic push/merge.

## Tracks and integration gates
- [ ] QA: Core/TestEvidence + profiles/contracts + StageExecutor/Coordinator. RED missing lane, wrong identity, summary mismatch, baseline failing row omission; implement per-lane fresh evidence and bounded failure diagnostics, verify actual tiny separate test project baseline and candidate.
- [ ] Repo/model: AgentRunner/new helpers + profile presets. RED oversized diff, unsafe path/search, budget and model override; implement chunked coverage and validated GLM/Muse profile settings; test synthetic endpoint only.
- [ ] Process: ProcessRunner/Coordinator/new Windows helper. RED descendant cleanup and owner process unaffected; implement job ownership and fail-closed cancellation, distinguish containment from security sandbox.
- [ ] UI: WPF desktop + focused view model; RED stale selection, unknown metrics, filtered job state, reconnect. Preserve all profile fields including QA lanes/model overrides; build and verify actual UI when possible.
- [ ] Persistence: JobStore + NexaDB storage adapter + scheduler. RED crash/migration/parallel claim. Pin actual NexaDB dependency and prove compatibility, use transactional data plus safe migration, default single lane; no duplicate/unconfirmed execution.
- [ ] Release: additive release preflight API/service and evidence manifest. RED stale SHA / changed branch / conflict / missing evidence. Read-only preparation, no push/revert; explicit authorization boundary and future web/RBAC design, no public server.
- [ ] Integrate local commits individually against pinned base, resolve shared interfaces, run scoped suites, build native net48 all modules, run actual synthetic end-to-end, native full Coder regression once with minimal load. Inspect process health and original preview/Logic soak. Publish separate branch only after gates and verify remote SHA; report actual test status and outstanding real model/intranet/long-run limitations.

## Deliverables
Versioned implementation, reproducible build/dependency setup, revised operator guide and samples, exact regression and synthetic scenario results. Record any blocked gates accurately.
