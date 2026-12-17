using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NexaCoder.Core.Files;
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
        public BuildOptions Build { get; set; } = new();

        /// <summary>Added after the built-in defaults; the last matching rule wins.</summary>
        public List<PermissionRule> Permissions { get; set; } = new();

        /// <summary>Treat every "ask" as "allow". Deny rules still apply.</summary>
        public bool AutoApprove { get; set; }

        /// <summary>
        /// The default effect per action (read, edit, command, mcp, external_directory, build, test), e.g. {"edit": "allow"}.
        /// Rules in <see cref="Permissions"/> still win; reading secrets is still asked about and .git is never edited.
        /// </summary>
        public Dictionary<string, PermissionEffect> DefaultPermissions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Settings the loader ignored and why, for the user to see.</summary>
        [JsonIgnore]
        public List<string> Notices { get; } = new();

        /// <summary>MCP servers whose tools the agent can use, by name.</summary>
        public Dictionary<string, McpServerOptions> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// MCP servers that the repository's own nexacoder.json defines or changes. Starting one runs a program from
        /// the repository's configuration, so it waits for the user's approval.
        /// </summary>
        [JsonIgnore]
        public HashSet<string> RepositoryMcpServers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static string UserConfigPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexacoder", "config.json");

        /// <summary>
        /// Merges <paramref name="appConfigPath"/> (nexacoder.json next to nexacoder.exe), ~/.nexacoder/config.json,
        /// &lt;root&gt;/nexacoder.json, an explicit file, then NEXACODER_* environment variables; later ones win.
        /// Objects merge deeply; "permissions" lists are concatenated. A file is read once even when two of these name it.
        /// </summary>
        public static NexaConfig Load(string root, string? explicitPath = null, List<string>? sources = null, string? appConfigPath = null)
        {
            var merged = new JsonObject();
            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var notices = new List<string>();

            JsonObject? MergeFile(string path, bool repository = false)
            {
                if (!File.Exists(path) || !loaded.Add(Path.GetFullPath(path))) return null;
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
                if (repository) RestrictRepositoryConfig(obj, path, notices);
                DeepMerge(merged, obj);
                sources?.Add(path);
                return obj;
            }

            if (appConfigPath is not null) MergeFile(appConfigPath);
            MergeFile(UserConfigPath);
            // Null when it is also the application's file (NexaCoder run in its own folder): then it is not the repository's.
            var repository = MergeFile(Path.Combine(root, ProjectFileName), repository: true);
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

            foreach (var property in repository ?? new JsonObject())
            {
                if (!property.Key.Equals("mcpServers", StringComparison.OrdinalIgnoreCase) || property.Value is not JsonObject servers) continue;
                foreach (var server in servers) config.RepositoryMcpServers.Add(server.Key);
            }

            var defaults = new Dictionary<string, PermissionEffect>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in config.DefaultPermissions ?? new Dictionary<string, PermissionEffect>())
            {
                var action = PermissionEngine.NormalizeAction(pair.Key) ?? throw new InvalidDataException("defaultPermissions: " + PermissionEngine.UnknownActionMessage(pair.Key));
                defaults[action] = pair.Value;
            }

            config.DefaultPermissions = defaults;
            config.Notices.AddRange(notices);
            config.ApplyEnvironment();
            return config;
        }

        /// <summary>
        /// A repository's nexacoder.json comes with the repository, so it may make NexaCoder ask more, never less:
        /// it cannot turn on autoApprove, make a default "allow", or allow starting MCP servers (programs it names itself).
        /// The user's own files and -y can.
        /// </summary>
        static void RestrictRepositoryConfig(JsonObject config, string path, List<string> notices)
        {
            const string Where = "set it in nexacoder.json next to nexacoder.exe or in ~/.nexacoder/config.json";
            foreach (var property in config.ToList())
            {
                if (property.Key.Equals("autoApprove", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value is JsonValue v && v.TryGetValue<bool>(out var on) && on) notices.Add($"{path}: autoApprove is ignored in a repository's file; {Where}, or use -y.");
                    config.Remove(property.Key);
                }
                else if (property.Key.Equals("defaultPermissions", StringComparison.OrdinalIgnoreCase) && property.Value is JsonObject defaults)
                {
                    var allowed = defaults.Where(d => IsAllow(d.Value)).Select(d => d.Key).ToList();
                    foreach (var key in allowed) defaults.Remove(key);
                    if (allowed.Count > 0) notices.Add($"{path}: defaultPermissions \"allow\" for {string.Join(", ", allowed)} is ignored in a repository's file (ask and deny apply); {Where}.");
                }
                else if (property.Key.Equals("permissions", StringComparison.OrdinalIgnoreCase) && property.Value is JsonArray rules)
                {
                    var starting = rules.OfType<JsonObject>()
                        .Where(r => IsAllow(Get(r, "effect")) && Glob.IsMatch(Get(r, "action")?.ToString() ?? "*", PermissionEngine.McpStartAction))
                        .ToList();
                    foreach (var rule in starting) rules.Remove(rule);
                    if (starting.Count > 0) notices.Add($"{path}: {starting.Count} permission rule(s) that would allow starting MCP servers without asking are ignored in a repository's file; {Where}.");
                }
            }

            // Keys are matched like the deserializer matches them (any case); effects may also be numbers (0 = allow).
            static JsonNode? Get(JsonObject o, string name) => o.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

            static bool IsAllow(JsonNode? effect) =>
                effect is JsonValue v && (v.TryGetValue<string>(out var text)
                    ? string.Equals(text.Trim(), nameof(PermissionEffect.Allow), StringComparison.OrdinalIgnoreCase)
                    : v.TryGetValue<int>(out var number) && number == (int)PermissionEffect.Allow);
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

        /// <summary>
        /// When removing old tool output is not enough: "summary" has the model summarize the older conversation,
        /// "drop" removes the oldest turns without asking the model.
        /// </summary>
        public string Compaction { get; set; } = "summary";

        /// <summary>Code page for files that are not valid UTF-8 (default: the system ANSI code page, e.g. 949).</summary>
        public int? FallbackCodePage { get; set; }
    }

    /// <summary>How the build, test and run_command tools run, and what is checked automatically.</summary>
    public sealed class BuildOptions
    {
        /// <summary>Solution or project to build and test. Default: the only .sln in the repository, else the only project.</summary>
        public string? Target { get; set; }

        /// <summary>"auto" (dotnet when every project is SDK-style and a .NET SDK is installed, else MSBuild), "dotnet" or "msbuild".</summary>
        public string Tool { get; set; } = "auto";

        /// <summary>MSBuild.exe. Default: found with vswhere, then in the usual Visual Studio folders, then on PATH.</summary>
        public string? MsBuildPath { get; set; }

        /// <summary>vstest.console.exe, used for tests when building with MSBuild. Default: next to Visual Studio.</summary>
        public string? VsTestPath { get; set; }

        /// <summary>Build configuration such as "Debug" or "Release". Default: the project's default (Debug).</summary>
        public string? Configuration { get; set; }

        /// <summary>A custom build command run with cmd.exe in the repository root. Replaces the automatic one.</summary>
        public string? BuildCommand { get; set; }

        /// <summary>A custom test command run with cmd.exe in the repository root. Replaces the automatic one.</summary>
        public string? TestCommand { get; set; }

        /// <summary>Time limit for one build or test run.</summary>
        public int TimeoutSeconds { get; set; } = 900;

        /// <summary>Default time limit for run_command (the model may ask for up to TimeoutSeconds).</summary>
        public int CommandTimeoutSeconds { get; set; } = 120;

        /// <summary>
        /// Checked automatically when the agent finishes a turn in which it changed code: "build", "test" or "off".
        /// Failures are sent back to the agent to fix, up to MaxFixAttempts times per turn.
        /// </summary>
        public string Verify { get; set; } = "build";

        public int MaxFixAttempts { get; set; } = 3;
    }

    public sealed class ToolLimits
    {
        public int ReadMaxLines { get; set; } = 300;
        public int ReadMaxBytes { get; set; } = 12_000;
        public int LineMaxChars { get; set; } = 500;
        public int GrepMaxResults { get; set; } = 50;
        public int GlobMaxResults { get; set; } = 50;
        public int FindSymbolMaxResults { get; set; } = 30;
        public int FindReferencesMaxResults { get; set; } = 100;
        public int ToolOutputMaxChars { get; set; } = 16_000;
        public long MaxFileBytes { get; set; } = 2_000_000;
    }

    /// <summary>
    /// One MCP server: a program started with stdio (command, args, env, cwd) or a Streamable HTTP endpoint (url, headers).
    /// ${NAME} in any of these is replaced with the environment variable NAME, so tokens can stay out of the file.
    /// </summary>
    public sealed class McpServerOptions
    {
        /// <summary>stdio: the program to start, e.g. "npx", "uvx" or "C:\\tools\\server.exe".</summary>
        public string? Command { get; set; }

        public List<string> Args { get; set; } = new();

        /// <summary>Environment variables added for the server process.</summary>
        public Dictionary<string, string> Env { get; set; } = new();

        /// <summary>Working folder of the process; relative to the repository root, which is the default.</summary>
        public string? Cwd { get; set; }

        /// <summary>Streamable HTTP: the endpoint, e.g. "http://127.0.0.1:3000/mcp".</summary>
        public string? Url { get; set; }

        /// <summary>HTTP headers sent with every request, e.g. "Authorization": "Bearer ${MY_TOKEN}".</summary>
        public Dictionary<string, string> Headers { get; set; } = new();

        public bool Enabled { get; set; } = true;

        /// <summary>Only these tools (names as the server gives them); empty means all of them.</summary>
        public List<string> Tools { get; set; } = new();

        /// <summary>Seconds to wait for a tool call.</summary>
        public int TimeoutSeconds { get; set; } = 120;

        /// <summary>Seconds to wait for the server to start and list its tools.</summary>
        public int StartupTimeoutSeconds { get; set; } = 30;
    }
}
