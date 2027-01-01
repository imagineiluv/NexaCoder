# Local one-shot recipe schedule and event checks

For closed-network Windows use. This is an operator-invoked scheduler for the existing **read-only executable recipe check** (see [Executable recipe](executable-recipe.md)). It is not a background service or a timer: opening NexaCoder or an agent conversation does not start anything. The scheduler never calls an LLM, launches a process, runs a shell command, invokes MCP, dispatches equipment/PLC/SECS writes, sends messages, or performs a transform. It reads local files and writes only internal scheduler receipts.

## Prepare a reviewed schedule

Create a UTF-8 JSON file inside the workspace. A schedule contains 1–8 one-shot jobs. Every job has a stable unique ID (case-insensitive in a workspace), the literal relative path to an existing executable check recipe, and the expected SHA-256 of that recipe's bytes. Use a hash from the exact local file (Windows checkout line endings/BOM can change the bytes). For example, obtain it with PowerShell's built-in Get-FileHash or the file's known SHA-256. Do not blindly take a new hash just to pass an unexpected recipe revision; review the changed recipe first.

```json
{
  "version": 1,
  "jobs": [
    {
      "id": "workflow-check-20270101",
      "recipe": "docs/recipes/examples/verify-workflow.json",
      "sha256": "<replace with the reviewed 64-character SHA-256>",
      "dueUtc": "2027-01-01T12:00:00Z"
    },
    {
      "id": "workflow-import-check-001",
      "recipe": "docs/recipes/examples/verify-workflow.json",
      "sha256": "<replace with the reviewed 64-character SHA-256>",
      "event": "workflow-imported"
    }
  ]
}
```

Specify exactly one trigger: dueUtc (UTC, exact seconds, uppercase Z) or event (case-sensitive literal ASCII letters, digits, underscore or dash, max 64). No intervals, arbitrary commands, path substitutions, external events, URLs, traversal, links, or absolute paths. The manifest is preflighted as a whole, bounded to 32 KiB, and recipe paths are validated before any jobs run. Recipe checks apply their existing artifact limits and read permission policy. The scheduler does not run builds/tests to create receipts: a recipe requiring fresh build/test evidence may be blocked in the standalone command.

## Run explicitly

```powershell
nexacoder recipe run-due schedule.json -C C:\MyWorkspace
nexacoder recipe run-event schedule.json workflow-imported -C C:\MyWorkspace
```

Only jobs due at invocation time or matching the explicitly supplied event name are selected (never both). The event hook is an operator assertion, not evidence that an external event actually occurred; the recipe verifies the local artifact. Neither command subscribes to events or registers a Windows Task Scheduler task. Running either while outside the app is supported by the CLI, not an automatic desktop feature. The commands cannot run in Plan mode.

## Outcomes and recovery

Each workspace has an exclusive scheduler lock, and uses `.nexacoder/scheduled-checks/job-<id>.pending.json` plus a separately published `job-<id>.result.json`. A pending marker is flushed before execution; the result file is written to a new temporary sibling and published with a no-overwrite move. Overlapping invocations do not both dispatch a job. A job ID is one-shot across restart and across different manifests in the same workspace. Reusing it with edited recipe/trigger is a conflict; use a new ID only after reviewing the intended new run.

- `passed`, `failed`, `blocked`: this invocation actually evaluated the recipe and saved the result.
- `already_passed`, `already_failed`, `already_blocked`: a prior recorded result; **not re-executed or current artifact evidence**. Inspect the result receipt to see its original observation.
- `not_due`, `event_wait`: not selected; no recipe executed.
- `unknown`: incomplete/malformed/conflicting state. Do not automatically repeat it. Review the receipt and current artifact, then explicitly assign a new job ID if another observation is required.

A scheduler lock unavailable due to concurrency or an IO issue is reported as a stopped invocation. Cancel before dispatch stops without execution; interruption after durable intent may leave pending-only state and is never automatically replayed. An already observed outcome is persisted if cancellation arrives during final receipt publication. Exit 0 means all selected jobs had passed or previously passed, or none were selected; it does not prove every job ran at this invocation. JSON freshOutcomeCount counts only newly recorded outcomes (including blocked); freshPassedCount counts only newly verified passes, and is zero on a duplicate/waiting-only invocation. Exit 1 indicates failed/blocked/unknown or scheduler error/cancellation.

Internal scheduler state is application-owned (not writable by the agent edit tool). Explicit default deny, owner/company deny rules and company read-only folder restrictions are checked for all selected state paths before creating any state. This does not relax the ordinary agent permissions. Historical receipts must contain valid UTC timestamps and complete bounded typed result fields and step evidence; malformed or inconsistent receipt data is unknown, never a historical pass. State files are local, protected against ordinary concurrent writes by the lock and no-overwrite receipts; they are not signed, not a tamper-resistant audit system, and deletion or manual replacement of internal state defeats history-based deduplication. Preserve this folder; do not clear it just to rerun a job. Clock accuracy depends on the PC's UTC clock. No daemon, recurring job manager, production integration, desktop schedule editor, external event subscription, automatic retry, remote notification, or exact-once guarantee across storage failure is included.
