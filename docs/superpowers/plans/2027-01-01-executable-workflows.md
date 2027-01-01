# Native executable workflow implementation plan

> TDD and independent review; exact main 10b646e base, isolated branches.

**Goal:** fewer model turns and verified artifacts through deterministic C# execution.

**Architecture:** existing tools/permission/evidence plus typed batch and read-only recipe checks; explicit deterministic transform separate from goal checks. Native .NET Framework 4.8.

**Spec:** docs/superpowers/specs/2027-01-01-executable-workflows-design.md

- [ ] Batch read provider and agent evidence, Red/Green limits, per-call permissions, omitted and protected results, no output mutation.
- [ ] Typed JSON check recipe, pinned digest GoalChecks, CLI check, exact CSV/JSON and current receipt checks, malformed/failure-path tests.
- [ ] Explicit TSV-to-CSV recipe run/preview, strict input and output bounds, exact quoting, no overwrite, approval race and protected paths, verified creation and journal.
- [ ] Integrate native Windows build and serial non-foreground full regression; independent review; verify direct CLI and same synthetic Muse cases without claiming actual GLM 5.2 inference. No remote merge until new feature evidence and user-required caution.
