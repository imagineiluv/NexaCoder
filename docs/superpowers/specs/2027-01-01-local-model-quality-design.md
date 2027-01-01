# Local model task quality: client-side improvement

Intent: improve completed, verified artifacts on low-memory local OSS models without changing any inference server, model weights, permissions policy, or equipment. Preserve existing C#/.NET Framework 4.8 and VS2019 compatibility.

Approaches considered: larger model/quantization (not the client scope and may exceed 16 GB); extra model reasoning passes (can make timeout worse); reuse deterministic C# tools, evidence and persisted receipts (selected). The existing agent already has plans, Roslyn, native MCP, verification, compact history and goal modes; adapt and harden them rather than add duplicate flows.

1. Reuse clipboard grid normalization for sparse TSV/file reads while preserving exact nonempty values, logical row/column positions, quoting and uncertainty. Raw and explicit physical range reads must remain available; no guessed direction/address, no silent truncation.
2. Enable bounded existing request contracts and evidence-led task guidance for Muse Glimmer by default without narrowing available tools or overriding explicit settings. A user request to run all tests must not report completion based on absent, stale, failed, filtered or unrecognizable evidence. Do not add an unnecessary LLM pass when deterministic evidence suffices.
3. Save durable task execution intent and receipts around mutations, atomically, without replaying actions after a crash. Missing receipts denote unknown outcome; recovery resumes for inspection, not automatic execution. Preserve permissions, undo and prior valid checkpoints.
4. Verify on exact native binaries: red/green focused cases, integrated regression, then same model/fixtures and budgets comparing native baseline/candidate. Synthetic Korean holdouts: exact file edit, multi-file edit, sparse Excel scenario. Record elapsed time/usage, missing cases, artifact correctness and completion separately. No claims about actual GLM 5.2 or field equipment.

Non-goals: server change, model switching, live PLC/SECS commands, confidential data extraction, UI redesign, remote changes before verification. Avoid impacting concurrent sessions.
