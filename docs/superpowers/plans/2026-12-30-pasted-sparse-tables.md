# Large pasted spreadsheet cells Implementation Plan
> Native execution: test-first, isolated checkout.
**Goal:** responsive large Excel TSV paste and reduced initial model context.
**Architecture:** Core immutable sparse rectangular table + bounded in-memory read-only provider scoped to AppHost; desktop offers compact reference rather than large prompt rendering. Existing agent and MCP pipeline consumes the tool.
**Tech Stack:** C#9 / .NET Framework 4.8, WPF, existing JSON Nodes; no dependencies.
**Spec:** docs/superpowers/specs/2026-12-30-pasted-sparse-tables-design.md
## Review focus
Quoted tabs/newlines/quotes; true empty vs whitespace; ragged text fallback; no silent truncation; expired or incorrect attachment identifier and bounded pages; project/session switch while parsing; ordinary paste and explicit raw paste.
## Tasks
- [ ] RED: rectangular parse, sparse dimensions, rows and pages, malformed non-table, oversized rejection, session isolation and tool route tests.
- [ ] GREEN: implement ClipboardTable/ClipboardTables in Core; register dynamic provider and Core grouping; preserve page boundaries and data provenance.
- [ ] Desktop: intercept large UnicodeText paste, parse off UI thread, return small marker. Guard pending send/project switch, raw keyboard fallback and plain-text behavior. No file export.
- [ ] Verify synthetic scale/length, existing desktop and MCP tests, full native suite and build; record actual measured outcomes and limitations. Do not alter unrelated checkout or auto-merge unverified candidate.
