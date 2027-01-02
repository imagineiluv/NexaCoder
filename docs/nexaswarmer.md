# NexaSwarmer — initial local development preview

NexaSwarmer uses a headless worker referencing NexaCoder.Core and NexaCoder.Tools. The WPF client talks to the background server through versioned HTTP JSON endpoints. It neither starts multiple NexaCoder windows nor owns the execution state. The server binds only 127.0.0.1 with a per-user bearer token. It is not a shared intranet server yet.

## Build
Open NexaCoder.sln in Visual Studio with the .NET Framework 4.8 targeting pack, restore and build the NexaSwarmer.Desktop project. The desktop, server and worker should appear together in the desktop bin/Debug or bin/Release folder. Run NexaSwarmer.Desktop.exe; click 서버 시작. If Windows refuses the HTTP listener binding, report the error; do not grant global URL permissions or disable security. The UI can close independently. Stop the server gracefully with Ctrl+C when it was launched from a console. Current preview does not implement a Windows service installer/tray shutdown.

## Configure one trusted project
Click 프로젝트 설정 to open %LOCALAPPDATA%/NexaSwarmer/server.json. Fill a project entry as illustrated below using your own paths and model endpoint. Use only repositories whose code and build/test commands you explicitly trust. Restart server after changing config. Do not put keys in the file; optionally set the named environment variable in the launching user's environment. The server does not push or merge branches.

```json
{
  "port": 18765,
  "projects": [
    {
      "id": "demo",
      "repository": "C:\\Development\\Demo",
      "gitExecutable": "C:\\Program Files\\Git\\cmd\\git.exe",
      "modelEndpoint": "http://127.0.0.1:8080/v1",
      "model": "local",
      "apiKeyEnvironment": "NEXASWARMER_MODEL_TOKEN",
      "testExecutable": "C:\\Program Files\\dotnet\\dotnet.exe",
      "testArguments": ["test", "Demo.Tests.csproj", "--logger", "trx;LogFileName={trx}"],
      "allowTrustedExecution": false,
      "stageTimeoutSeconds": 900
    }
  ]
}
```

Set allowTrustedExecution to true only after checking the project, endpoint and exact test command. Remove apiKeyEnvironment if your model does not need authentication. The configured runner must write a fresh TRX to the provided absolute {trx} path. Clean committed source is required (no existing dirty changes); NexaCoder's owned-worktree coordinator creates a separate task checkout and receipt. The worker runs plan, develop, test, review in fresh sessions. The test stage requires a nonempty all-passing, unskipped TRX, process exit 0, and unchanged candidate HEAD/working tree; the controller independently rereads the evidence digest. A failed test or review can request another development round (maximum three). Any uncertain subprocess exit parks the queue. User approval records acceptance of the tested revision only; integration remains manual.

Local history and run artifacts are under the current Windows user's LocalAppData NexaSwarmer directory. Logs and prompts may contain project code; do not share them indiscriminately. No external service is contacted beyond the selected model endpoint and explicitly configured trusted commands. Git worktrees are **not an OS sandbox**; subprocesses and trusted builds run with the current OS account. Current cancellation waits until active stage exits and does not undo its changes; interrupted work requires operator inspection and explicit retirement; the server checks known worker PID/start markers and preserves the worktree. The local viewer can disconnect or close during a run and reload its durable history after reconnecting. This version has one execution lane, one operator, JSON persistence, basic dashboard and role-specific prompt templates. No commercial-ready claim: multi-user RBAC/TLS, database migration, remote workers, independent test generation, interactive approvals, live streaming, MCP and WPF/device automation, long-soak scheduling, restart reconciliation and automated PR integration remain follow-up milestones.

For isolated local smoke testing, set NEXASWARMER_DATA_DIR for both server and desktop processes to a separate test directory (do not select a shared or untrusted directory).

### Settings window (milestone 2)
Start the local server, then use **프로젝트 설정** to create or edit a project. All paths are on the server computer. Test arguments are entered one per line; the literal `{trx}` marker appears exactly once. The switch allowing execution is an explicit trust decision, not an OS sandbox. A disabled project is saved but cannot launch jobs.
The default model is used only when a role has no override. Plan, QA design, development and review can each have a complete endpoint/model/optional named environment-variable reference. An overridden connection never inherits the default key, even on the same endpoint; one credential reference cannot bind to distinct endpoints. Credential-bearing non-loopback connections require HTTPS. Do not paste API keys in the reference fields. The server reloads its active catalog atomically after a successful save; stale concurrent edits and changes to profiles referenced by pending jobs are refused. The listen port still requires a stopped server. Legacy profiles retain their previous workflow; newly created profiles enable an independent read-only QA design stage by default. QA design is **not** test execution evidence; the trusted command must still produce matching fresh TRX evidence. Approval rechecks the recorded evidence digest and test counters for the exact candidate; old outstanding jobs with no execution ID may need cancellation/requalification after update. Model token counts are shown only when reported, and the source checkout is never the edited destination.
