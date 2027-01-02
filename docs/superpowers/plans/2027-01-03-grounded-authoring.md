# Generic document evidence to owner preview

> For agentic workers: use test-driven-development; all implementation is local, and no native suite runs until the coordinator releases its build slot.

**Goal:** Product-visible generic read/discover/preview operations without adding domain-specific interpretation to NexaCoder.

**Architecture:** `read view=document-evidence` uses current local authorization and `DocumentEvidence.Read`. Serialize `nexa-document-evidence-page/1`, stable `f-000001` fragment IDs and exact source digest; noninitial paging requires `sourceRevision`. Page size is capped by actual serialized UTF-8 size <= 64 KiB, and incomplete source statuses remain visible. Use existing Workbook parser and move generic PDF text-line grouping into a domain-neutral helper reused by legacy extraction; leave legacy workflows unchanged.

`AuthoringDiscoverTool(McpManager)` and `AuthoringPreviewTool(McpManager)` are normal protocol-neutral Tools registered in AppHost only when a manager exists. Discovery returns exact server/skill/format/capability identifiers and bounded schema from live local owner catalog. Preview requires explicit selected server/skill/capability, `arguments` opaque JSON, plus `sources` array of explicit workspace-relative path/current SHA-256. It authorizes and captures actual bounded source bytes; no evidence supplied by a model is accepted. Inject complete generic document evidence into the owner's advertised `evidence` string property, reject overrides, use `InvokeAuthoringAsync` for schema, same generation and permission checks. No arbitrary owner selection, remote calls, Coder PLC/SECS columns, mutation or auto retries. Actual source bytes are re-read on each request; only selected sources are sent. Bound envelope before call, never silently drop evidence. A source marked incomplete can be reviewed as a diagnostic but never assumed valid downstream.

**Review focus:** stale source/page, wrong path, denied source read, unsupported format, hidden sheets/cached formulas/errors, PDF image/empty page, output size after JSON escaping, fabricated or overridden evidence, disconnected/mismatched owner, exact request/receipt match, no save/run.

- [ ] RED: `DocumentEvidenceReadViewPagesWithCurrentSourceRevision`, `DocumentEvidenceReadViewBoundsSerializedPagesAndRefusesUnsupportedSources` reproduce before production edits.
- [ ] RED: `GenericDocumentReadAndAuthoringPreviewInvokeActualOwnerWithFreshEvidenceOnly` compiles after Tools exist, run actual stdio with exact isolated verified TestBench binary, never real model.
- [ ] Implement generic read view, stable fragment wrapper + bounded source capture; no domain inference. Implement generic tools and AppHost registration. Register owner tool only after exact catalog schema accepted by existing broker.
- [ ] GREEN: focused native regression + actual local owner stdio test using fresh synthetic fixture and source hashes. Report skipped/failed tests; no broad suite until coordinator authorizes.
- [ ] Commit separate isolated branch, no remote.
