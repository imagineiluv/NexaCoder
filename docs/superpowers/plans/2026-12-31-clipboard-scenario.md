# Clipboard scenario compiler implementation plan
**Goal:** Preserve sparse clipboard evidence, recognize exact lane/SECS/PLC source row hints, validate candidate SECS directions.
**Architecture:** Extend the existing read-only provider; use parsed sparse cells and an immutable source row index; use TestBench MCP for canonical validation, keep save permissions unchanged.
**Technology:** C# 9/net48, System.Text.Json.Nodes; no new dependencies.
**Spec:** docs/superpowers/specs/2026-12-31-clipboard-scenario-design.md
- [x] TDD: source preview unique lane headers, explicit arrows and ambiguity, blank rows, bounded full-row continuation; tests in ClipboardScenarioTests.
- [x] Preserve source cells in ClipboardTable and use bounded row rendering in ClipboardScenario.
- [x] TDD: source validation accepts matching explicit pair, rejects reversed/extra/missing/ambiguous pair and invalid candidate.
- [x] Add candidate profile validation and tool routes with explicit selected range/participant IDs.
- [x] Focused native: 8/8 new + 16/16 prior. Offline historical CLI structurally accepted both normal and reversed synthetic profiles (read-only).
- [ ] Full Windows regression in combined integration after host-slot coordination; actual GLM 5.2 and live equipment remain untested.
