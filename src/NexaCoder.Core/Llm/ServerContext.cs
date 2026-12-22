using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexaCoder.Core.Llm
{
    /// <summary>The context size a server runs a model with, which can be smaller than what the model could take and than llm.contextWindow.</summary>
    /// <param name="Tokens">Tokens of prompt and answer together.</param>
    /// <param name="Source">Where the server says so, such as "context_length of /api/ps".</param>
    public sealed record ServerContext(int Tokens, string Source)
    {
        /// <summary>An address that may tell the size, and how to read its answer. Servers answer only their own; the rest say 404 or something else.</summary>
        internal sealed class Place
        {
            public Place(string path, string field, Func<JsonNode, string, IEnumerable<int?>> read)
            {
                Path = path;
                Field = field;
                _read = read;
            }

            readonly Func<JsonNode, string, IEnumerable<int?>> _read;

            /// <summary>From the server's root, which is llm.baseUrl without /v1.</summary>
            public string Path { get; }

            public string Field { get; }

            /// <summary>The size in <paramref name="json"/>, or null. A model that is loaded several times has the smallest: any of them may answer.</summary>
            public ServerContext? Read(string json, string model)
            {
                JsonNode? root;
                try
                {
                    root = JsonNode.Parse(json);
                }
                catch (JsonException)
                {
                    return null;
                }

                if (root is null) return null;
                var sizes = _read(root, model).Where(n => n > 0).ToList();
                return sizes.Count == 0 ? null : new ServerContext(sizes.Min()!.Value, $"{Field} of {Path}");
            }
        }

        internal static readonly IReadOnlyList<Place> Places = new[]
        {
            // vLLM, SGLang
            new Place("/v1/models", "max_model_len", (root, model) =>
                Items(root, "data").Where(m => Is(m, "id", model)).Select(m => Number(m, "max_model_len"))),
            // Ollama: only models in memory, so ask after a request
            new Place("/api/ps", "context_length", (root, model) =>
                Items(root, "models").Where(m => Is(m, "name", model) || Is(m, "model", model)).Select(m => Number(m, "context_length"))),
            // LM Studio 0.4 and later, then before
            new Place("/api/v1/models", "loaded_instances.config.context_length", (root, model) =>
                Items(root, "models").SelectMany(m => Items(m, "loaded_instances").Where(i => Is(m, "key", model) || Is(i, "id", model)))
                    .Select(i => Number(Child(i, "config"), "context_length"))),
            new Place("/api/v0/models", "loaded_context_length", (root, model) =>
                Items(root, "data").Where(m => Is(m, "id", model)).Select(m => Number(m, "loaded_context_length"))),
            // llama-server: one model, whatever name a request has
            new Place("/props", "default_generation_settings.n_ctx", (root, _) =>
                new[] { Number(Child(root, "default_generation_settings"), "n_ctx") }),
        };

        /// <summary>The lines 'nexacoder ping' prints: both sizes, and what to do when the server's is the smaller one.</summary>
        public static string Describe(ServerContext? server, int contextWindow)
        {
            if (server is null) return $"Context: {contextWindow:N0} tokens (llm.contextWindow; this server does not say what it runs with)";
            var line = $"Context: {server.Tokens:N0} tokens on the server ({server.Source}), llm.contextWindow {contextWindow:N0}";
            if (server.Tokens >= contextWindow) return line;
            return line + Environment.NewLine +
                   "  warning: the server takes less than NexaCoder sends. Longer prompts fail, or lose their beginning without an error (the rules and the request)." +
                   Environment.NewLine +
                   $"  Give the server more context (Ollama OLLAMA_CONTEXT_LENGTH, LM Studio's context length of the loaded model, llama-server -c), or set llm.contextWindow to {server.Tokens}.";
        }

        static JsonNode? Child(JsonNode? node, string name) => node is JsonObject o ? o[name] : null;

        static IEnumerable<JsonNode> Items(JsonNode? node, string name) => Child(node, name) is JsonArray items ? items.OfType<JsonNode>() : Array.Empty<JsonNode>();

        static int? Number(JsonNode? node, string name) => Child(node, name) is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

        /// <summary>Whether the entry is the model of the settings. Ollama lists "qwen3" as "qwen3:latest".</summary>
        static bool Is(JsonNode node, string name, string model) =>
            Child(node, name) is JsonValue v && v.TryGetValue<string>(out var text) &&
            (string.Equals(text, model, StringComparison.OrdinalIgnoreCase) || string.Equals(text, model + ":latest", StringComparison.OrdinalIgnoreCase));
    }
}
