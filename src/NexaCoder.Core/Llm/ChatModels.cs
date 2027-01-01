using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Core.Llm
{
    public static class Roles
    {
        public const string System = "system";
        public const string User = "user";
        public const string Assistant = "assistant";
        public const string Tool = "tool";
    }

    /// <param name="Extra">
    /// The call's other fields from the server, such as Gemini's extra_content with its thought signature. They go back with the
    /// call unchanged: Gemini refuses the next request when a tool call comes back without its signature.
    /// </param>
    public sealed record ToolCall(string Id, string Name, string Arguments, JsonObject? Extra = null);

    public sealed record ToolDefinition(string Name, string Description, JsonObject Parameters);

    /// <param name="CachedPromptTokens">Prompt tokens the server took from its cache; null when it does not say.</param>
    public sealed record TokenUsage(int PromptTokens, int CompletionTokens, int? CachedPromptTokens = null)
    {
        public int Total => PromptTokens + CompletionTokens;
    }

    /// <summary>Where a user message came from. Only <see cref="Normal"/> messages are typed by the user.</summary>
    public enum MessageKind
    {
        Normal,

        /// <summary>A note from NexaCoder, e.g. after /undo or when a session is resumed.</summary>
        Note,

        /// <summary>The result of an automatic build or test check that the model has to fix.</summary>
        Check,

        /// <summary>A summary that replaced the earlier part of the conversation.</summary>
        Summary,

        /// <summary>Files the user named with @, read and sent just before the request (see Mentions).</summary>
        Attachment,
    }

    public sealed class ChatMessage
    {
        public string Role { get; init; } = Roles.User;
        public string? Content { get; set; }

        /// <summary>Pictures that go with a user message, after its text; null when there are none.</summary>
        public IReadOnlyList<ChatImage>? Images { get; set; }

        /// <summary>The text exactly as the model wrote it, when tool calls were parsed out of it.</summary>
        public string? RawContent { get; init; }

        public string? Reasoning { get; set; }

        /// <summary>The reasoning goes to the server with every request, so it takes room (LlmOptions.SendsAllReasoning).</summary>
        public bool ReasoningStays { get; set; }
        public IReadOnlyList<ToolCall>? ToolCalls { get; init; }
        public string? ToolCallId { get; init; }
        public string? ToolName { get; init; }

        /// <summary>True when the tool calls came from plain text instead of the native tool_calls field.</summary>
        public bool TextToolCalls { get; init; }

        /// <summary>Set when old tool output was replaced to save context.</summary>
        public bool Pruned { get; set; }

        public MessageKind Kind { get; init; }

        /// <summary>
        /// The request (turn of the session) the message belongs to, so /undo can remove a whole turn. A summary has
        /// the newest turn it covers. 0: unknown (sessions saved before turns were numbered).
        /// </summary>
        public int Turn { get; set; }

        internal ChatMessage Copy() => (ChatMessage)MemberwiseClone();

        public static ChatMessage System(string content) => new() { Role = Roles.System, Content = content };

        public static ChatMessage User(string content, MessageKind kind = MessageKind.Normal) => new() { Role = Roles.User, Content = content, Kind = kind };

        public static ChatMessage Assistant(
            string? content,
            IReadOnlyList<ToolCall>? toolCalls = null,
            string? reasoning = null,
            bool textToolCalls = false,
            string? rawContent = null) => new()
            {
                Role = Roles.Assistant,
                Content = content,
                ToolCalls = toolCalls is { Count: > 0 } ? toolCalls : null,
                Reasoning = reasoning,
                TextToolCalls = textToolCalls,
                RawContent = rawContent,
            };

        public static ChatMessage Tool(string toolCallId, string toolName, string content) => new()
        {
            Role = Roles.Tool,
            ToolCallId = toolCallId,
            ToolName = toolName,
            Content = content,
        };
    }

    public sealed class ChatRequest
    {
        public IReadOnlyList<ChatMessage> Messages { get; init; } = Array.Empty<ChatMessage>();
        public IReadOnlyList<ToolDefinition> Tools { get; init; } = Array.Empty<ToolDefinition>();
        public int? MaxTokens { get; init; }

        /// <summary>One of several answers to the same question: a temperature of at least 0.7, or they would all be the same.</summary>
        public bool Varied { get; init; }

        /// <summary>Names accepted in calls the model writes as text, when more tools can be called than <see cref="Tools"/> offers.</summary>
        public IReadOnlyCollection<string>? KnownToolNames { get; init; }

        /// <summary>The reply has to be a tool call (tool_choice "required"). Left out for servers that refuse it.</summary>
        public bool RequireTool { get; init; }

        /// <summary>With <see cref="RequireTool"/>: it has to be this tool, when it is one of <see cref="Tools"/>.</summary>
        public string? RequiredToolName { get; init; }

        /// <summary>
        /// Think little or not at all this time: enable_thinking false for the chat template (Qwen3 and others on vLLM, SGLang,
        /// llama.cpp) and a low reasoning_effort. Left out for servers that refuse them.
        /// </summary>
        public bool ThinkLess { get; init; }

        /// <summary>The answer has to be JSON of this schema (response_format json_schema). Left out for servers that refuse it.</summary>
        public System.Text.Json.Nodes.JsonObject? JsonSchema { get; init; }
    }

    public sealed class ChatResponse
    {
        public string Content { get; init; } = "";
        public string? RawContent { get; init; }
        public string? Reasoning { get; init; }
        public IReadOnlyList<ToolCall> ToolCalls { get; set; } = Array.Empty<ToolCall>();
        public bool ToolCallsFromText { get; init; }

        /// <summary>The answer or the tool calls were found in the reasoning; the reply itself was empty.</summary>
        public bool FromReasoning { get; init; }

        /// <summary>As the server said it, or <see cref="RepeatedText.FinishReason"/>.</summary>
        public string? FinishReason { get; init; }

        /// <summary>Only for a reply without text and tool calls: the request's settings and what the server sent, to find out why.</summary>
        public string? RawExchange { get; init; }
        public TokenUsage? Usage { get; init; }
    }

    /// <summary>Receives ordered deltas from the streaming worker; callbacks need not run on the caller synchronization context. UI observers marshal presentation themselves.</summary>
    public interface IStreamObserver
    {
        void OnTextDelta(string text);
        void OnReasoningDelta(string text);
    }

    public sealed class NullStreamObserver : IStreamObserver
    {
        public static readonly NullStreamObserver Instance = new();
        public void OnTextDelta(string text) { }
        public void OnReasoningDelta(string text) { }
    }

    public interface ILlmClient
    {
        Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken);
    }

    public sealed class LlmException : Exception
    {
        static readonly Regex OverflowPattern = new(
            @"context|too long|exceed|n_ctx|maximum.*tokens|token limit",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // "oMLX prefill memory guard rejected this prompt: ... reduce context length", "CUDA out of memory", "Insufficient Memory (kIOGPU...)" (Metal)
        static readonly Regex MemoryPattern = new(
            @"memory guard|out of memory|OutOfMemory|(?:insufficient|not enough)\s+(?:\w+\s+)?memory",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public LlmException(string message, int? statusCode = null, Exception? inner = null)
            : this(message, statusCode, inner, false) { }

        public LlmException(string message, int? statusCode, Exception? inner, bool partialResponse)
            : base(message, inner)
        {
            StatusCode = statusCode;
            PartialResponse = partialResponse;
        }

        public int? StatusCode { get; }

        /// <summary>The reply had begun: what the error says is about the connection, not about the request.</summary>
        public bool PartialResponse { get; }

        /// <summary>The server did not take the pictures of the request.</summary>
        public bool RefusedPictures { get; set; }

        /// <summary>
        /// Worth another try, also when a part of the reply was there: nothing was done with it. Tools run only from a reply that
        /// came to its end.
        /// </summary>
        public bool IsTransient => StatusCode is null or >= 500 or 429 || IsOutOfMemory;

        /// <summary>
        /// The server has no memory free for this prompt, also when it is much shorter than the context window: other requests and what it keeps
        /// of earlier ones take it, so it may have room again in a moment.
        /// </summary>
        public bool IsOutOfMemory => StatusCode is 400 or 413 or >= 500 && MemoryPattern.IsMatch(Message);

        /// <summary>No credit left, or not let in: the next request gets the same answer.</summary>
        public bool IsRefusal => StatusCode is 401 or 402 or 403;

        public bool IsContextOverflow => StatusCode is 400 or 413 && OverflowPattern.IsMatch(Message) && !IsOutOfMemory;

        // "Prompt is too long: 8800 tokens > 8192 maximum context length" (oMLX), "you requested 9216 tokens (8192 in the messages, ...", "your request has 9000 input
        // tokens" (vLLM), "8192 tokens from the input messages" (SGLang), "request (8800 tokens) exceeds the available context size (8192 tokens)" (llama.cpp).
        static readonly Regex SentTokens = new(
            @"too long:\s*(?<n>[\d,]+)\s*tokens|(?<n>[\d,]+)\s*(?:tokens\s*)?(?:in the messages|input tokens|prompt tokens|(?:tokens )?from the input)|resulted in\s*(?<n>[\d,]+)\s*tokens|""n_prompt_tokens""\s*:\s*(?<n>\d+)|(?:request|input|prompt)\s*\((?<n>[\d,]+)\s*tokens\)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        static readonly Regex ServerWindow = new(
            @"(?:maximum context length|context length|context size|context window)\s*(?:is|of|:)?\s*\(?(?<n>[\d,]+)|>\s*(?<n>[\d,]+)\s*maximum context|""n_ctx""\s*:\s*(?<n>\d+)",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>How many tokens the prompt had that was too long, as the server counted them; null when it does not say.</summary>
        public int? PromptTokens => NumberIn(SentTokens);

        /// <summary>The context window of the server; null when it does not say.</summary>
        public int? ContextWindow => NumberIn(ServerWindow);

        int? NumberIn(Regex pattern) => IsContextOverflow && pattern.Match(Message) is { Success: true } m && int.TryParse(m.Groups["n"].Value.Replace(",", ""), out var n) && n > 0 ? n : null;
    }

    public static class ToolCallIds
    {
        const string Chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

        /// <summary>9 alphanumeric characters: the strictest format chat templates ask for (Mistral).</summary>
        static readonly Random Random = new();

        public static string New()
        {
            var id = new char[9];
            lock (Random)
            {
                for (int i = 0; i < id.Length; i++) id[i] = Chars[Random.Next(Chars.Length)];
            }

            return new string(id);
        }
    }
}
