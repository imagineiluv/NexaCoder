using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;

namespace NexaCoder.Core.Config
{
    public sealed class NexaConfig
    {
        public const string ProjectFileName = "nexacoder.json";

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        static readonly JsonDocumentOptions DocumentOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public LlmOptions Llm { get; set; } = new();
        public AgentOptions Agent { get; set; } = new();
        public ToolLimits Limits { get; set; } = new();

        /// <summary>Added after the built-in defaults; the last matching rule wins.</summary>
        public List<PermissionRule> Permissions { get; set; } = new();

        /// <summary>Treat every "ask" as "allow". Deny rules still apply.</summary>
        public bool AutoApprove { get; set; }

        public static string UserConfigPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexacoder", "config.json");

        /// <summary>
        /// Merges ~/.nexacoder/config.json, then &lt;root&gt;/nexacoder.json, then an explicit file,
        /// then NEXACODER_* environment variables. Objects merge deeply; "permissions" lists are concatenated.
        /// </summary>
        public static NexaConfig Load(string root, string? explicitPath = null, List<string>? sources = null)
        {
            var merged = new JsonObject();

            void MergeFile(string path)
            {
                if (!File.Exists(path)) return;
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(File.ReadAllText(path), documentOptions: DocumentOptions);
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException($"{path}: {ex.Message}", ex);
                }

                if (node is not JsonObject obj) throw new InvalidDataException($"{path}: the root must be a JSON object.");
                DeepMerge(merged, obj);
                sources?.Add(path);
            }

            MergeFile(UserConfigPath);
            MergeFile(Path.Combine(root, ProjectFileName));
            if (explicitPath is not null)
            {
                if (!File.Exists(explicitPath)) throw new FileNotFoundException($"Config file not found: {explicitPath}");
                MergeFile(explicitPath);
            }

            NexaConfig config;
            try
            {
                config = merged.Deserialize<NexaConfig>(JsonOptions) ?? new NexaConfig();
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Invalid configuration: {ex.Message}", ex);
            }

            config.ApplyEnvironment();
            return config;
        }

        public void ApplyEnvironment()
        {
            static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
            if (Env("NEXACODER_BASE_URL") is { } url) Llm.BaseUrl = url;
            if (Env("NEXACODER_MODEL") is { } model) Llm.Model = model;
            if (Env("NEXACODER_API_KEY") is { } key) Llm.ApiKey = key;
            if (int.TryParse(Env("NEXACODER_CONTEXT_WINDOW"), out var ctx) && ctx > 0) Llm.ContextWindow = ctx;
        }

        static void DeepMerge(JsonObject target, JsonObject source)
        {
            foreach (var (key, value) in source.ToList())
            {
                var existingKey = target.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                var existing = existingKey is null ? null : target[existingKey];

                if (value is JsonObject so && existing is JsonObject to)
                {
                    DeepMerge(to, so);
                    continue;
                }

                if (value is JsonArray sa && existing is JsonArray ta && key.Equals("permissions", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var item in sa) ta.Add(item?.DeepClone());
                    continue;
                }

                if (existingKey is not null) target.Remove(existingKey);
                target[key] = value?.DeepClone();
            }
        }
    }

    public sealed class AgentOptions
    {
        public int MaxSteps { get; set; } = 40;

        /// <summary>"warn": apply the edit and report new C# syntax errors. "reject": refuse such edits. "off".</summary>
        public string SyntaxCheck { get; set; } = "warn";

        public bool ShowReasoning { get; set; }

        /// <summary>Identical consecutive tool calls allowed before the next one is refused.</summary>
        public int DoomLoopThreshold { get; set; } = 3;

        /// <summary>Prune old tool output when the estimated prompt reaches this share of the context budget.</summary>
        public double PruneThreshold { get; set; } = 0.8;

        /// <summary>Code page for files that are not valid UTF-8 (default: the system ANSI code page, e.g. 949).</summary>
        public int? FallbackCodePage { get; set; }
    }

    public sealed class ToolLimits
    {
        public int ReadMaxLines { get; set; } = 300;
        public int ReadMaxBytes { get; set; } = 12_000;
        public int LineMaxChars { get; set; } = 500;
        public int GrepMaxResults { get; set; } = 50;
        public int GlobMaxResults { get; set; } = 50;
        public int FindSymbolMaxResults { get; set; } = 30;
        public int ToolOutputMaxChars { get; set; } = 16_000;
        public long MaxFileBytes { get; set; } = 2_000_000;
    }
}
