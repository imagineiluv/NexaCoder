# Excel document understanding Implementation Plan
> For agentic workers: use superpowers:executing-plans, test-first; preserve separate branch.
**Goal:** structured drawing evidence plus existing vision routing for workbook diagrams.
**Architecture:** WorkbookDrawing reads only internal parts via Workbook, WorkbookText formats graph without altering ordinary sheets, Core transports optional bounded embedded-picture evidence through existing permission and image model paths.
**Tech Stack:** C#9 net48, ZIP XML, existing System.Drawing and ChatImage.
**Spec:** docs/superpowers/specs/2026-12-28-excel-understanding-design.md
## Global constraints
Read only; internal parts only; no macros/network fallback; strict scope; bounded data and cancellation. Distinguish exact links, candidates, and image observations.
## Tasks
- [ ] Add synthetic workbook tests (shape-only, direction, double/no arrow, dangling/duplicate IDs, sheet isolation, mixed cells, external drawing, limits); verify red with existing ReadTool.
- [ ] Implement WorkbookDrawing and integrate default/dedicated diagram output in WorkbookText and ReadTool; verify tests and existing Excel suite.
- [ ] Add tests for embedded image inventory, bytes, unsupported/external image, permission denial, resource limits and normal @ attachment + tool call (vision/no vision and context budget). Route bounded in-memory images via ImageFile/ChatImage and configured PictureReader; never auto-send external or unselected sheets.
- [ ] Verify portable test suite and compile. Native Windows full tests and actual 8B synthetic image test after existing GEM and Coder validation; no merge if failure or missing verification.
- [ ] Compare current capability gaps (document, visualization, context, tool execution, persistent work, small-model evaluation), distinguish code evidence from measured results, prioritize roadmap.
## Review focus
Missing/duplicate or external relation targets; malicious ZIP/DTD; diagram-only sheet; large/ambiguous grouping and reversed arrow direction; multiple images and vision support/limits; preservation of existing table and permissions; evidence includes sheet and drawing scoped IDs.
