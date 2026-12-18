using System;
using System.Text.Json.Nodes;

namespace NexaCoder.Core.Llm
{
    /// <summary>Connection settings for an OpenAI-compatible /v1/chat/completions server.</summary>
    public sealed class LlmOptions
    {
        /// <summary>Base URL including /v1, e.g. http://127.0.0.1:8080/v1 (llama.cpp) or http://127.0.0.1:11434/v1 (Ollama).</summary>
        public string BaseUrl { get; set; } = "http://127.0.0.1:8080/v1";

        public string? ApiKey { get; set; }

        public string Model { get; set; } = "local";

        /// <summary>The context size the server actually runs with (llama.cpp -c, Ollama OLLAMA_CONTEXT_LENGTH, vLLM --max-model-len, SGLang --context-length).</summary>
        public int ContextWindow { get; set; } = 32768;

        public int MaxOutputTokens { get; set; } = 4096;

        public double? Temperature { get; set; } = 0.2;

        /// <summary>"native": send tools and read tool_calls. "text": describe tools in the prompt and parse &lt;tool_call&gt; blocks.</summary>
        public string ToolMode { get; set; } = "native";

        /// <summary>Ask for token usage in the stream (stream_options.include_usage).</summary>
        public bool StreamUsage { get; set; } = true;

        /// <summary>Sent as parallel_tool_calls when set (llama.cpp needs true to emit several calls per turn).</summary>
        public bool? ParallelToolCalls { get; set; }

        /// <summary>"none" (default, a local server needs no proxy), "system", or a proxy URL.</summary>
        public string Proxy { get; set; } = "none";

        /// <summary>Abort when the server sends nothing for this long (model loading can be slow).</summary>
        public int IdleTimeoutSeconds { get; set; } = 300;

        /// <summary>Send reasoning back as reasoning_content on assistant messages (only some servers want this).</summary>
        public bool SendReasoning { get; set; }

        /// <summary>
        /// Sent as reasoning_effort when set: "low", "medium" or "high", for gpt-oss on vLLM or SGLang and other reasoning
        /// models. Lower thinks less and leaves more of llm.maxOutputTokens for the answer. null leaves it out.
        /// </summary>
        public string? ReasoningEffort { get; set; }

        /// <summary>
        /// Send gpt-oss's end tokens (&lt;|return|&gt;, &lt;|endoftext|&gt;, &lt;|call|&gt;) as stop_token_ids, for vLLM and SGLang.
        /// null (default): when the model name contains gpt-oss, and after the server failed to parse gpt-oss output
        /// ("Unexpected token 200012 while expecting start token 200006"). false: never.
        /// </summary>
        public bool? HarmonyStopTokens { get; set; }

        /// <summary>Extra request body fields merged into every request, e.g. {"top_k": 20} or chat_template_kwargs.</summary>
        public JsonObject? ExtraBody { get; set; }

        public bool IsTextToolMode => string.Equals(ToolMode, "text", StringComparison.OrdinalIgnoreCase);
    }
}
