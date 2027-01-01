using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    public interface IAgentObserver : IStreamObserver
    {
        void OnStepStart(int step);
        void OnToolCall(ToolCall call, string summary);
        void OnToolResult(ToolCall call, ToolResult result);
        void OnNotice(string message);
        void OnUsage(TokenUsage usage);

        /// <summary>The files sent with the request because the user named them with @, and those that could not be.</summary>
        void OnAttachments(IReadOnlyList<AttachedFile> files);
    }

    /// <summary>An observer that shows what a long-running tool (a subagent) is doing next to its call, instead of as notices.</summary>
    public interface IToolProgressObserver
    {
        void OnToolProgress(ToolCall call, string message);
    }

    /// <summary>An observer that wants to know how long the server did not answer (no answer at all, an interrupted one, HTTP 5xx or 429).</summary>
    public interface IServerSilenceObserver
    {
        void OnServerSilent(TimeSpan lost);
    }

    public class NullAgentObserver : IAgentObserver
    {
        public static readonly NullAgentObserver Instance = new();
        public virtual void OnTextDelta(string text) { }
        public virtual void OnReasoningDelta(string text) { }
        public virtual void OnStepStart(int step) { }
        public virtual void OnToolCall(ToolCall call, string summary) { }
        public virtual void OnToolResult(ToolCall call, ToolResult result) { }
        public virtual void OnNotice(string message) { }
        public virtual void OnUsage(TokenUsage usage) { }
        public virtual void OnAttachments(IReadOnlyList<AttachedFile> files) { }
    }

    public enum AgentStopReason
    {
        Completed,
        MaxSteps,
        DoomLoop,
        Cancelled,
        Error,

        /// <summary>The automatic build or test check still failed after build.maxFixAttempts rounds.</summary>
        CheckFailed,
    }

    public sealed record AgentRunResult(string FinalText, int Steps, AgentStopReason Reason)
    {
        /// <summary>It ended because the server takes no more requests (see <see cref="Llm.LlmException.IsRefusal"/>).</summary>
        public bool Refused { get; init; }

        /// <summary>It ended because the server did not answer, also not when asked again: this says nothing about the model.</summary>
        public bool ServerFailed { get; init; }

        /// <summary>The attempt is stuck, and the request is to begin again (see <see cref="FreshStart"/>).</summary>
        internal bool StartAgain { get; init; }
    }

    public sealed class AgentSession
    {
        public AgentSession(string? id = null) => Id = id ?? NewId();

        public string Id { get; }
        public List<ChatMessage> History { get; } = new();
        public AgentMode Mode { get; set; } = AgentMode.Build;

        /// <summary>Operations whose recovery still needs the user's review, even after the repaired transcript is saved again.</summary>
        public int RecoveryPendingCount { get; private set; }

        internal void RequireRecoveryReview(int count)
        {
            if (count <= 0) return;
            RecoveryPendingCount = (int)Math.Min(int.MaxValue, (long)RecoveryPendingCount + count);
            Mode = AgentMode.Plan;
        }

        /// <summary>Only the user's explicit Build command after inspection acknowledges recovery; switching internally does not.</summary>
        public void SetModeByUser(AgentMode mode)
        {
            if (mode == AgentMode.Build) RecoveryPendingCount = 0;
            Mode = mode;
        }

        public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;

        /// <summary>The first line of the first request, shown when listing sessions.</summary>
        public string? Title { get; set; }

        /// <summary>The request of the turn in progress (or the last turn), kept verbatim when the history is summarized.</summary>
        public string? CurrentRequest { get; set; }

        /// <summary>How often the history was summarized.</summary>
        public int Summaries { get; set; }

        /// <summary>The number of the newest request (turn); numbers are not reused after /undo.</summary>
        public int Turns { get; set; }

        /// <summary>The tools the last request ended with, so "go on" goes on with them (not saved with the session).</summary>
        public Tools.Routing.RouteState? LastRoute { get; set; }

        public TokenUsage? LastUsage { get; private set; }
        public long TotalPromptTokens { get; private set; }
        public long TotalCompletionTokens { get; private set; }

        /// <summary>Prompt tokens served from the server's cache since the session was opened; null when the server never said.</summary>
        public long? TotalCachedPromptTokens { get; private set; }

        /// <summary>Actual/estimated prompt token ratio, learned from server usage reports.</summary>
        public double EstimateScale { get; set; } = 1.0;

        /// <summary>The goal of /goal, running or ended; saved with the session. Null: none was set.</summary>
        public Goals.GoalState? Goal { get; set; }

        /// <summary>The model's plan belongs to the work in progress: written in this request, or in an earlier round of the running goal.</summary>
        public bool PlanInUse => Todos.HasOpen && (Todos.Turn == Turns || (Goal is { Status: Goals.GoalStatus.Running } goal && Todos.Turn >= goal.StartTurn));

        /// <summary>The other folders this session is about; those the user opened are saved with it.</summary>
        public Tools.OtherFolders Folders { get; } = new();

        /// <summary>The plan the model keeps with todo_write; saved with the session while items are open.</summary>
        public TodoList Todos { get; } = new();

        public void AddUsage(TokenUsage usage)
        {
            LastUsage = usage;
            AddTotals(usage);
        }

        /// <summary>Tokens a subagent used: they count, but say nothing about the size of this conversation.</summary>
        public void AddSubagentUsage(TokenUsage usage)
        {
            // Subagents may run at the same time; the agent itself waits for them.
            lock (_usageLock)
            {
                AddTotals(usage);
                SubagentTokens += usage.PromptTokens + usage.CompletionTokens;
            }
        }

        /// <summary>Tokens of a question NexaCoder asked outside the conversation.</summary>
        public void AddSideUsage(TokenUsage usage)
        {
            lock (_usageLock) AddTotals(usage);
        }

        readonly object _usageLock = new();

        /// <summary>The part of the totals that subagents used since the session was opened.</summary>
        public long SubagentTokens { get; private set; }

        void AddTotals(TokenUsage usage)
        {
            TotalPromptTokens += usage.PromptTokens;
            TotalCompletionTokens += usage.CompletionTokens;
            if (usage.CachedPromptTokens is int cached) TotalCachedPromptTokens = (TotalCachedPromptTokens ?? 0) + cached;
        }

        /// <summary>Restores the totals of a saved session.</summary>
        public void RestoreTotals(long promptTokens, long completionTokens)
        {
            TotalPromptTokens = promptTokens;
            TotalCompletionTokens = completionTokens;
        }

        public static string NewId() => DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + ToolCallIds.New().Substring(0, 4);
    }

    /// <summary>Writes every message to .nexacoder/sessions/&lt;id&gt;.jsonl for debugging model behavior.</summary>
    public sealed class TranscriptLog
    {
        readonly string _path;
        readonly object _gate = new();

        public TranscriptLog(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _path = path;
        }

        public string FilePath => _path;

        /// <summary>Where <see cref="WriteEmptyReply"/> writes: next to the transcript.</summary>
        public string EmptyRepliesPath => Path.ChangeExtension(_path, ".empty-replies.log");

        /// <summary>Keeps what the server sent for a reply without an answer. False when it could not be written.</summary>
        public bool WriteEmptyReply(string exchange)
        {
            try
            {
                lock (_gate) File.AppendAllText(EmptyRepliesPath, "=== " + DateTimeOffset.Now.ToString("O") + "\n" + exchange.TrimEnd() + "\n\n");
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Which tools a request gets, and why it got more, to find requests that were taken for the wrong kind.</summary>
        public void WriteRoute(Tools.Routing.RouteState route, string? widened)
        {
            var o = new JsonObject { ["time"] = DateTimeOffset.Now.ToString("O"), ["route"] = route.Kind };
            if (route.All) o["all"] = true;
            o["groups"] = new JsonArray(route.Groups.OrderBy(g => g, StringComparer.Ordinal).Select(g => (JsonNode?)JsonValue.Create(g)).ToArray());
            if (widened is not null) o["widened"] = widened;
            Append(o);
        }

        /// <summary>A request of the user begins; <see cref="Trajectories"/> reads these marks.</summary>
        public void WriteRequest(int turn) => Append(new JsonObject { ["time"] = DateTimeOffset.Now.ToString("O"), ["request"] = turn });

        /// <summary>How the request ended, and which check passed on the code as it is then.</summary>
        public void WriteOutcome(int turn, AgentStopReason reason, string? check)
        {
            var o = new JsonObject { ["time"] = DateTimeOffset.Now.ToString("O"), ["outcome"] = reason.ToString(), ["turn"] = turn };
            if (check is not null) o["check"] = check;
            Append(o);
        }

        /// <summary>All that came of a call that was longer than a reply may be. The conversation keeps only its beginning, and that does not say what the model wanted.</summary>
        public void WriteCutOff(ToolCall call) => Append(new JsonObject { ["time"] = DateTimeOffset.Now.ToString("O"), ["cutOff"] = call.Name, ["tool_call_id"] = call.Id, ["arguments"] = call.Arguments });

        /// <summary>A goal or an evaluation found the result of the last request right.</summary>
        public void WriteVerified(string by, string? task = null)
        {
            var o = new JsonObject { ["time"] = DateTimeOffset.Now.ToString("O"), ["verified"] = by };
            if (task is not null) o["task"] = task;
            Append(o);
        }

        public void WriteUndo(int turn, bool redo) => Append(new JsonObject { ["time"] = DateTimeOffset.Now.ToString("O"), [redo ? "redone" : "undone"] = turn });

        (string System, string Tools, string? Model) _prompt;

        /// <summary>The system prompt and the tools a step was sent with; written when they differ from the last ones.</summary>
        public void WritePrompt(string system, IReadOnlyList<ToolDefinition> tools, LlmOptions llm)
        {
            var now = (system, string.Join(" ", tools.Select(t => t.Name)), llm.Model);
            if (_prompt.Equals(now)) return;
            _prompt = now;
            var o = new JsonObject { ["time"] = DateTimeOffset.Now.ToString("O"), ["model"] = llm.Model, ["system"] = system };
            if (llm.IsTextToolMode) o["textMode"] = true;
            else o["tools"] = OpenAiChatClient.SerializeTools(tools);
            Append(o);
        }

        public void Write(ChatMessage m)
        {
            var o = new JsonObject
            {
                ["time"] = DateTimeOffset.Now.ToString("O"),
                ["role"] = m.Role,
                ["content"] = m.Content,
            };
            if (m.Reasoning is not null) o["reasoning"] = m.Reasoning;
            if (m.RawContent is not null) o["raw"] = m.RawContent;
            if (m.ToolCallId is not null) o["tool_call_id"] = m.ToolCallId;
            if (m.Kind != MessageKind.Normal) o["kind"] = m.Kind.ToString().ToLowerInvariant();
            if (m.Images is { Count: > 0 }) o["images"] = new JsonArray(m.Images.Select(i => (JsonNode)$"{i.Path} ({i.Width}x{i.Height})").ToArray());
            if (m.ToolCalls is { Count: > 0 })
            {
                var calls = new JsonArray();
                foreach (var c in m.ToolCalls) calls.Add(new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["arguments"] = c.Arguments });
                o["tool_calls"] = calls;
                if (m.TextToolCalls) o["text_tool_calls"] = true;
            }

            Append(o);
        }

        void Append(JsonObject o)
        {
            try
            {
                lock (_gate) File.AppendAllText(_path, o.ToJsonString() + "\n");
            }
            catch (IOException)
            {
                // Logging must never break the agent.
            }
        }
    }

    public static class TokenEstimator
    {
        /// <summary>Rough count: ~4 ASCII characters per token, of digits (ids, line numbers) two, one token per other character (e.g. Hangul).</summary>
        public static int Estimate(string? text)
        {
            if (text is null || text.Length == 0) return 0;
            int ascii = 0, digits = 0, other = 0;
            foreach (var c in text)
            {
                if (c >= 128) other++;
                else if (c is >= '0' and <= '9') digits++;
                else ascii++;
            }

            return ascii / 4 + digits / 2 + other + 1;
        }

        public static int Estimate(ChatMessage m)
        {
            int n = 4 + Estimate(m.RawContent ?? m.Content);
            if (m.ToolCalls is not null)
            {
                foreach (var c in m.ToolCalls) n += 8 + Estimate(c.Name) + Estimate(c.Arguments);
            }

            if (m.Images is not null) n += m.Images.Sum(i => i.Tokens);
            if (m.ReasoningStays && m.Reasoning is not null) n += Estimate(m.Reasoning);

            return n;
        }

        public static int Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(Estimate);

        public static int Estimate(IReadOnlyList<ToolDefinition> tools) =>
            tools.Sum(t => 10 + Estimate(t.Name) + Estimate(t.Description) + Estimate(t.Parameters.ToJsonString()));
    }
}
