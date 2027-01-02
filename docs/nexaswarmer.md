# NexaSwarmer V2 — local development preview

NexaSwarmer is a C#/.NET Framework 4.8 WPF client, a background loopback-only server and a headless NexaCoder worker. It does not launch multiple Coder windows. This preview is for trusted local projects; it is not a commercial multi-user deployment or a security sandbox.

## Build and start

1. Prepare the exact NexaDB aggregate local feed as described in [durable queue setup](nexaswarmer-db.md). Use the verified package or build from the pinned NexaDB source. Do not replace it with another NuGet library.
2. In Visual Studio, restore and build NexaSwarmer.Desktop (Release, .NET Framework 4.8 targeting pack, default x64). Desktop, Server, Worker, NexaDB.dll and matching native SQLite runtime must appear together. x86 is explicitly supported by the build configuration; use a separate output directory.
3. Run NexaSwarmer.Desktop.exe, then start the local server and configure a trusted project. This does not start an intranet service. Server binds 127.0.0.1, uses a per-user bearer credential, and does not expose the model token.
4. Use a new NEXASWARMER_DATA_DIR for evaluation of V2, or follow the backup/migration instructions before upgrading data. Do not point the older preview at V2 migrated data.

For a safe first task, run:

```powershell
.\samples\NexaSwarmer\New-NexaSwarmerDemo.ps1
```

The demo creates a new disposable committed Git repository with one intentionally failing and one passing xUnit test. It cannot overwrite an existing destination. Set the printed Git, dotnet, repository, protected test and goal fields. Use a reachable owner-authorized OpenAI-compatible model. The user explicitly enables trusted execution after inspecting the source and QA command. The original source remains unchanged.

## Workflow and practical controls

- Plan → optional independent QA design → Developer → actual independent baseline/candidate QA → Reviewer → human approval. Failed test/review stages may trigger up to three development attempts. A failed or uncertain worker is not automatically replayed.
- QA requires complete, fresh evidence per configured project/framework lane and reconciles individual recorded outcomes/identities with summary counters. It keeps required failing baseline tests in the candidate and rejects missing/ambiguous lane evidence. The trusted command executes on an independent baseline clone and the exact candidate; no model's claim is test evidence.
- Developer receives bounded failure test names and locations, not arbitrary failed-test logs or credentials. It may read scoped tracked files, search C# declarations using Roslyn, and edit approved text sources. It cannot change protected tests, build metadata or Git-ignored paths. Large diff review uses explicit segments and a cross-segment review rather than silent truncation. Extremely large/unsupported output currently fails closed; split the task.
- The dashboard shows job queue/running/repair/approval/interruption states, searchable records, completed stage outcomes and reported token counts/time. Only current lease-fenced diagnostic progress metadata is shown live, including known tool/file names and elapsed time. Missing usage is not zero. F5 refreshes; Ctrl+F focuses search.
- Windows Job Objects contain owned worker and command process trees with pre-resume assignment, timeout and close handling. Credential inheritance is restricted. This is process lifetime management, **not OS sandboxing**. Trusted repositories, test tools and service account are still required. See [containment](nexaswarmer-process-containment.md).
- The NexaDB durable job store migrates legacy JSON non-destructively, persists leases transactionally, parks interrupted jobs, and supports independent project lanes (default 1; 1–4 allowed). Identical, nested or unverifiable repository roots are not run concurrently. The API supports bounded filtering/pagination; the present WPF dashboard still retrieves its compatible job snapshot.
- The "릴리즈 준비" action is only enabled for an approved exact candidate with a known plan baseline. It rechecks QA evidence and source/target cleanliness and prepares a manifest plus forward/reverse patches. No merge, push, apply, or rollback is executed. A stale or diverged baseline requires requalification. See [release preparation](nexaswarmer-release.md).

## Model profiles

Set the complete endpoint, exact model ID, and optional **environment variable name** for the default model or a role override. Never put literal API keys in profile JSON. A role override does not inherit another model's credential. Credential-bearing non-loopback connections require HTTPS. The model-check button tests only the saved /models listing, not tool support or actual inference.

| Preset detected from model ID | Context | Max output | Max steps per stage | Total stage token accounting budget | Effort |
|---|---:|---:|---:|---:|---|
| GLM 5.2 | 8192 | 2048 | 40 | 256000 | adaptive/default |
| Muse-Glimmer | 4096 | 1024 | 24 | 128000 | low |
| Other models | 32768 | 4096 | 40 | 512000 | default |

These are conservative client defaults, not verified server capabilities or a billing guarantee. Adjust using advanced model tuning (default and role-specific), respecting actual endpoint limits. A model with missing accounting can consume more than its estimate; bounded steps/deadlines remain independently enforced.

Example project profile (replace all local paths and endpoints):

```json
{
  "port": 18765,
  "maxParallelJobs": 1,
  "projects": [{
    "id": "demo",
    "repository": "C:\\Development\\Demo",
    "gitExecutable": "C:\\Program Files\\Git\\cmd\\git.exe",
    "modelEndpoint": "https://your-approved-model.example/v1",
    "model": "glm-5.2",
    "apiKeyEnvironment": "NEXASWARMER_GLM_TOKEN",
    "roleModels": {
      "review": {
        "endpoint": "https://your-approved-muse.example/v1",
        "model": "Muse-Glimmer-1.5-30B-oQ2e",
        "apiKeyEnvironment": "NEXASWARMER_MUSE_TOKEN"
      }
    },
    "roleTunings": {
      "review": { "contextWindow": 4096, "maxOutputTokens": 1024, "reasoningEffort": "low" }
    },
    "testExecutable": "C:\\Program Files\\dotnet\\dotnet.exe",
    "testArguments": ["test", "Demo.Tests.csproj", "--logger", "trx;LogFileName={trx}"],
    "protectedTestPaths": ["Check.cs"],
    "enableQaPlan": true,
    "allowTrustedExecution": false,
    "stageTimeoutSeconds": 900
  }]
}
```

For multi-target SDK-style VSTest projects, explicitly declare each lane in advanced settings, with separate fresh artifacts:

```json
[
  {"project":"Demo.Tests.csproj","targetFramework":"net8.0","arguments":["test","Demo.Tests.csproj","-f","net8.0","--logger","trx;LogFileName={trx}"]},
  {"project":"Demo.Tests.csproj","targetFramework":"net10.0","arguments":["test","Demo.Tests.csproj","-f","net10.0","--logger","trx;LogFileName={trx}"]}
]
```

Each required lane must run on the approved dotnet executable. Legacy four-argument single-project settings are inferred only when one literal unconditional TargetFramework exists; unsupported or ambiguous runners are refused. No shared TRX may substitute for two lanes. Current VSTest identity reconciliation refuses unsupported/ambiguous data-driven reports instead of claiming a pass. Other runner adapters and arbitrary command lines require separate support.

## Limits and operations

Close the viewer without killing the server; reopen to inspect history. Stop a console-launched server with Ctrl+C and wait for owned workers; interrupted jobs require inspection before retirement. Do not delete migrated JSON, database or receipts as a recovery shortcut. Keep logs/patches private; they may contain project source. Use only trusted executables and project code. No Windows service installation, OS security sandbox, remote worker, intranet identity/RBAC/TLS, automatic integration or actual equipment controls are deployed. The first preview remains separately available; V2 requires its own verification and actual endpoint-specific tests. Actual GLM 5.2 or Muse-Glimmer inference, long-duration qualification and multi-user operations are not established by synthetic or local fixture tests.
