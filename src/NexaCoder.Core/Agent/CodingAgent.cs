using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// The tool loop: ask the model, run the tool calls it makes, feed back the results, repeat until it answers
    /// without tool calls. Hardened for small local models: lenient argument parsing, schema checks with
    /// corrective errors, repeated-call detection, retries and context pruning.
    /// </summary>
    public sealed class CodingAgent
    {
        static readonly JsonDocumentOptions LenientJson = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

        readonly ILlmClient _llm;
        readonly ToolRegistry _tools;
        readonly ToolContext _context;
        readonly SystemPromptBuilder _prompt;
        readonly TranscriptLog? _log;
        bool _autoCheckOff;

        public CodingAgent(ILlmClient llm, ToolRegistry tools, ToolContext context, SystemPromptBuilder prompt, AgentSession? session = null, TranscriptLog? log = null)
        {
            _llm = llm;
            _tools = tools;
            _context = context;
            _prompt = prompt;
            _log = log;
            Session = session ?? new AgentSession();
        }

        public AgentSession Session { get; }

        public ToolRegistry Tools => _tools;

        NexaConfig Config => _context.Config;

        public async Task<AgentRunResult> RunAsync(string input, IAgentObserver observer, CancellationToken cancellationToken)
        {
            Append(ChatMessage.User(input));
            var signatures = new List<string>();
            int blockedRepeats = 0;
            int fixRounds = 0;
            bool overflowRetried = false;
            int maxSteps = Math.Max(1, Config.Agent.MaxSteps);

            for (int step = 1; step <= maxSteps; step++)
            {
                if (cancellationToken.IsCancellationRequested) return new AgentRunResult("", step - 1, AgentStopReason.Cancelled);
                observer.OnStepStart(step);

                var tools = _tools.Definitions(Session.Mode);
                var system = _prompt.Build(Session.Mode, tools);
                int fixedTokens = TokenEstimator.Estimate(system) + (Config.Llm.IsTextToolMode ? 0 : TokenEstimator.Estimate(tools));
                ContextPruner.MaybePrune(Session, Config, fixedTokens, observer);

                ChatResponse response;
                try
                {
                    response = await CompleteWithRetryAsync(system, tools, fixedTokens, observer, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new AgentRunResult("", step, AgentStopReason.Cancelled);
                }
                catch (LlmException ex) when (ex.IsContextOverflow && !overflowRetried)
                {
                    overflowRetried = true;
                    observer.OnNotice("The server says the prompt is too long; pruning and retrying.");
                    if (ContextPruner.MaybePrune(Session, Config, fixedTokens, observer, force: true) == 0)
                    {
                        observer.OnNotice("Nothing left to prune. Raise llm.contextWindow on the server and in the config, or start a new session.");
                        return new AgentRunResult(ex.Message, step, AgentStopReason.Error);
                    }

                    step--;
                    continue;
                }
                catch (LlmException ex)
                {
                    observer.OnNotice("LLM error: " + ex.Message);
                    return new AgentRunResult(ex.Message, step, AgentStopReason.Error);
                }

                Append(ChatMessage.Assistant(response.Content, response.ToolCalls, response.Reasoning, response.ToolCallsFromText, response.RawContent));

                if (response.ToolCalls.Count == 0)
                {
                    if (response.FinishReason == "length")
                    {
                        observer.OnNotice("The reply hit the output limit (llm.maxOutputTokens) and may be incomplete.");
                    }

                    string? failure;
                    try
                    {
                        failure = await AutoCheckAsync(observer, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return new AgentRunResult(response.Content, step, AgentStopReason.Cancelled);
                    }

                    if (failure is null) return new AgentRunResult(response.Content, step, AgentStopReason.Completed);
                    if (fixRounds >= Math.Max(0, Config.Build.MaxFixAttempts))
                    {
                        observer.OnNotice($"The automatic check still fails after {fixRounds} fix attempt(s) (build.maxFixAttempts).");
                        return new AgentRunResult(response.Content, step, AgentStopReason.CheckFailed);
                    }

                    // Send the failure back as the next user message; the model fixes it in the same turn.
                    fixRounds++;
                    Append(ChatMessage.User(failure));
                    continue;
                }

                for (int i = 0; i < response.ToolCalls.Count; i++)
                {
                    var call = response.ToolCalls[i];
                    if (cancellationToken.IsCancellationRequested)
                    {
                        AnswerRemaining(response.ToolCalls, i, "cancelled by the user before it ran.");
                        return new AgentRunResult("", step, AgentStopReason.Cancelled);
                    }

                    var signature = Signature(call);
                    int repeats = TrailingRepeats(signatures, signature);
                    signatures.Add(signature);

                    ToolResult result;
                    if (repeats + 1 >= Math.Max(2, Config.Agent.DoomLoopThreshold))
                    {
                        blockedRepeats++;
                        result = ToolResult.Error(
                            $"You already called {call.Name} with these exact arguments {repeats} times in a row; the result will not change. " +
                            "Use the earlier result, try a different approach, or give your answer.");
                        observer.OnNotice($"Blocked a repeated {call.Name} call.");
                    }
                    else
                    {
                        try
                        {
                            result = await ExecuteToolAsync(call, observer, cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            AnswerRemaining(response.ToolCalls, i, "cancelled by the user.");
                            return new AgentRunResult("", step, AgentStopReason.Cancelled);
                        }
                    }

                    Append(ChatMessage.Tool(call.Id, call.Name, result.Output));
                }

                if (blockedRepeats >= 3)
                {
                    observer.OnNotice("Stopping: the model keeps repeating the same tool call.");
                    return new AgentRunResult("", step, AgentStopReason.DoomLoop);
                }
            }

            observer.OnNotice($"Stopped after {maxSteps} steps (agent.maxSteps).");
            return new AgentRunResult("", maxSteps, AgentStopReason.MaxSteps);
        }

        async Task<ChatResponse> CompleteWithRetryAsync(string system, IReadOnlyList<ToolDefinition> tools, int fixedTokens, IAgentObserver observer, CancellationToken cancellationToken)
        {
            int[] delays = new int[] { 2, 5 };
            for (int attempt = 0; ; attempt++)
            {
                var messages = new List<ChatMessage>(Session.History.Count + 1) { ChatMessage.System(system) };
                messages.AddRange(Session.History);
                int estimated = fixedTokens + TokenEstimator.Estimate(Session.History);
                try
                {
                    var response = await _llm.CompleteAsync(new ChatRequest { Messages = messages, Tools = tools }, observer, cancellationToken);
                    if (response.Usage is { PromptTokens: > 0 } usage)
                    {
                        Session.AddUsage(usage);
                        Session.EstimateScale = Compat.Clamp((double)usage.PromptTokens / Math.Max(1, estimated), 0.5, 3.0);
                        observer.OnUsage(usage);
                    }

                    return response;
                }
                catch (LlmException ex) when (ex.IsTransient && attempt < delays.Length && !cancellationToken.IsCancellationRequested)
                {
                    observer.OnNotice($"{ex.Message} Retrying in {delays[attempt]}s...");
                    await Task.Delay(TimeSpan.FromSeconds(delays[attempt]), cancellationToken);
                }
            }
        }

        async Task<ToolResult> ExecuteToolAsync(ToolCall call, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var tool = _tools.Find(call.Name);
            if (tool is null)
            {
                var names = string.Join(", ", _tools.ForMode(Session.Mode).Select(t => t.Name));
                var unknown = ToolResult.Error($"Unknown tool '{call.Name}'. Available tools: {names}.");
                observer.OnToolResult(call, unknown);
                return unknown;
            }

            if (Session.Mode == AgentMode.Plan && !tool.IsReadOnly)
            {
                var blocked = ToolResult.Error($"{tool.Name} is disabled in plan mode. Describe the change in your plan instead.");
                observer.OnToolResult(call, blocked);
                return blocked;
            }

            JsonObject args;
            try
            {
                args = ParseArguments(call.Arguments);
            }
            catch (JsonException ex)
            {
                var bad = ToolResult.Error($"The arguments for {tool.Name} are not valid JSON ({ex.Message}). Send one JSON object that matches: {tool.Parameters.ToJsonString()}");
                observer.OnToolResult(call, bad);
                return bad;
            }

            var missing = Schema.Required(tool.Parameters).Where(name => args[name] is null).ToList();
            if (missing.Count > 0)
            {
                var bad = ToolResult.Error($"Missing required parameter(s) for {tool.Name}: {string.Join(", ", missing)}. Parameters: {tool.Parameters.ToJsonString()}");
                observer.OnToolResult(call, bad);
                return bad;
            }

            var toolArgs = new ToolArgs(args);
            observer.OnToolCall(call, SafeSummary(tool, toolArgs));

            ToolResult result;
            try
            {
                result = await tool.ExecuteAsync(toolArgs, _context, cancellationToken);
            }
            catch (ToolArgException ex)
            {
                result = ToolResult.Error(ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                result = ToolResult.Error(ex.Message);
            }
            catch (Exception ex)
            {
                // A tool bug must not end the session; the model sees the error and can work around it.
                result = ToolResult.Error($"{tool.Name} failed: {ex.GetType().Name}: {ex.Message}");
            }

            int max = Math.Max(1000, Config.Limits.ToolOutputMaxChars);
            if (result.Output.Length > max)
            {
                result = result with { Output = result.Output.Substring(0, max) + $"\n...[output truncated at {max} characters; narrow the request]" };
            }

            observer.OnToolResult(call, result);
            return result;
        }

        /// <summary>
        /// After a turn that changed build inputs (source, project or resource files) and was not built since, runs
        /// the build (or the tests, per build.verify) like the model would. Returns a message for the model when the
        /// check fails because of the code, or null when it passed or could not run (the user gets a notice).
        /// </summary>
        async Task<string?> AutoCheckAsync(IAgentObserver observer, CancellationToken cancellationToken)
        {
            if (Session.Mode != AgentMode.Build || _autoCheckOff) return null;
            var mode = (Config.Build.Verify ?? "").Trim().ToLowerInvariant();
            bool test = mode == "test";
            if (!test && mode != "build") return null;

            var state = _context.Verification;
            var changed = _context.Backups.ChangedSince(test ? state.TestedVersion : state.BuiltVersion);
            if (!changed.Any(VerificationState.IsBuildInput)) return null;
            var tool = _tools.Find(test ? "test" : "build");
            if (tool is null) return null;

            var args = new ToolArgs(new JsonObject { ["automatic"] = true });
            var call = new ToolCall("auto-check-" + ToolCallIds.New(), tool.Name, args.Raw.ToJsonString());
            var before = state.LastReport;
            observer.OnToolCall(call, SafeSummary(tool, args));
            ToolResult result;
            try
            {
                result = await tool.ExecuteAsync(args, _context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = ToolResult.Error($"{tool.Name} failed: {ex.Message}");
            }

            var report = state.LastReport;
            bool ran = report is not null && !ReferenceEquals(report, before);

            // When nothing could be checked, the notice below says so; do not also show the result as an error.
            if (!ran || report!.Outcome != CheckOutcome.Unavailable) observer.OnToolResult(call, result);
            if (!ran)
            {
                // Refused by the user or a rule, or the tool failed before running: do not ask again this session.
                _autoCheckOff = true;
                observer.OnNotice("The automatic check did not run, and is off for this session: " + FirstLine(result.Output));
                return null;
            }

            switch (report!.Outcome)
            {
                case CheckOutcome.Passed:
                    return null;
                case CheckOutcome.Unavailable:
                    if (report.ProblemIsPermanent) _autoCheckOff = true;
                    observer.OnNotice("Automatic check skipped: " + FirstLine(report.Text) + (report.ProblemIsPermanent ? " (off for this session)" : ""));
                    return null;
            }

            if (report.OnlySetupErrors && !changed.Any(VerificationState.IsProjectFile))
            {
                observer.OnNotice("The build fails because of the build setup (NuGet packages, .NET SDK or MSBuild), not because of the code. Fix the setup and build again.");
                return null;
            }

            var text = report.Text;
            int max = Math.Max(1000, Config.Limits.ToolOutputMaxChars);
            if (text.Length > max) text = text.Substring(0, max) + "\n...[truncated]";
            return $"[automatic check] You changed code, so the {(test ? "tests" : "build")} ran automatically and failed:\n{text}\n\n" +
                   "Fix the problems your change caused, then reply again. If a problem was there before your change and is " +
                   "unrelated to the task, leave it and say so in your reply.";
        }

        static string FirstLine(string text)
        {
            var line = text.Split('\n')[0].Trim();
            return line.Length > 200 ? line.Substring(0, 200) + "..." : line;
        }

        static string SafeSummary(ITool tool, ToolArgs args)
        {
            try
            {
                return tool.Summarize(args);
            }
            catch (Exception)
            {
                return tool.Name;
            }
        }

        /// <summary>Parses tool-call arguments leniently (trailing commas, comments, double-encoded JSON).</summary>
        public static JsonObject ParseArguments(string arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments)) return new JsonObject();
            var node = JsonNode.Parse(arguments, documentOptions: LenientJson);

            // Some models double-encode: "{\"path\": \"a.cs\"}"
            if (node is JsonValue v && v.TryGetValue<string>(out var inner)) node = JsonNode.Parse(inner, documentOptions: LenientJson);
            return node as JsonObject ?? throw new JsonException("expected a JSON object");
        }

        static string Signature(ToolCall call)
        {
            string args;
            try
            {
                args = ParseArguments(call.Arguments).ToJsonString();
            }
            catch (JsonException)
            {
                args = call.Arguments.Trim();
            }

            return call.Name.ToLowerInvariant() + "\u0000" + args;
        }

        static int TrailingRepeats(List<string> signatures, string signature)
        {
            int n = 0;
            for (int i = signatures.Count - 1; i >= 0 && signatures[i] == signature; i--) n++;
            return n;
        }

        void AnswerRemaining(IReadOnlyList<ToolCall> calls, int from, string message)
        {
            // Every tool call needs a result, or the next request is invalid.
            for (int j = from; j < calls.Count; j++) Append(ChatMessage.Tool(calls[j].Id, calls[j].Name, "ERROR: " + message));
        }

        void Append(ChatMessage message)
        {
            Session.History.Add(message);
            _log?.Write(message);
        }

        /// <summary>Adds a note the model will see with the next user message (e.g. after /undo).</summary>
        public void AddNote(string note) => Append(ChatMessage.User("[note] " + note));
    }
}
