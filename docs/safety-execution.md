# Safe execution policy
This change strengthens authorization and guarded file writes. It is **not** an OS filesystem/process/network sandbox.

## Policy and compatibility
- Fresh installs have autoApprove=false. Reads are allowed by default; edits, commands, build, test, MCP, web and external directories ask. An owner can explicitly allow or deny by action and resource.
- Owner default deny and any matching deny take precedence. Among other owner rules, last match wins. Repository config can only narrow those rights: allow is ignored; ask requires fresh approval even with autoApprove and cached Always; deny blocks.
- Explicit autoApprove/-y covers ordinary reads, edits, builds and tests only; raw commands, MCP, web and external folders need owner permission or approval. Approved builds and tests may run arbitrary code inside project/targets/test assemblies, so use autoApprove only in trusted projects. Sensitive file reads/edits always need specific approval. Chained shell expressions always ask.
- The existing application's settings files are not silently rewritten; earlier auto-generated settings may have broad owner allow rules. Review those settings before using untrusted repositories.
- Command approval is bound to exact command text and working directory. Secrets and shell chaining require fresh approval. Repository MCP startup requires specific approval, trusted server fingerprint or explicit owner rule; a repo Ask takes precedence.
- New/edit tools hash bytes, verify after approval, then compare bytes using a single exclusive opened handle for existing files, save exact original bytes, and write through the same handle. Creation uses CreateNew. Existing file paths and ancestor links/reparse points are rejected; browser/IDE conflicts stop the operation. Rename checks all files before writing and each file at mutation, and reports if earlier files were written before a later conflict. This is not a transaction across multiple files.
- The bounded in-memory audit records authorization decisions and guarded writes/command outcomes, action and resource/scope SHA-256, not raw arguments or output. Original session logs are not redacted by this change. It is not a durable audit sink.

## Remaining boundary
Process-level isolation, resource quotas, network restrictions, Windows native hard-link/reparse race verification, the full range of agent-generated semantic/search/goal/undo paths, and durable audit retention remain separate work. Existing authorized arbitrary child processes retain the current OS account's permissions. Path checks and file sharing are defense-in-depth rather than hostile-process isolation.

## Verification
Run the native .NET Framework 4.8 suite (`build.ps1` in a Windows developer environment). Regression tests include owner and repository permission precedence, blocked secrets and raw commands, scope-specific command approvals and redacted audit, first-run config, unchanged-metadata edit conflicts and mutations during the approval prompt. Native Windows execution remains required for junction and path-race cases.
