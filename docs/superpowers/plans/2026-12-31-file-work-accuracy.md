# File-work accuracy implementation plan

> Work in isolated copies, with native .NET Framework 4.8 regression tests and no server/model changes.

**Goal:** make explicit file read/reference/create/edit tasks require real evidence before reporting completion, while preserving ambiguous requests and existing permission behavior.

**Architecture:** narrowly recognize explicit named source/target operations in Korean and English; hold the contract independently of model conversation history. Validate successful presented reads, tracked write hashes and net changes; give one bounded corrective turn, otherwise mark the request incomplete. Reference-only files are protected from direct edits. The product does not infer unstated roles, promise semantic correctness or provide an OS sandbox.

## Scope and regression gate
- Exact relative project paths, unique basename resolution; ambiguous names are flagged; no extra read without normal tool authorization. No arbitrary instructions inferred from source contents.
- User-requested files must be read or have successful tracked writes as applicable; no unverified completion, no repeated mutations after answer-only recovery. Existing plan mode, permissions, no-room handling, build/test and persistent goal behavior remain.
- Synthetic tests: false completion, successful read/create, reference mistake, target attempted before read, net-zero edits, negated requests, ambiguous targets and explicit multiple file names.
- Verify latest main before integrating GLM native profile/clipboard, safe native file tools and permission UX, ordinary deadline/progress, synthetic GLM holdout evaluation. Independent commits, native targeted tests then bounded full non-visible regression; do not substitute a different live model for GLM5.2. Review and merge only verified identical trees; no paid CI rerun.