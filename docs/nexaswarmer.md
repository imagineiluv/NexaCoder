# NexaSwarmer — initial local development preview

NexaSwarmer uses a headless worker referencing NexaCoder.Core and NexaCoder.Tools. The WPF client talks to the background server through versioned HTTP JSON endpoints. It neither starts multiple NexaCoder windows nor owns the execution state. The server binds only 127.0.0.1 with a per-user bearer token. It is not a shared intranet server yet.

## Build
Open NexaCoder.sln in Visual Studio with the .NET Framework 4.8 targeting pack, restore and build the NexaSwarmer.Desktop project. The desktop, server and worker should appear together in the desktop bin/Debug or bin/Release folder. Run NexaSwarmer.Desktop.exe; click 서버 시작. If Windows refuses the HTTP listener binding, report the error; do not grant global URL permissions or disable security. The UI can close independently. Stop the server gracefully with Ctrl+C when it was launched from a console. Current preview does not implement a Windows service installer/tray shutdown.

## Configure one trusted project
Start the server and click 프로젝트 설정. Use the 프로젝트 · 실행, 모델 · 진단, and 개발팀 · 역할 tabs. The equivalent saved configuration is shown below; normally edit it in the UI. Use only repositories whose code and build/test commands you explicitly trust. Save settings in the UI. Restart the server only for port or inherited environment changes. Do not put keys in the file; optionally set the named environment variable in the launching user's environment. The server does not push or merge branches.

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
      "protectedTestPaths": ["Demo.Tests/Check.cs"],
      "enableQaPlan": true,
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


### Safe first development task
1. Use a disposable, clean committed Git repository containing an implementation file and a separately owner-written test project. For example, a small C# calculator with a failing test that expects Value to be 2. Do not choose a production repository for the first trial.
2. Under 프로젝트 · 실행 enter the actual Git and dotnet executable paths, the test command arguments (one per line) and the independent test file/folder paths that exist in the committed baseline. Existing profiles without this explicitly configured scope cannot enqueue new jobs. Test/build project files, common build metadata and typical test directories/names are also read-only. Agents cannot edit Git-ignored files. Test updates and project/build changes require separate owner review outside this preview.
3. In 모델 · 진단 enter the API base and model ID, optionally an environment-variable **name**, never a key. Launch server after the variable is available. Save and reopen settings; choose a role and click 저장된 연결 확인. This checks only the saved /models listing and auth, not inference quality. No redirects or proxy; HTTPS or loopback. Missing/unsupported model listing may still mean the chat endpoint works.
4. In 개발팀 · 역할 choose optional team and individual role display names/guidance. The guidance cannot change allowed tools. Independent QA design is a read-only plan; the actual test runner remains separate. Submit a small task, watch stage history, then inspect the verified SHA and fresh TRX before approving. No branch is automatically merged or pushed.
5. Cancel stops subsequent stages; the current stage is allowed to finish within its configured time limit. A hard worker deadline (stage timeout + 15 seconds) parks uncertain work and does **not** assert descendants have stopped. A timeout or crash requires inspecting processes and the worktree before retiring. A controller restart with an outstanding lease parks rather than replaying that task.
6. Scope protection compares tracked baseline and candidate paths independently of model review; this blocks direct weakening of selected tests/build files, but is not a sandbox or proof that malicious application code cannot interfere with a trusted test process. Only trusted repositories/commands are appropriate; production use requires stronger execution isolation. Actual closed-network GLM quality, long-run and multi-user intranet deployment are not qualified.

### One-command disposable demo (Windows)

From the repository root, in PowerShell:

```powershell
.\samples\NexaSwarmer\New-NexaSwarmerDemo.ps1
```

This creates a **new** temporary Git repository with a deliberately failing C# xUnit test.
It does not modify any existing directory, model configuration, credentials, or remote
branch. Copy the printed fields into the WPF project settings, including the protected
test path. .NET 8 SDK, Git, and the xUnit/test SDK packages (either accessible NuGet
source or preloaded package cache) are needed for the demo. The application itself is
built using the .NET Framework 4.8 targeting pack. If the PowerShell script execution
policy blocks the sample, follow your organization's approved script execution policy;
do not disable it for the demo.

You may use a model that exposes an OpenAI-compatible chat completions endpoint
and supports tool calls. Set its endpoint/model in the WPF settings; the diagnostic
only lists models. Submit the printed goal. The expected result is a separate task
worktree with only Calc.cs changed, two passing tests, a recorded test result and
candidate commit, and a reviewer outcome. The original demo remains intentionally
failing. Approval does not merge or publish the code.

### QA lane evidence (commercial-hardening)
For a legacy single project the old four-line dotnet test command remains accepted if the .csproj has one literal unconditional TargetFramework. The worker adds an explicit -f argument. Ambiguous or multi-target projects must use an owner-defined testLanes manifest. Each lane uses a distinct project/targetFramework and exactly these arguments: test, project path, -f, targetFramework, --logger, trx;LogFileName={trx}. For example:

    "testLanes": [
      { "project": "Demo.Tests.csproj", "targetFramework": "net8.0",
        "arguments": ["test","Demo.Tests.csproj","-f","net8.0","--logger","trx;LogFileName={trx}"] }
    ]

The QA worker creates a separate baseline clone at the pinned base revision, runs the same lanes on baseline and candidate, and stores separate baseline and candidate TRX files per lane and a hashed qa-evidence.json. Baseline failures are permitted only when actual unskipped result rows and counters are complete. Candidate results must be all passing, with the same exact lane-scoped identity set (test GUID, adapter, class, method and display name) and no duplicate executions. Missing/overwritten lanes, ambiguous rows, or adapter/ID changes fail closed. The server independently rereads the manifest, verifies every artifact and checks the current pinned profile before approval. Historical approvals made before this gate cannot be silently reused. Test failure feedback is limited to safe method identifiers and source line numbers; raw exception/output remains local. Build/test is still owner-trusted code, not an OS sandbox. Explicit lanes currently support the fixed dotnet VSTest invocation only; unsupported runners require separate work.
