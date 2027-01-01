using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Cli
{
    internal sealed record SdkRequest(string Id, string Prompt, AgentMode Mode, int TimeoutSeconds, string? RecipePath = null, string? RecipeSha256 = null, bool CheckOnly = false);
    internal sealed record SdkFileEvidence(string Path, string? BeforeSha256, string? JournalSha256, string? CurrentSha256, bool Readable, bool MatchesJournal);
    internal sealed record SdkWorkResult(AgentRunResult? Agent, IReadOnlyList<SdkFileEvidence> Changes, int PermissionRefusals, RecipeRunResult? Recipe = null);

    /// <summary>Native Nexa line-delimited JSON protocol, deliberately not ACP or a generic tool RPC.</summary>
    internal sealed class NativeSdkSession
    {
        internal const int MaxFrameBytes = 65536;
        const int MaxFrames = 1024;
        const int MaxPromptChars = 24000;
        const int MaxProgressEvents = 192;
        const int MaxApprovals = 16;
        internal const int MaxApprovalPreview = 8192;
        const int MaxFinalText = 4000;
        static readonly Regex IdPattern = new(@"\A[A-Za-z0-9_.-]{1,64}\z", RegexOptions.CultureInvariant);
        static readonly Regex Digest = new(@"\A[A-Fa-f0-9]{64}\z", RegexOptions.CultureInvariant);
        static readonly UTF8Encoding Utf8 = new(false, true);
        static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        readonly Func<SdkRequest, IApprovalPrompt, IAgentObserver, CancellationToken, Task<SdkWorkResult>> _runner;
        readonly object _gate = new();
        readonly HashSet<string> _ids = new(StringComparer.Ordinal);
        RunState? _active;
        TextWriter? _output;
        bool _initialized;
        bool _serving;

        public NativeSdkSession(Func<SdkRequest, IApprovalPrompt, IAgentObserver, CancellationToken, Task<SdkWorkResult>> runner) =>
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));

        public async Task<int> ServeAsync(TextReader input, TextWriter output, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_serving) throw new InvalidOperationException("One SDK session can serve only one pipe.");
                _serving = true;
                _output = output;
            }
            var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => stop.TrySetResult(true));
            var reader = new BoundedReader(input);
            int exitCode = 0;
            try
            {
                for (int i = 0; i < MaxFrames && !cancellationToken.IsCancellationRequested; i++)
                {
                    var read = reader.NextAsync();
                    if (await Task.WhenAny(read, stop.Task).ConfigureAwait(false) != read) break;
                    var line = await read.ConfigureAwait(false);
                    if (line is null) break;
                    if (line.TooLarge)
                        Error(null, "frame_too_large", "Frame exceeds 65536 UTF-8 bytes.");
                    else if (await HandleAsync(line.Text!, cancellationToken).ConfigureAwait(false))
                        break;
                    if (i == MaxFrames - 1)
                    {
                        Error(null, "frame_limit", "Session frame budget exhausted.");
                        exitCode = 1;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or DecoderFallbackException or ObjectDisposedException)
            {
                // The pipe is gone or malformed. Never write further approval requests or grant them.
                exitCode = 1;
            }
            finally
            {
                RunState? active;
                lock (_gate) active = _active;
                if (active != null)
                {
                    active.Cancel("pipe_closed");
                    if (active.Flight is { } flight && await Task.WhenAny(flight, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) != flight)
                    {
                        // A non-cooperative dependency can delay cleanup. Do not claim completion or accept another run.
                        Finish(active, null, "cleanup_incomplete");
                        exitCode = 1;
                    }
                }
            }
            return exitCode;
        }

        Task<bool> HandleAsync(string line, CancellationToken owner)
        {
            string? id = null;
            try
            {
                using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 16 });
                var frame = doc.RootElement;
                Fields(frame, "id", "method", "params");
                id = Id(frame, "id");
                if (!_ids.Add(id))
                {
                    Error(id, "duplicate_id", "Request IDs cannot be reused.");
                    return Task.FromResult(false);
                }
                string method = Str(frame, "method", 32);
                var p = Required(frame, "params", JsonValueKind.Object);
                if (method == "initialize")
                {
                    Fields(p, "version");
                    if (_initialized) Error(id, "already_initialized", "Already initialized.");
                    else if (!Required(p, "version", JsonValueKind.Number).TryGetInt32(out int version) || version != 1)
                        Error(id, "unsupported_version", "Native protocol version 1 is required.");
                    else
                    {
                        _initialized = true;
                        Ok(id, new
                        {
                            protocol = "nexa-native-stdio", version = 1, acpCompatible = false,
                            maxActiveRuns = 1, maxFrameBytes = MaxFrameBytes, maxOutputFrameBytes = 128 * 1024, maxPromptChars = MaxPromptChars,
                            maxTimeoutSeconds = 900, maxApprovals = MaxApprovals,
                            capabilities = new[] { "run.plan", "run.build", "approval.respond", "cancel", "recipe.check", "typed_final_evidence" },
                            excluded = new[] { "acp", "shell", "build_process", "test_process", "mcp", "web", "screen", "subagents", "resume", "reasoning_stream" }
                        });
                    }
                    return Task.FromResult(false);
                }
                if (!_initialized)
                {
                    Error(id, "not_initialized", "Initialize with native protocol version 1 first.");
                    return Task.FromResult(false);
                }

                switch (method)
                {
                    case "run":
                        Fields(p, "prompt", "mode", "timeoutSeconds", "recipe");
                        string prompt = Str(p, "prompt", MaxPromptChars);
                        string mode = Str(p, "mode", 5);
                        if (mode is not ("plan" or "build")) throw new FormatException();
                        string? path = null, sha = null;
                        if (p.TryGetProperty("recipe", out var recipe))
                        {
                            Fields(recipe, "path", "sha256");
                            path = Str(recipe, "path", 240);
                            sha = RecipeDigest(recipe);
                        }
                        Start(new SdkRequest(id, prompt, mode == "plan" ? AgentMode.Plan : AgentMode.Build, Timeout(p), path, sha), owner);
                        break;
                    case "recipe.check":
                        Fields(p, "path", "sha256", "timeoutSeconds");
                        Start(new SdkRequest(id, "", AgentMode.Plan, Timeout(p), Str(p, "path", 240), RecipeDigest(p), true), owner);
                        break;
                    case "approval.respond":
                        Fields(p, "runId", "approvalId", "allow");
                        if (!p.TryGetProperty("allow", out var allow) || allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            throw new FormatException();
                        RunState? pending;
                        lock (_gate) pending = _active;
                        if (pending == null || pending.Request.Id != Id(p, "runId") || !pending.Respond(Id(p, "approvalId"), allow.GetBoolean()))
                            Error(id, "approval_unknown", "No matching active approval.");
                        else Ok(id, new { accepted = true });
                        break;
                    case "cancel":
                        Fields(p, "runId");
                        RunState? active;
                        lock (_gate) active = _active;
                        if (active == null || active.Request.Id != Id(p, "runId")) Error(id, "run_unknown", "No matching active run.");
                        else { active.Cancel("requested"); Ok(id, new { cancellationRequested = true }); }
                        break;
                    case "shutdown":
                        Fields(p);
                        Ok(id, new { shutdown = true });
                        return Task.FromResult(true);
                    default:
                        Error(id, "unknown_method", "Unsupported protocol method.");
                        break;
                }
            }
            catch (JsonException)
            {
                Error(id, "invalid_json", "Malformed JSON frame.");
            }
            catch (FormatException)
            {
                Error(id, "invalid_params", "Missing, duplicate, unknown or out-of-range field.");
            }
            return Task.FromResult(false);
        }

        void Start(SdkRequest request, CancellationToken owner)
        {
            lock (_gate)
            {
                if (_active != null)
                {
                    Error(request.Id, "busy", "Only one run at a time.");
                    return;
                }
                var run = new RunState(this, request, owner);
                _active = run;
                Ok(request.Id, new { accepted = true, runId = request.Id });
                run.Flight = Task.Run(async () =>
                {
                    string? failure = null;
                    SdkWorkResult? result = null;
                    try
                    {
                        run.Emit("run.started", new Dictionary<string, object?> { ["mode"] = request.CheckOnly ? "recipe.check" : request.Mode.ToString().ToLowerInvariant() });
                        run.Token.ThrowIfCancellationRequested();
                        result = await _runner(request, run, run, run.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (run.Token.IsCancellationRequested) { }
                    catch (Exception ex) { failure = ex.GetType().Name; }
                    finally
                    {
                        // Do not publish exception bodies: a provider error may contain data or credentials.
                        Finish(run, result, failure);
                        run.Dispose();
                    }
                });
            }
        }

        void Finish(RunState run, SdkWorkResult? result, string? fault)
        {
            lock (_gate)
            {
                if (!run.TryFinish()) return;
                var agent = result?.Agent;
                bool cancelled = run.Token.IsCancellationRequested;
                string status = cancelled ? "Cancelled" :
                    fault != null || result == null ? "Error" :
                    agent is null ? result.Recipe?.Passed == true ? "Completed" : "CheckFailed" :
                    agent.Reason != AgentStopReason.Completed ? agent.Reason.ToString() :
                    agent.Refused || agent.ServerFailed ? "Error" :
                    result.Recipe is { Passed: false } || run.Request.RecipePath != null && result.Recipe == null ? "CheckFailed" :
                    result.PermissionRefusals > 0 ? "CheckFailed" : "Completed";

                string text = agent?.FinalText ?? "";
                var changes = result?.Changes ?? Array.Empty<SdkFileEvidence>();
                var values = new Dictionary<string, object?>
                {
                    ["status"] = status, ["agentStopReason"] = agent?.Reason.ToString(), ["semanticTaskVerified"] = false,
                    ["modelText"] = Cut(text, MaxFinalText), ["modelTextTruncated"] = text.Length > MaxFinalText,
                    ["steps"] = agent?.Steps ?? 0, ["refused"] = agent?.Refused ?? false, ["serverFailed"] = agent?.ServerFailed ?? false,
                    ["permissionRefusals"] = result?.PermissionRefusals ?? 0,
                    ["changes"] = changes.Take(32).ToArray(), ["changesTruncated"] = changes.Count > 32,
                    ["artifactChecksPassed"] = !cancelled && status == "Completed" && result?.Recipe?.Passed == true,
                    ["recipe"] = result?.Recipe, ["cancelReason"] = cancelled ? run.CancelReason ?? "deadline_or_owner" : null,
                    ["errorKind"] = fault, ["cleanupIncomplete"] = fault == "cleanup_incomplete",
                };
                try { run.Emit("run.final", values); }
                catch (SdkFrameTooLargeException)
                {
                    try { run.Emit("run.final", new Dictionary<string, object?> { ["status"] = "Error", ["artifactChecksPassed"] = false, ["errorKind"] = "result_frame_limit", ["cleanupIncomplete"] = false }); }
                    catch (IOException) { }
                }
                catch (IOException) { } // Closed stdout cannot be repaired here.
                // Cleanup-incomplete never opens a slot for another agent.
                if (fault != "cleanup_incomplete" && ReferenceEquals(_active, run)) _active = null;
            }
        }

        void Ok(string id, object result) => Write(new { type = "response", id, ok = true, result });
        void Error(string? id, string code, string message) => Write(new { type = "response", id, ok = false, error = new { code, message } });

        void Write(object value)
        {
            string line = JsonSerializer.Serialize(value, JsonOptions);
            // Output is bounded by fields and counts; an unexpected large frame fails closed.
            if (Utf8.GetByteCount(line) > 128 * 1024) throw new SdkFrameTooLargeException();
            lock (_gate)
            {
                _output!.WriteLine(line);
                _output.Flush();
            }
        }

        sealed class SdkFrameTooLargeException : IOException { }

        static void Fields(JsonElement e, params string[] allowed)
        {
            if (e.ValueKind != JsonValueKind.Object) throw new FormatException();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in e.EnumerateObject())
                if (!seen.Add(property.Name) || !allowed.Contains(property.Name, StringComparer.Ordinal)) throw new FormatException();
        }

        static JsonElement Required(JsonElement e, string name, JsonValueKind kind) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == kind ? value : throw new FormatException();

        static string Str(JsonElement p, string name, int max) =>
            Required(p, name, JsonValueKind.String).GetString() is { } s && !string.IsNullOrWhiteSpace(s) && s.Length <= max ? s : throw new FormatException();

        static string Id(JsonElement p, string name)
        {
            string id = Str(p, name, 64);
            return IdPattern.IsMatch(id) ? id : throw new FormatException();
        }

        static string RecipeDigest(JsonElement p)
        {
            string digest = Str(p, "sha256", 64);
            return Digest.IsMatch(digest) ? digest : throw new FormatException();
        }

        static int Timeout(JsonElement p)
        {
            if (!p.TryGetProperty("timeoutSeconds", out _)) return 180;
            return Required(p, "timeoutSeconds", JsonValueKind.Number).TryGetInt32(out int t) && t >= 1 && t <= 900 ? t : throw new FormatException();
        }

        static string Cut(string value, int max)
        {
            if (value.Length <= max) return value;
            return value.Substring(0, char.IsHighSurrogate(value[max - 1]) ? max - 1 : max);
        }

        sealed record Line(string? Text, bool TooLarge);

        sealed class BoundedReader
        {
            readonly TextReader _input;
            readonly char[] _buffer = new char[2048];
            int _offset, _count;
            public BoundedReader(TextReader input) => _input = input;
            public async Task<Line?> NextAsync()
            {
                var text = new StringBuilder();
                bool tooLarge = false;
                for (;;)
                {
                    if (_offset == _count)
                    {
                        _count = await _input.ReadAsync(_buffer, 0, _buffer.Length).ConfigureAwait(false);
                        _offset = 0;
                        if (_count == 0) return text.Length == 0 && !tooLarge ? null : Finish();
                    }
                    char c = _buffer[_offset++];
                    if (c == '\n') return Finish();
                    if (!tooLarge && text.Length < MaxFrameBytes) text.Append(c);
                    else tooLarge = true;
                }
                Line Finish()
                {
                    if (tooLarge) return new Line(null, true);
                    string line = text.ToString().TrimEnd('\r');
                    return Utf8.GetByteCount(line) > MaxFrameBytes ? new Line(null, true) : new Line(line, false);
                }
            }
        }

        sealed class RunState : NullAgentObserver, IApprovalPrompt, IDisposable
        {
            readonly NativeSdkSession _host;
            readonly CancellationTokenSource _cts;
            readonly CancellationToken _token;
            readonly object _pendingGate = new();
            readonly Dictionary<string, TaskCompletionSource<ApprovalDecision>> _pending = new(StringComparer.Ordinal);
            int _progress, _approvals, _finished;
            long _seq;
            string? _cancelReason;

            public RunState(NativeSdkSession host, SdkRequest request, CancellationToken owner)
            {
                _host = host; Request = request;
                _cts = CancellationTokenSource.CreateLinkedTokenSource(owner);
                _token = _cts.Token;
                _cts.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
            }
            public SdkRequest Request { get; }
            public CancellationToken Token => _token;
            public Task? Flight { get; set; }
            public string? CancelReason => _cancelReason;
            public bool TryFinish() => Interlocked.Exchange(ref _finished, 1) == 0;
            public void Cancel(string reason)
            {
                Interlocked.CompareExchange(ref _cancelReason, reason, null);
                try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            public void Emit(string kind, Dictionary<string, object?>? fields = null, bool progress = false)
            {
                if (progress && (Volatile.Read(ref _finished) != 0 || Interlocked.Increment(ref _progress) > MaxProgressEvents)) return;
                lock (_host._gate)
                {
                    var message = fields ?? new Dictionary<string, object?>();
                    message["type"] = "event"; message["runId"] = Request.Id;
                    message["kind"] = kind; message["sequence"] = ++_seq;
                    _host.Write(message);
                }
            }

            public async Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
            {
                if (request.Action is not ("read" or "edit") || Request.Mode == AgentMode.Plan && request.Action == "edit" ||
                    request.Resource.Length > 400 || request.Title.Length > 1000 ||
                    (request.Preview?.Length ?? 0) > MaxApprovalPreview ||
                    request.Action == "edit" && string.IsNullOrEmpty(request.Preview) ||
                    Interlocked.Increment(ref _approvals) > MaxApprovals)
                    return new ApprovalDecision(ApprovalAnswer.No, "SDK cannot ask for this action or preview within its limits.");
                cancellationToken.ThrowIfCancellationRequested();
                Token.ThrowIfCancellationRequested();
                string approvalId = Guid.NewGuid().ToString("N");
                var answer = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_pendingGate) _pending.Add(approvalId, answer);
                using var own = Token.Register(() => answer.TrySetCanceled());
                using var caller = cancellationToken.Register(() => answer.TrySetCanceled());
                try
                {
                    Emit("approval.required", new Dictionary<string, object?>
                    {
                        ["approvalId"] = approvalId, ["action"] = request.Action, ["resource"] = request.Resource,
                        ["title"] = request.Title, ["preview"] = request.Preview, ["remember"] = "never",
                    });
                    var result = await answer.Task.ConfigureAwait(false);
                    Token.ThrowIfCancellationRequested();
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                finally { lock (_pendingGate) _pending.Remove(approvalId); }
            }

            public bool Respond(string id, bool allow)
            {
                lock (_pendingGate)
                {
                    if (Token.IsCancellationRequested || !_pending.TryGetValue(id, out var answer)) return false;
                    _pending.Remove(id);
                    return answer.TrySetResult(new ApprovalDecision(allow ? ApprovalAnswer.Yes : ApprovalAnswer.No));
                }
            }
            public override void OnStepStart(int step) => Emit("step", new Dictionary<string, object?> { ["step"] = step }, progress: true);
            public override void OnToolCall(ToolCall call, string summary) =>
                Emit("tool.start", new Dictionary<string, object?> { ["name"] = Cut(call.Name, 64) }, progress: true);
            public override void OnToolResult(ToolCall call, ToolResult result) =>
                Emit("tool.end", new Dictionary<string, object?> { ["name"] = Cut(call.Name, 64), ["success"] = !result.IsError }, progress: true);
            public override void OnNotice(string message) => Emit("agent.notice", progress: true);
            public void Dispose() => _cts.Dispose();
        }
    }
}
