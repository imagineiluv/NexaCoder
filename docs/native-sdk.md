# Native application integration (preview)

NexaCoder exposes a deliberately limited, C# .NET Framework 4.8-compatible process
protocol. It is **not ACP**, not an MCP server or an unrestricted command RPC.
A desktop application can start the installed CLI and use its UTF-8 stdin/stdout
without a browser, Node.js, or a new network listener.

```powershell
nexacoder.exe sdk-stdio -C C:\Dev\Sandbox --base-url http://127.0.0.1:8000/v1 --model local-model
```

The application operator sets the one workspace, endpoint and model; messages
cannot change any of them. Existing owner/company policy is checked, and no
LLM request occurs until an explicit run. Authentication comes from the
existing config for the same endpoint, or NEXACODER_SDK_API_KEY intentionally set for this endpoint. Switching endpoints clears the inherited generic key. The explicit owner config and user configuration folder must be outside the workspace. Supply secrets
through the environment/approved configuration rather than the process argument
list or protocol. Raw extraBody configuration is disabled in this restricted
mode. The caller must be trusted: neither the child process nor this protocol
is a Windows OS sandbox.

## Wire protocol

Each request and response is one UTF-8 JSON object terminated by LF.
Request IDs are unique in the pipe (64 ASCII letters, digits, underscore,
period or hyphen). Requests have precisely id, method and params; unknown fields,
duplicate properties and versions other than 1 are rejected. Example, one line
per request:

```json
{"id":"i","method":"initialize","params":{"version":1}}
{"id":"r","method":"run","params":{"mode":"plan","prompt":"Describe the changes needed in src/Parser.cs.","timeoutSeconds":120}}
```

Wait for initialize's response, then inspect its capability list.
For run.build, use mode "build"; each actual edit asks once even if ordinary
owner preferences would auto-approve. The application displays the complete
complete normalized before/after JSON preview and must collect a decision. If the complete preview exceeds 8,192 characters, no approval is offered and the edit is refused. The preview preserves line breaks and marker-like text as escaped data rather than interpreting it as a diff marker. Never auto-respond yes because a
model requested approval.

```json
{"id":"a","method":"approval.respond","params":{"runId":"r","approvalId":"<issued-approval-id>","allow":false}}
{"id":"c","method":"cancel","params":{"runId":"r"}}
{"id":"s","method":"shutdown","params":{}}
```

Only an issued, pending approval for the exact current run can be answered;
approval is not remembered. Closing stdin or cancelling releases pending
approvals. Wait for the terminal event before closing the pipe when possible.
There is one concurrent run per process, a 64 KiB input / 128 KiB output frame limits, 24,000
prompt characters, 1–900s run timeout, and at most 16 approvals.

Responses are correlated by id, and events by runId/sequence. Event kinds:
run.started, step, tool.start, tool.end, agent.notice, approval.required,
run.final. Only approved literal relative text-file reads and (build mode)
native edit/write tools are provided. Approved file writes use the existing
tracker and backup journal. Plan mode cannot edit. No added folders, shell,
build/test execution, MCP/equipment, web, screen, subagents, implicit
attachments, or resumed history are provided. The applications may run their
own separately authorized tests. No live reasoning stream is exposed.
Do not assume this subset supports every Desktop/CLI tool.

A model saying "done" does not prove work was correct. run.final contains the
actual agentStopReason, refused/serverFailed, permission refusals, and bounded
file-change evidence (before/journal/current SHA-256 and match status).
"Completed" means the agent ended normally, not successful build or semantic
verification. semanticTaskVerified is always false.

Use a caller-authored, SHA-256-pinned recipe when there is an exact artifact
contract (see the executable recipe guide). A model-free check:

```json
{"id":"v","method":"recipe.check","params":{"path":"checks.json","sha256":"<64 hexadecimal SHA-256 digits>","timeoutSeconds":30}}
```

Or supply `"recipe":{"path":"checks.json","sha256":"<digest>"}` in a run's params
to verify after a normal run. The artifactChecksPassed flag means all explicitly
declared checks passed, not that they cover every aspect of the requested task.
Wrong/stale manifests fail. A cancelled run is not a verified result.

## C# caller (asynchronous pipe, no libraries beyond existing System.Text.Json)

This example starts a child in a trusted test workspace, requests negotiation,
and waits for its terminal event. The application's UI should marshal updates
to its Dispatcher. Do not construct shell command strings from model text.
The sample does not grant any edit; production approval UI must present the
issued preview and use the matching IDs for the operator's decision.

```csharp
using System;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

static async Task RunPlan()
{
    var start = new ProcessStartInfo {
        FileName = @"C:\Tools\NexaCoder\nexacoder.exe",
        Arguments = @"sdk-stdio -C ""C:\Dev\Sandbox"" --base-url http://127.0.0.1:8000/v1 --model local-model",
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = new UTF8Encoding(false, true),
        StandardErrorEncoding = Encoding.UTF8
    };
    using (var p = Process.Start(start))
    {
        var drainError = p.StandardError.ReadToEndAsync(); // prevent a stderr pipe deadlock
        p.StandardInput.AutoFlush = true;
        await p.StandardInput.WriteLineAsync(
            "{\"id\":\"init\",\"method\":\"initialize\",\"params\":{\"version\":1}}");
        var init = JsonNode.Parse(await p.StandardOutput.ReadLineAsync());
        if ((bool?)init["ok"] != true || (string)init["result"]["protocol"] != "nexa-native-stdio")
            throw new InvalidOperationException("Protocol mismatch.");
        await p.StandardInput.WriteLineAsync(
            "{\"id\":\"plan1\",\"method\":\"run\",\"params\":{\"mode\":\"plan\",\"prompt\":\"Review src/Parser.cs.\",\"timeoutSeconds\":90}}");
        string line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null)
        {
            var frame = JsonNode.Parse(line);
            if ((string)frame["kind"] == "run.final" && (string)frame["runId"] == "plan1")
            {
                Console.WriteLine(line); // display the typed result to the owner
                break;
            }
        }
        await p.StandardInput.WriteLineAsync(
            "{\"id\":\"stop\",\"method\":\"shutdown\",\"params\":{}}");
        p.StandardInput.Close();
        await drainError;
        p.WaitForExit();
    }
}
```

For cancellation/transport failure, use a caller-side deadline and close the
input pipe; a non-cooperative child may need to be terminated. Never retry an
uncertain edit automatically; reconcile approved paths and their actual hashes
with the journal first. This preview does not offer generalized ACP negotiation,
client resource APIs, cross-process session replay, streaming token events, or
arbitrary process execution.
