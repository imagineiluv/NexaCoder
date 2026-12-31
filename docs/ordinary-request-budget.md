# Ordinary request time budget

For an ordinary chat, desktop request, or `nexacoder run` (including plan mode),
set an optional client-side wall-clock budget in your personal or project
settings. For example:

```yaml
agent:
  requestTimeoutSeconds: 180
  progressIntervalSeconds: 15
```

The default request deadline is 0 (disabled, existing behavior). The supported
range is 0–86400 seconds. The same cancellation token covers the full ordinary
request, including tool execution, model retries and delegated work. It does
not restart at each model call. A timeout is reported as incomplete, never
success; CLI exit status is nonzero and desktop queued requests return to the
prompt. This is cooperative cancellation: a tool must honor cancellation;
cleanup is awaited rather than detached and may run past the deadline. Review
saved changes before continuing; the deadline does not undo completed edits.

CLI progress goes to stderr at the configured interval when nothing visible
has been printed, without displaying model reasoning or tool parameters.
Set the interval to 0 to disable CLI progress notices. The desktop's existing
elapsed status line displays the current phase and deadline while working.
Timed CLI permission prompts poll short interactive answers (Enter, Backspace,
Escape); a redirected input cannot approve a permission request and is not
consumed by the prompt. Unbounded ordinary requests keep existing input
behavior.

This is distinct from `llm.idleTimeoutSeconds` (per-progress idle timeout) and
from `agent.goal.maxMinutes` or persistent goal cumulative limits. Goal commands
keep their existing budgets. No model parameters or server settings are
changed.
