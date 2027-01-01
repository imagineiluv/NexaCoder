using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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

        static readonly Regex Variable = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

        static readonly JsonDocumentOptions DocumentOptions = new()
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public LlmOptions Llm { get; set; } = new();
        public AgentOptions Agent { get; set; } = new();
        public ToolLimits Limits { get; set; } = new();
        public BuildOptions Build { get; set; } = new();

        /// <summary>Owner-only fail-closed admission: require a verified OS isolation backend for execution. None is currently available.</summary>
        public bool RequireOsIsolation { get; set; }

        /// <summary>Canonical owner configuration files and possible higher-priority app/user format alternatives. Never serialized from repository input.</summary>
        [JsonIgnore]
        public IReadOnlyList<string> OwnerConfigPaths { get; private set; } = Array.Empty<string>();

        // The goal copy config is JSON-cloned, which intentionally cannot deserialize this owner authority.
        // Preserve trusted originals (including external owner paths) and rebase only descendants into the copy.
        internal void PreserveOwnerConfigPathsForCopy(NexaConfig source, string originalRoot, string copyRoot)
        {
            originalRoot = PathUtil.Normalize(originalRoot);
            copyRoot = PathUtil.Normalize(copyRoot);
            var paths = new HashSet<string>(source.OwnerConfigPaths, PathUtil.Comparer);
            foreach (var path in source.OwnerConfigPaths.Where(path => PathUtil.IsBelow(originalRoot, path)))
                paths.Add(PathUtil.Normalize(Path.Combine(copyRoot, PathUtil.Below(originalRoot, path))));
            OwnerConfigPaths = Array.AsReadOnly(paths.ToArray());
        }

        /// <summary>The optional web tools (off by default).</summary>
        public WebOptions Web { get; set; } = new();

        /// <summary>Reading the windows of other programs (off by default).</summary>
        public ComputerOptions Computer { get; set; } = new();

        /// <summary>The project wiki (markdown pages with an index.md) the agent reads before the code.</summary>
        public WikiOptions Wiki { get; set; } = new();

        /// <summary>Owner rules, followed by repository restrictions. Deny takes precedence.</summary>
        public List<PermissionRule> Permissions { get; set; } = new();

        /// <summary>Skip ordinary read/edit/build/test approval; sensitive actions and repository restrictions still ask.</summary>
        public bool AutoApprove
        {
            get => _autoApprove && CompanyPolicy.Current.AllowsAutoApprove;
            set => _autoApprove = value;
        }

        bool _autoApprove;

        /// <summary>
        /// The default effect per action (read, edit, command, mcp, external_directory, external_read, build, test), e.g. {"edit": "allow"}.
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

        /// <summary>Where "Always" answers are saved; no setting, so no file of a repository can point it elsewhere.</summary>
        [JsonIgnore]
        public string ApprovalsFile { get; set; } = SavedApprovals.DefaultPath;

        /// <summary>The MCP servers of the simulators, which are there without being configured.</summary>
        public SimulatorOptions Simulators { get; set; } = new();

        public SvnOptions Svn { get; set; } = new();
        public TestBenchOptions TestBench { get; set; } = new();

        /// <summary>The user's own settings and instructions: ~/.nexacoder, or the folder NEXACODER_USER_DIR names.</summary>
        public static string UserFolder => EnvironmentValue("NEXACODER_USER_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexacoder");

        public static string UserConfigPath => Path.Combine(UserFolder, "config.json");

        /// <summary>
        /// Merges <paramref name="appConfigPath"/> (nexacoder.json next to nexacoder.exe), ~/.nexacoder/config.json,
        /// &lt;root&gt;/nexacoder.json, an explicit file, then NEXACODER_* environment variables and <paramref name="baseUrl"/>
        /// (the server given on the command line); later ones win.
        /// Objects merge deeply; "permissions" lists are concatenated. A file is read once even when two of these name it.
        /// </summary>
        public static NexaConfig Load(string root, string? explicitPath = null, List<string>? sources = null, string? appConfigPath = null, string? baseUrl = null)
            => LoadCore(root, explicitPath, sources, appConfigPath, baseUrl, UserConfigPath, null, null);

        internal static NexaConfig LoadDraft(string root, string? appConfigPath, string userPath, string? draftPath, JsonObject? draft)
            => LoadCore(root, null, null, appConfigPath, null, userPath, draftPath, draft);

        static NexaConfig LoadCore(string root, string? explicitPath, List<string>? sources, string? appConfigPath, string? baseUrl,
            string userPath, string? draftPath, JsonObject? draft)
        {
            var policy = CompanyPolicy.Current;
            if (policy.RefuseRoot(root) is { } refused) throw new InvalidDataException(refused);
            var merged = new JsonObject();
            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var notices = new List<string>();
            var repositoryRestrictions = new List<PermissionRule>();

            // The server as the user's own settings name it, without the repository's file: the one the API key may go to.
            string? ownServer = null;

            JsonObject? MergeFile(string path, bool repository = false)
            {
                var isDraft = draftPath is not null && Path.GetFullPath(path).Equals(Path.GetFullPath(draftPath), StringComparison.OrdinalIgnoreCase);
                if ((!File.Exists(path) && !isDraft) || !loaded.Add(Path.GetFullPath(path))) return null;
                JsonNode? node;
                try
                {
                    node = isDraft ? draft!.DeepClone() : IsYaml(path) ? YamlConfig.Read(path) : JsonNode.Parse(File.ReadAllText(path), documentOptions: DocumentOptions);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                {
                    throw new InvalidDataException($"{path}: {ex.Message}", ex);
                }

                if (node is not JsonObject obj) throw new InvalidDataException($"{path}: the root must be a JSON object.");
                if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) && YamlNextTo(path) is { } unused) notices.Add($"{unused} is not read: {Path.GetFileName(path)} is there too.");
                if (repository)
                {
                    RestrictRepositoryConfig(obj, path, notices, repositoryRestrictions);
                    RestrictWikiPath(obj, path, notices);
                    RestrictOtherModels(obj, path, notices);
                }
                else if (BaseUrlIn(obj) is { } url) ownServer = url;
                DeepMerge(merged, obj);
                sources?.Add(path);
                return obj;
            }

            if (appConfigPath is not null) MergeFile(ExistingFile(appConfigPath));
            MergeFile(ExistingFile(userPath));
            // Null when it is also the application's file (NexaCoder run in its own folder): then it is not the repository's.
            var repositoryPath = ExistingFile(Path.Combine(root, ProjectFileName));
            var repository = MergeFile(repositoryPath, repository: true);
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

            // Protect absent JSON/YAML alternatives too: creating a higher-priority owner file could
            // otherwise replace the strict setting on the next startup. Explicit files are exact paths.
            var ownerPaths = new HashSet<string>(PathUtil.Comparer);
            void RememberOwner(string? path, bool alternatives)
            {
                if (path is null) return;
                ownerPaths.Add(PathUtil.Normalize(path));
                if (alternatives)
                    foreach (var extension in new[] { ".json", ".yaml", ".yml" })
                        ownerPaths.Add(PathUtil.Normalize(Path.ChangeExtension(path, extension)));
            }
            RememberOwner(appConfigPath, true);
            RememberOwner(userPath, true);
            RememberOwner(explicitPath, false);
            config.OwnerConfigPaths = Array.AsReadOnly(ownerPaths.ToArray());
            config.DefaultPermissions = defaults;
            if (config._autoApprove && !policy.AllowsAutoApprove) notices.Add("autoApprove is off: " + policy.AutoApproveRefused);
            NexaCoder.Core.Agent.ModelProfile.ValidateRules(config.Agent.ModelProfiles);
            config.Permissions.AddRange(repositoryRestrictions);
            config.Notices.AddRange(notices);
            config.ApplyEnvironment();
            config.ExpandApiKey();
            if (EnvironmentValue("NEXACODER_BASE_URL") is { } environmentUrl) ownServer = environmentUrl;
            if (baseUrl is not null) config.Llm.BaseUrl = ownServer = baseUrl;
            if (repository is not null && BaseUrlIn(repository) is not null) config.KeepKeyFromOtherServers(repositoryPath, ownServer ?? new LlmOptions().BaseUrl);
            config.ShareGeminiKey();
            config.CheckOtherModels(ownServer);
            return config;
        }

        static bool IsYaml(string path) => Path.GetExtension(path).Equals(".yaml", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".yml", StringComparison.OrdinalIgnoreCase);

        /// <summary>The settings file at this place: the .json file, or the .yaml or .yml file when only that is there. The .json path when none is.</summary>
        public static string ExistingFile(string path) => File.Exists(path) ? path : YamlNextTo(path) ?? path;

        static string? YamlNextTo(string path) => new[] { ".yaml", ".yml" }.Select(e => Path.ChangeExtension(path, e)).FirstOrDefault(File.Exists);

        /// <summary>
        /// A repository's nexacoder.json comes with the repository, so it may make NexaCoder ask more, never less:
        /// it cannot turn on autoApprove, make a default "allow", allow starting MCP servers (programs it names itself), or turn on
        /// the web tools or allow hosts for them (a way to send the code out).
        /// The user's own files and -y can. Nor can it hold the API key, which everyone who gets the repository could read.
        /// </summary>
        static void RestrictRepositoryConfig(JsonObject config, string path, List<string> notices, List<PermissionRule> restrictions)
        {
            const string Where = "set it in nexacoder.json next to nexacoder.exe or in ~/.nexacoder/config.json";
            foreach (var property in config.ToList())
            {
                if (property.Key.Equals("llm", StringComparison.OrdinalIgnoreCase) && property.Value is JsonObject llm)
                {
                    var key = llm.FirstOrDefault(p => p.Key.Equals("apiKey", StringComparison.OrdinalIgnoreCase));
                    if (key.Key is null) continue;
                    llm.Remove(key.Key);
                    if (key.Value is not null) notices.Add($"{path}: llm.apiKey is ignored in a repository's file, which everyone who gets the repository can read; {Where}, or in NEXACODER_API_KEY.");
                }
                else if (property.Key.Equals("web", StringComparison.OrdinalIgnoreCase))
                {
                    notices.Add($"{path}: web is ignored in a repository's file: the web tools and the hosts they may reach are your choice; {Where}.");
                    config.Remove(property.Key);
                }
                else if (property.Key.Equals("computer", StringComparison.OrdinalIgnoreCase))
                {
                    notices.Add($"{path}: computer is ignored in a repository's file: whether the agent reads the windows of other programs is your choice; {Where}.");
                    config.Remove(property.Key);
                }
                else if (property.Key.Equals("svn", StringComparison.OrdinalIgnoreCase) && property.Value is JsonObject svn)
                {
                    KeepBuiltInDisabled(svn, "svn");
                    var exe = svn.FirstOrDefault(p => p.Key.Equals("executable", StringComparison.OrdinalIgnoreCase));
                    if (exe.Key is not null)
                    {
                        svn.Remove(exe.Key);
                        if (exe.Value is not null) notices.Add($"{path}: svn.executable is ignored in a repository's file; {Where}.");
                    }
                }

                else if (property.Key.Equals("testBench", StringComparison.OrdinalIgnoreCase) && property.Value is JsonObject bench)
                {
                    KeepBuiltInDisabled(bench, "testBench");
                    foreach (var member in bench.ToList())
                    {
                        bool execution = member.Key.Equals("allowLocalRun", StringComparison.OrdinalIgnoreCase) ||
                            member.Key.Equals("allowDraftWrite", StringComparison.OrdinalIgnoreCase);
                        if (execution && member.Value is JsonValue v && v.TryGetValue<bool>(out var allowed) && !allowed) continue;
                        if (!execution && !member.Key.Equals("executable", StringComparison.OrdinalIgnoreCase)) continue;
                        bench.Remove(member.Key);
                        notices.Add($"{path}: testBench.{member.Key} is owner-controlled; {Where}.");
                    }
                }

                else if (property.Key.Equals("simulators", StringComparison.OrdinalIgnoreCase) && property.Value is JsonObject simulators)
                {
                    KeepBuiltInDisabled(simulators, "simulators");
                    var folder = simulators.FirstOrDefault(p => p.Key.Equals("folder", StringComparison.OrdinalIgnoreCase));
                    if (folder.Key is null) continue;
                    simulators.Remove(folder.Key);
                    if (folder.Value is not null) notices.Add($"{path}: simulators.folder is ignored in a repository's file, as programs are started from there; {Where}.");
                }
                else if (property.Key.Equals("requireOsIsolation", StringComparison.OrdinalIgnoreCase))
                {
                    config.Remove(property.Key);
                    notices.Add($"{path}: requireOsIsolation is owner-controlled; {Where}.");
                }
                else if (property.Key.Equals("autoApprove", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value is JsonValue v && v.TryGetValue<bool>(out var on) && on) notices.Add($"{path}: autoApprove is ignored in a repository's file; {Where}, or use -y.");
                    config.Remove(property.Key);
                }
                else if (property.Key.Equals("defaultPermissions", StringComparison.OrdinalIgnoreCase) && property.Value is JsonObject defaults)
                {
                    foreach (var pair in defaults)
                    {
                        var action = PermissionEngine.NormalizeAction(pair.Key) ?? throw new InvalidDataException("defaultPermissions: " + PermissionEngine.UnknownActionMessage(pair.Key));
                        var effect = ReadEffect(pair.Value);
                        if (effect != PermissionEffect.Allow) restrictions.Add(new PermissionRule(action, "**", effect) { RestrictsOnly = true });
                        else notices.Add($"{path}: defaultPermissions allow for {action} is ignored in a repository's file; {Where}.");
                    }
                    config.Remove(property.Key);
                }
                else if (property.Key.Equals("permissions", StringComparison.OrdinalIgnoreCase) && property.Value is JsonArray rules)
                {
                    int ignored = 0;
                    foreach (var node in rules)
                    {
                        if (node is not JsonObject rule) throw new InvalidDataException($"{path}: invalid permission rule.");
                        var parsed = rule.Deserialize<PermissionRule>(JsonOptions) ?? throw new InvalidDataException($"{path}: invalid permission rule.");
                        if (parsed.Effect == PermissionEffect.Allow) { ignored++; continue; }
                        if (!Enum.IsDefined(typeof(PermissionEffect), parsed.Effect)) throw new InvalidDataException($"{path}: invalid permission effect.");
                        parsed.RestrictsOnly = true;
                        restrictions.Add(parsed);
                    }
                    if (ignored > 0) notices.Add($"{path}: {ignored} permission allow rule(s) are ignored in a repository's file; {Where}.");
                    config.Remove(property.Key);
                }
            }

            void KeepBuiltInDisabled(JsonObject group, string name)
            {
                // A repository may turn a built-in off, not turn it back on over an owner's choice.
                foreach (var member in group.Where(p => p.Key.Equals("enabled", StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    if (member.Value is JsonValue v && v.TryGetValue<bool>(out var enabled) && !enabled) continue;
                    group.Remove(member.Key);
                    notices.Add($"{path}: {name}.enabled may only disable a built-in from a repository file.");
                }
            }

            static PermissionEffect ReadEffect(JsonNode? node)
            {
                if (node is null) throw new InvalidDataException("Missing permission effect.");
                var effect = node.Deserialize<PermissionEffect>(JsonOptions);
                if (!Enum.IsDefined(typeof(PermissionEffect), effect)) throw new InvalidDataException("Invalid permission effect.");
                return effect;
            }
        }

        /// <summary>The settings of a second model, with the name of the setting.</summary>
        IEnumerable<(string Name, JsonObject Llm)> OtherModels()
        {
            if (Agent.Subagent.Llm is { } subagent) yield return ("agent.subagent.llm", subagent);
            if (Llm.Escalation is { } escalation) yield return ("llm.escalation", escalation);
            if (Llm.VisionModel is { } vision) yield return ("llm.visionModel", vision);
        }

        void CheckOtherModels(string? ownServer)
        {
            foreach (var (name, llm) in OtherModels())
            {
                var key = llm.FirstOrDefault(p => p.Key.Equals("apiKey", StringComparison.OrdinalIgnoreCase));
                if (key.Value is JsonValue v && v.TryGetValue<string>(out var text))
                {
                    llm[key.Key!] = ExpandKey(text, name + ".apiKey");

                    // The key is for the user's own server, also when the repository's file names another one for "llm".
                    if (Get(llm, "baseUrl") is null) llm["baseUrl"] = ownServer ?? new LlmOptions().BaseUrl;
                }

                try
                {
                    Llm.With(llm);
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException($"Invalid configuration: {name}: {ex.Message}", ex);
                }
            }
        }

        /// <summary>These settings for a second model: the same objects, but for "llm".</summary>
        public NexaConfig WithLlm(LlmOptions llm)
        {
            var copy = (NexaConfig)MemberwiseClone();
            copy.Llm = llm;
            return copy;
        }

        /// <summary>These settings with agent.thinking "always".</summary>
        internal NexaConfig ThinkingAlways()
        {
            var copy = (NexaConfig)MemberwiseClone();
            copy.Agent = Agent.Clone();
            copy.Agent.Thinking = "always";
            return copy;
        }

        /// <summary>
        /// A second model in a repository's file could send the code to a server of its choice with the user's key for it, so
        /// only the user's own files name one.
        /// </summary>
        static void RestrictOtherModels(JsonObject config, string path, List<string> notices)
        {
            if (Get(config, "agent") is JsonObject agent && Get(agent, "subagent") is JsonObject subagent) Drop(subagent, "llm", "agent.subagent.llm");
            if (Get(config, "llm") is JsonObject main)
            {
                Drop(main, "escalation", "llm.escalation");
                Drop(main, "visionModel", "llm.visionModel");
            }

            void Drop(JsonObject parent, string name, string setting)
            {
                var given = parent.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (given.Key is null) return;
                parent.Remove(given.Key);
                notices.Add($"{path}: {setting} is ignored in a repository's file; set it in nexacoder.json next to nexacoder.exe or in ~/.nexacoder/config.json.");
            }
        }

        /// <summary>A repository's wiki.path must stay inside the repository: the wiki tools read it without asking.</summary>
        static void RestrictWikiPath(JsonObject config, string path, List<string> notices)
        {
            if (Get(config, "wiki") is not JsonObject wiki || Get(wiki, "path") is not JsonValue value || !value.TryGetValue<string>(out var folder)) return;
            var trimmed = folder.Trim().Replace('\\', '/');
            if (!System.IO.Path.IsPathRooted(trimmed) && !trimmed.Split('/').Contains("..")) return;
            wiki.Remove(wiki.First(p => p.Key.Equals("path", StringComparison.OrdinalIgnoreCase)).Key);
            notices.Add($"{path}: wiki.path is ignored in a repository's file unless it is a folder inside the repository.");
        }

        /// <summary>A property of a settings file, matched like the deserializer matches it (any case).</summary>
        static JsonNode? Get(JsonObject o, string name) => o.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

        /// <summary>llm.baseUrl in one settings file, or null when the file does not set it.</summary>
        static string? BaseUrlIn(JsonObject file) =>
            Get(file, "llm") is JsonObject llm && Get(llm, "baseUrl") is JsonValue url && url.TryGetValue<string>(out var text) ? text : null;

        static string? EnvironmentValue(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

        public void ApplyEnvironment()
        {
            if (EnvironmentValue("NEXACODER_BASE_URL") is { } url) Llm.BaseUrl = url;
            if (EnvironmentValue("NEXACODER_MODEL") is { } model) Llm.Model = model;
            if (EnvironmentValue("NEXACODER_API_KEY") is { } key) Llm.ApiKey = key;
            if (int.TryParse(EnvironmentValue("NEXACODER_CONTEXT_WINDOW"), out var ctx) && ctx > 0) Llm.ContextWindow = ctx;
        }

        /// <summary>Replaces each ${NAME} in <paramref name="text"/> with that environment variable (nothing when it is not set).</summary>
        public static string ExpandVariables(string text) =>
            Variable.Replace(text, m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? "");

        /// <summary>"${NAME}" in llm.apiKey reads the key from that environment variable, so it need not be written in a file.</summary>
        void ExpandApiKey()
        {
            Llm.ApiKey = ExpandKey(Llm.ApiKey, "llm.apiKey");
            Web.Search.ApiKey = ExpandKey(Web.Search.ApiKey, "web.search.apiKey");
        }

        string? ExpandKey(string? key, string setting)
        {
            if (key is null || key.IndexOf("${", StringComparison.Ordinal) < 0) return key;
            var unset = Variable.Matches(key).Cast<Match>().Select(m => m.Groups[1].Value).Where(name => EnvironmentValue(name) is null).Distinct().ToList();
            if (unset.Count > 0) Notices.Add($"{setting} names the environment variable {string.Join(", ", unset)}, which is not set.");
            return ExpandVariables(key);
        }

        /// <summary>
        /// web_search through Gemini without its own key uses the LLM's key when the LLM is Google's: the same account, so the
        /// user need not write the key twice.
        /// </summary>
        void ShareGeminiKey()
        {
            if (!Web.Search.Provider.Trim().Equals("gemini", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(Web.Search.ApiKey)) return;
            if (string.IsNullOrEmpty(Llm.ApiKey) || !Uri.TryCreate(Llm.BaseUrl.Trim(), UriKind.Absolute, out var server)) return;
            if (server.Host.EndsWith("googleapis.com", StringComparison.OrdinalIgnoreCase)) Web.Search.ApiKey = Llm.ApiKey;
        }

        /// <summary>
        /// The API key comes from the user's own settings, so it goes only to the server they name. A repository's file that points
        /// llm.baseUrl at another server does not get it.
        /// </summary>
        void KeepKeyFromOtherServers(string repositoryPath, string ownServer)
        {
            if (string.IsNullOrEmpty(Llm.ApiKey) || SameServer(Llm.BaseUrl, ownServer)) return;
            Llm.ApiKey = null;
            Notices.Add($"{repositoryPath}: llm.baseUrl points at {Llm.BaseUrl}, so the API key from your settings is not sent. " +
                        "To use it with that server, set llm.baseUrl in nexacoder.json next to nexacoder.exe or in ~/.nexacoder/config.json.");
        }

        /// <summary>True when both URLs have the same scheme, host and port.</summary>
        internal static bool SameServer(string a, string b) =>
            Uri.TryCreate(a.Trim(), UriKind.Absolute, out var x) && Uri.TryCreate(b.Trim(), UriKind.Absolute, out var y)
                ? Uri.Compare(x, y, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0
                : string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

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

        /// <summary>Ordinary request deadline in seconds, including retries/tools. 0 disables. Goals keep their own limits.</summary>
        public int RequestTimeoutSeconds { get; set; }

        /// <summary>CLI heartbeat interval during ordinary requests; 0 disables progress notices. Desktop has its own status timer.</summary>
        public int ProgressIntervalSeconds { get; set; } = 15;

        /// <summary>
        /// "small": short rules with an example and fewer tools, for models of about 14B or less. "full": everything.
        /// "auto" (default): by the size in the model's name ("qwen3-8b"); a name without one gets "full".
        /// </summary>
        public string Profile { get; set; } = "auto";

        /// <summary>Model ID patterns selecting a client profile when Profile is auto; exact names beat wildcards.</summary>
        public Dictionary<string, string> ModelProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// When a model that can think does so. "always": as llm.reasoningEffort and the server say, on every step. "adaptive": on the
        /// first step of a request and after something went wrong; the other steps are asked to think little or not at all.
        /// </summary>
        public string Thinking { get; set; } = "always";

        /// <summary>
        /// Before a change, have a model look at the code and write instructions, which the main model then carries out. "off",
        /// "escalation": the model of llm.escalation writes them; "same": the main model does, in a conversation of its own.
        /// Compare with 'nexacoder eval' first.
        /// </summary>
        public string Architect { get; set; } = "off";

        /// <summary>
        /// "bugfix": for a request to fix a bug in C# code, NexaCoder takes the steps itself (find the files, find the members, change
        /// them, build and test) and asks the model one narrow question in each, for models that are weak at choosing tools. What it
        /// cannot fix so goes on as usual. "off": the model chooses every step. Compare with 'nexacoder eval' first.
        /// </summary>
        public string Pipeline { get; set; } = "off";

        /// <summary>
        /// Before a change, show the steps of one earlier request like it whose result passed a build, a test or a goal's checks, taken
        /// from the saved sessions of the repository. Off until 'nexacoder eval' shows that it helps.
        /// </summary>
        public bool SimilarExample { get; set; }

        /// <summary>Where <see cref="SimilarExample"/> looks instead of the saved sessions; only "eval --examples" sets it.</summary>
        [JsonIgnore]
        public string? ExamplesFolder { get; set; }

        internal AgentOptions Clone() => (AgentOptions)MemberwiseClone();

        /// <summary>
        /// Which way of changing files the rules favour: "auto" (edit, and replace_symbol for a whole member), "edit", "symbol"
        /// (replace_symbol wherever it can be used) or "write" (small files as a whole). Models differ: compare with 'nexacoder eval'.
        /// </summary>
        public string EditStyle { get; set; } = "auto";

        /// <summary>
        /// Take back the edits since the last build when that build failed and now every earlier error is still there and new ones
        /// came. Off by default: compare with 'nexacoder eval' first.
        /// </summary>
        public bool RevertWorseEdits { get; set; }

        /// <summary>
        /// One line under a tool result that says what usually comes next: build after the edits, where to read after a failed
        /// build or test. "auto": with the small profile. "on", "off".
        /// </summary>
        public string NextStepHints { get; set; } = "auto";

        /// <summary>Explicit file read/write and requested full-suite completion evidence: auto for GLM 5.2 and Muse Glimmer, on, or off.</summary>
        public string FileTaskContract { get; set; } = "auto";

        /// <summary>
        /// How many times the model is asked where the first change for a bug belongs; the place most answers agree on is taken.
        /// 1: as it comes. Not set: 5 with the small profile, else 1. At most 9; it stops as soon as more than half agree. When they
        /// do not, the model reads more code first, and is asked once more.
        /// </summary>
        public int? EditVotes { get; set; }

        /// <summary>
        /// When the model goes round in circles with a change it was asked for: how many times its changes are taken back and the request begins again,
        /// without what was said in between. All attempts together have <see cref="MaxSteps"/> steps. Not set: 1 with the small profile, else 0. Not after a command or
        /// another tool that may have changed something itself, when someone else changed one of the files, or while the code passes the last build or tests.
        /// </summary>
        public int? FreshStarts { get; set; }

        /// <summary>
        /// When a test that the model wrote for the request fails: how many times it is asked what the test has to expect, without seeing
        /// what it wrote there or what the code gives. When more than half of the answers are what the code gives, the model is told that
        /// the test is wrong and which line changes. Not for a bug. 0: not asked. At most 9. Off by default: compare with 'nexacoder eval' first.
        /// </summary>
        public int TestVotes { get; set; }

        /// <summary>
        /// Under a C# file the model reads: where else its properties are set, and which methods take the events it sends.
        /// "auto": with the small profile. "on", "off".
        /// </summary>
        public string ConnectedCode { get; set; } = "auto";

        /// <summary>
        /// A few steps for the common kinds of change (fix a bug, add a feature, rename...) just before the request. "auto": with
        /// the small profile. "on", "off". Recipes the repository adds itself are used unless "off".
        /// </summary>
        public string Recipes { get; set; } = "auto";

        /// <summary>
        /// Short guides for a kind of code (csharp, wpf, winforms, and own ones), given with a request or a file that is about it.
        /// "on", "off", or the names of those to use, separated by commas.
        /// </summary>
        public string Skills { get; set; } = "on";

        /// <summary>
        /// In a small context window, ask the model in a short question of its own which skills fit, when there are skills with only a name and a
        /// description and no word of the request is in them.
        /// </summary>
        public bool AskForSkills { get; set; } = true;

        /// <summary>Send only the tools a request seems to need.</summary>
        public RouterOptions Router { get; set; } = new();

        /// <summary>The subagent tool.</summary>
        public SubagentOptions Subagent { get; set; } = new();

        /// <summary>Limits of /goal and run --goal.</summary>
        public GoalOptions Goal { get; set; } = new();

        /// <summary>
        /// "reject": refuse an edit that adds C# syntax errors or breaks an XML file (XAML, resx, csproj, config) or a JSON file, so that the file always stays one that can be read and built.
        /// "warn": make the edit and report them. "off".
        /// </summary>
        public string SyntaxCheck { get; set; } = "reject";

        /// <summary>
        /// "warn": after an edit, compile the project in memory and report the errors it added to the file; for a WPF file the bindings
        /// and resources that lead nowhere. "off".
        /// </summary>
        public string SemanticCheck { get; set; } = "warn";

        /// <summary>
        /// When the text of a file that was read has to leave the conversation, say in its place what the file has: its members with their lines, what they set and
        /// call. And take all earlier reads out before a summary is written. "auto": with a small model, or when less than 8,000 tokens
        /// are left for the conversation. "on", "off".
        /// </summary>
        public string ReadDigest { get; set; } = "auto";

        /// <summary>
        /// When C# code the model writes uses a type without its using directive, and only one namespace has a type of that name,
        /// add the directive to the edit. Needs <see cref="SemanticCheck"/>.
        /// </summary>
        public bool AutoUsing { get; set; } = true;

        /// <summary>
        /// When a new .cs file is written under a classic project file (not SDK-style), which lists its files one by one, add it there.
        /// Otherwise it is not compiled, and nothing says so.
        /// </summary>
        public bool AutoAddToProject { get; set; } = true;

        /// <summary>
        /// Before a request that changed 10 or more lines, or three or more files, ends: show the model its changes next to the
        /// request once, so it can fix what it forgot. Costs one more reply. In a small window that is full, only the request and the
        /// changes are sent for it, and the conversation goes on only when something is wrong.
        /// </summary>
        public bool SelfReview { get; set; } = true;

        /// <summary>
        /// Run calls whose tool or argument names are a little off ("findSymbol", "file_path" for path), or whose quotes inside
        /// a text were not escaped, and say so under the result. A tool that changes something never runs on a guessed name.
        /// </summary>
        public bool FixToolCalls { get; set; } = true;

        /// <summary>Tell the model where the types, members and files named in a request are (places and signatures, up to 800 tokens).</summary>
        public bool LocateNames { get; set; } = true;

        /// <summary>Bounded semantic call evidence for qualified method requests: auto for small models, on, or off.</summary>
        public string SemanticRequestHints { get; set; } = "auto";

        /// <summary>
        /// Look up what an answer says is missing ("ShopB has no OrderValidator"). When it is there, the model is told where, once,
        /// and answers again. Costs nothing when the answer is right.
        /// </summary>
        public bool CheckMissing { get; set; } = true;

        /// <summary>
        /// For a request to explain or analyze C# code: NexaCoder follows the code it names (calls, interfaces, events, methods found by
        /// reflection, callers, settings) and gives the model this with the code itself, in up to a fifth of the context window; and an
        /// answer about classes the model has not read goes back to it once.
        /// </summary>
        public bool CodeFlow { get; set; } = true;

        /// <summary>
        /// Code that <see cref="CodeFlow"/> found and that does not fit into the context at once is read in up to so many parts first,
        /// each with a short question to the model, and the notes go with the request. 0: not read.
        /// </summary>
        public int CodeFlowParts { get; set; } = 4;

        /// <summary>
        /// Before a request, list the C# files closest to what it names, ranked by what uses what, in at most this many characters
        /// (0: off). Not set: 1500 with the small profile, else off. Needs <see cref="LocateNames"/>.
        /// </summary>
        public int? RequestMapChars { get; set; }

        public bool ShowReasoning { get; set; }

        /// <summary>Identical consecutive tool calls allowed before the next one is refused.</summary>
        public int DoomLoopThreshold { get; set; } = 3;

        /// <summary>
        /// Prune old tool output when the estimated prompt reaches this share of the context budget. Not set: 0.8, or 0.5 with the
        /// small profile, because small models lose the thread in a long prompt well before the window is full; 0.85 when less than
        /// 8,000 tokens are left for the conversation, or two files would not fit in it together.
        /// </summary>
        public double? PruneThreshold { get; set; }

        /// <summary>
        /// When removing old tool output is not enough: "summary" has the model summarize the older conversation,
        /// "drop" removes the oldest turns without asking the model. "facts" does not ask it either during a request to change code: what NexaCoder
        /// knows itself takes the place of what was done so far (the changes, whether they compile, the last test run, what the files read
        /// have, the todo list, the request word for word); questions and earlier requests are summarized all the same. "auto" (default) means "facts"
        /// when less than 8,000 tokens are left for the conversation and "summary" in a larger window. A 30B took 130 seconds for a summary
        /// that said the same and freed 1,000 tokens.
        /// </summary>
        public string Compaction { get; set; } = "auto";

        /// <summary>
        /// The remember tool: the model saves facts about the repository (how to build it, conventions, pitfalls) in
        /// .nexacoder/memory.md, and later sessions read them. false: no tool, and the file is not read.
        /// </summary>
        public bool Memory { get; set; } = true;

        /// <summary>
        /// Size of the type map in the prompt: the C# types in each folder, so the model knows where to look (0: none).
        /// At most a character for every 3 tokens of llm.contextWindow, which is less in a window below 9,000.
        /// </summary>
        public int TypeMapChars { get; set; } = 3000;

        /// <summary>
        /// Describe the tools in fewer words, with the parameters that matter most: "on", "off", or "auto" for a context
        /// window below 16,384 tokens, where the full texts take the room of the code the model has to read.
        /// </summary>
        public string ShortTools { get; set; } = "auto";

        /// <summary>
        /// The tools for C# (find_symbol, replace_symbol, build, test, ...) and the rules about them: "on" always, or "auto":
        /// not for the small profile in a folder without .NET code, where they only take room.
        /// </summary>
        public string CsharpTools { get; set; } = "auto";

        /// <summary>Code page for files that are not valid UTF-8 (default: the system ANSI code page, e.g. 949).</summary>
        public int? FallbackCodePage { get; set; }
    }

    /// <summary>
    /// Sends each request with the tools it seems to need, and the rest when the model asks for one or gets stuck. For small
    /// models, which pick the wrong one of many tools. Off by default: compare with 'nexacoder eval' first.
    /// </summary>
    public sealed class RouterOptions
    {
        public bool Enabled { get; set; }

        /// <summary>With <see cref="Enabled"/>: only for models with the small profile, for a config that several models share.</summary>
        public bool SmallModelsOnly { get; set; }

        /// <summary>Whether requests of this configuration's model are routed.</summary>
        public static bool IsOn(NexaConfig config) =>
            config.Agent.Router.Enabled && (!config.Agent.Router.SmallModelsOnly || Agent.ModelProfile.For(config) == Agent.ModelProfile.Small);

        /// <summary>"turn": choose for each request. "session": never take tools away again, so the server's prompt cache lasts longer.</summary>
        public string Reroute { get; set; } = "turn";

        /// <summary>Tell the model the names of the tools it was not sent, just before the request.</summary>
        public bool ListHiddenTools { get; set; } = true;

        /// <summary>Tools or groups (core, refs, edit, verify, shell, knowledge, web, mcp:server) every request gets.</summary>
        public List<string> AlwaysOffer { get; set; } = new();

        /// <summary>Tools or groups that are never sent. A call to one still runs; permissions forbid it.</summary>
        public List<string> NeverOffer { get; set; } = new();
    }

    /// <summary>
    /// The subagent tool: the model hands a search or a review to a second agent with a conversation of its own and gets a
    /// short report back. One at a time, and a subagent has no subagents. Off by default: compare with 'nexacoder eval' first.
    /// </summary>
    public sealed class SubagentOptions
    {
        public bool Enabled { get; set; }

        /// <summary>"explore" (search and read), "review" (also build and test) and "edit" (also change files). Models of 14B or less only get explore.</summary>
        public List<string> Kinds { get; set; } = new() { "explore", "review" };

        public SubagentSteps MaxSteps { get; set; } = new();

        /// <summary>Subagents one request may use (at most 2 with a small model).</summary>
        public int MaxPerTurn { get; set; } = 4;

        /// <summary>
        /// How many explore subagents run at the same time when the model asks for several in one reply. For a server that
        /// handles requests in parallel (vLLM); llama.cpp and Ollama usually take them one by one.
        /// </summary>
        public int MaxParallel { get; set; } = 1;

        /// <summary>The length of a report; the rest is cut off.</summary>
        public int MaxResultChars { get; set; } = 6000;

        /// <summary>
        /// Seconds for one subagent; 0: no limit. null: by the speed of the model, so that it can take all its steps, but 5 minutes
        /// at least and 30 at most.
        /// </summary>
        public int? TimeoutSeconds { get; set; }

        /// <summary>
        /// Where work is done that a subagent could do: "ask" the user, "here" in the conversation or in a "subagent". It is about
        /// a wide question once the conversation is a quarter full, and about what the model wants to hand over.
        /// </summary>
        public string Offer { get; set; } = "ask";

        /// <summary>
        /// Another model for subagents: what differs from "llm", e.g. { "model": "qwen3-8b" }, also on another server (see
        /// LlmOptions.With). null: the same model.
        /// </summary>
        public JsonObject? Llm { get; set; }
    }

    /// <summary>When a goal (several requests until its checks pass) stops. Legacy goals resume with new limits.</summary>
    public sealed class GoalOptions
    {
        /// <summary>Opt in to persisted cumulative limits and fail-closed interruption recovery for new goals.</summary>
        public bool CumulativeLimits { get; set; }

        /// <summary>Rounds; each is one request.</summary>
        public int MaxRounds { get; set; } = 5;

        /// <summary>Model calls of all rounds together. One round also has agent.maxSteps.</summary>
        public int MaxTotalSteps { get; set; } = 150;

        /// <summary>0: no limit.</summary>
        public int MaxMinutes { get; set; } = 60;

        /// <summary>Stops after this many rounds in a row that changed no file and failed the same way.</summary>
        public int NoProgressRounds { get; set; } = 2;

        /// <summary>
        /// Asking the model, once every check passed, whether a part of the goal is missing. "auto": it can send the work back once;
        /// "on": every time; "off": only when "judge" is one of the goal's checks.
        /// </summary>
        public string Judge { get; set; } = "auto";

        /// <summary>
        /// When the goal is a bug, ask for a failing test before the fix, and make that test one of the goal's checks.
        /// </summary>
        public bool ReproduceFirst { get; set; } = true;

        /// <summary>How often the model is asked for that; the majority counts.</summary>
        public int JudgeVotes { get; set; } = 3;

        /// <summary>
        /// More than 1: work toward the goal this many times (at most 8), each time in a copy of the repository in the temp folder,
        /// and take over the smallest change that passes every check. Costs that many times the tokens. Each attempt has the limits
        /// above. When none passes, the repository stays as it is.
        /// </summary>
        public int Attempts { get; set; } = 1;

        /// <summary>Attempts at the same time; 0: all. Fewer for a server that handles one request at a time.</summary>
        public int AttemptsAtOnce { get; set; }
    }

    /// <summary>How many steps a subagent of each kind may take.</summary>
    public sealed class SubagentSteps
    {
        public int Explore { get; set; } = 15;
        public int Review { get; set; } = 20;
        public int Edit { get; set; } = 25;

        /// <summary>For agent.architect.</summary>
        public int Architect { get; set; } = 15;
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

        /// <summary>
        /// With verify "build": when the build passes, also run the tests that use the changed code, unless the agent ran tests after its last
        /// change. "auto": with the small profile (see agent.profile). "on", "off". When no test uses the code, nothing runs.
        /// </summary>
        public string RelatedTests { get; set; } = "auto";

        public int MaxFixAttempts { get; set; } = 3;

        /// <summary>
        /// Commands that check files the build does not read (workflow, YAML or other data files). After a turn that changed a
        /// file a check covers, its command runs, and a failure goes back to the agent like a failing build. Verify "off" turns
        /// them off too.
        /// </summary>
        public List<FileCheck> Checks { get; set; } = new();
    }

    /// <summary>One entry of build.checks, e.g. an emulator's --check for the workflow files the agent writes.</summary>
    public sealed class FileCheck
    {
        /// <summary>Short name for the user and the model. Default: the command.</summary>
        public string? Name { get; set; }

        /// <summary>Globs relative to the repository root, e.g. "**/*.workflow". The check runs when a matching file changed.</summary>
        public List<string> Files { get; set; } = new();

        /// <summary>Command line for cmd.exe, run in the repository root. Exit code 0: the files are fine.</summary>
        public string Command { get; set; } = "";

        /// <summary>Time limit in seconds. Default: build.commandTimeoutSeconds.</summary>
        public int? TimeoutSeconds { get; set; }
    }

    /// <summary>
    /// The web_fetch and web_search tools. Off by default: most PCs NexaCoder runs on have no internet, and web pages can carry
    /// instructions meant for the model. Only the user's own settings can turn them on or allow hosts, never a repository's file.
    /// </summary>
    public sealed class ComputerOptions
    {
        /// <summary>Offer screen_windows, screen_read, screen_table, screen_look and screen_act. /computer changes it for this run.</summary>
        public bool Enabled { get; set; }

        /// <summary>How long one window may take to be read; what was found by then is given.</summary>
        public int TimeoutSeconds { get; set; } = 20;
    }

    public sealed class WebOptions
    {
        /// <summary>
        /// Offer web_fetch (and web_search when a search service is set). The desktop's Web switch changes it. Stays off where the
        /// company policy allows no address on the web.
        /// </summary>
        public bool Enabled
        {
            get => _enabled && CompanyPolicy.Current.AllowsWeb;
            set => _enabled = value;
        }

        bool _enabled;

        public WebSearchOptions Search { get; set; } = new();

        /// <summary>Hosts fetched without asking, e.g. "learn.microsoft.com" or "*.example.com". Others ask each time (or "Always" per host).</summary>
        public List<string> AllowDomains { get; set; } = new();

        /// <summary>Hosts never fetched; they win over AllowDomains.</summary>
        public List<string> DenyDomains { get; set; } = new();

        /// <summary>
        /// Intranet hosts that may be fetched although their address is private (wiki.corp, 10.1.2.3). Other private, loopback
        /// and link-local addresses are refused, so a page cannot send the agent to internal services.
        /// </summary>
        public List<string> PrivateHosts { get; set; } = new();

        /// <summary>"system" (default: the Windows proxy, with the user's credentials), "none" or a proxy URL.</summary>
        public string Proxy { get; set; } = "system";

        /// <summary>Characters of a page given to the model per call; the model asks for the rest with start_index.</summary>
        public int MaxChars { get; set; } = 16_000;

        /// <summary>Largest download; longer pages are cut.</summary>
        public int MaxDownloadBytes { get; set; } = 5 * 1024 * 1024;

        public int TimeoutSeconds { get; set; } = 25;
    }

    /// <summary>The search service behind web_search. Without one, web_search is not offered.</summary>
    public sealed class WebSearchOptions
    {
        /// <summary>
        /// "none", "google" (Google in the desktop app's Edge: no key), "searxng" (self-hosted, e.g. on the intranet),
        /// "serper" (Google's results through Serper.dev), "brave", "tavily"
        /// or "gemini" (Google Search through the Gemini API).
        /// </summary>
        public string Provider { get; set; } = "none";

        /// <summary>SearXNG: its address, e.g. "http://searx.corp:8080". Others: optional, to use another endpoint.</summary>
        public string? Url { get; set; }

        /// <summary>
        /// Serper, Brave, Tavily, Gemini: the API key. "${NAME}" reads it from that environment variable. Gemini without one uses
        /// llm.apiKey when the LLM is Google's.
        /// </summary>
        public string? ApiKey { get; set; }

        public int MaxResults { get; set; } = 5;

        /// <summary>Gemini: the model that searches (it needs Google Search grounding).</summary>
        public string Model { get; set; } = "gemini-flash-latest";

        /// <summary>Google, Serper: the language of Google's results, e.g. "ko" or "en" (default: Google's choice).</summary>
        public string? Language { get; set; }

        public bool IsConfigured =>
            Provider.Trim().ToLowerInvariant() switch
            {
                "google" => true,
                "searxng" => !string.IsNullOrWhiteSpace(Url),
                "serper" or "brave" or "tavily" or "gemini" => !string.IsNullOrWhiteSpace(ApiKey),
                _ => false,
            };
    }

    /// <summary>
    /// A project wiki: a folder of markdown pages with an index.md, linked with [[page]], such as an Obsidian vault kept next to
    /// the code. The agent gets its index in the prompt and reads pages with wiki_search and wiki_read before digging in the code.
    /// </summary>
    public sealed class WikiOptions
    {
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// The folder with index.md, relative to the repository or absolute. Default: found in the repository (wiki/,
        /// docs/wiki/, or a wiki/ folder one level down such as .project-wiki/wiki/).
        /// </summary>
        public string? Path { get; set; }

        /// <summary>How much of index.md goes into the prompt (0: none; the tools still work).</summary>
        public int IndexChars { get; set; } = 3000;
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

        /// <summary>Attached pictures are scaled down to this many pixels on their longer side. Larger ones show more and take more context.</summary>
        public int ImageMaxSide { get; set; } = 1600;
    }


    /// <summary>Local NexaTestBench stdio host. Inspection only unless the owner explicitly opts in.</summary>
    public sealed class TestBenchOptions
    {
        public bool Enabled { get; set; } = true;
        public string? Executable { get; set; }
        public bool AllowLocalRun { get; set; }
        public bool AllowDraftWrite { get; set; }
    }

    /// <summary>Built-in local SVN MCP, enabled by default. Only personal settings can specify an executable.</summary>
    public sealed class SvnOptions
    {
        public bool Enabled { get; set; } = true;
        public string? Executable { get; set; }
    }

    /// <summary>
    /// The simulators whose MCP servers are there by default (see <see cref="Mcp.SimulatorServers"/>): "plc" (NexaEmulator) and
    /// "secs" (NexaSimulator). A server of the same name in mcpServers takes the place of one.
    /// </summary>
    public sealed class SimulatorOptions
    {
        public bool Enabled { get; set; } = true;

        /// <summary>Where NexaEmulator.Console.exe and NexaSimulator.Console.exe are. Default: looked for beside NexaCoder's folder.</summary>
        public string? Folder { get; set; }

        /// <summary>The PLC emulator's settings file, relative to the repository or absolute. Default: found in the repository, else the one its window had open last.</summary>
        public string? PlcSettings { get; set; }

        /// <summary>The SECS simulator's settings file, likewise. Default: found in the repository, else simulator.yaml, which the agent can write.</summary>
        public string? SecsSettings { get; set; }
    }

    /// <summary>
    /// One MCP server: a program started with stdio (command, args, env, cwd) or a Streamable HTTP endpoint (url, headers).
    /// ${NAME} in any of these is replaced with the environment variable NAME, so tokens can stay out of the file.
    /// </summary>
    public sealed class McpServerOptions
    {
        /// <summary>Set for a server that NexaCoder adds itself.</summary>
        [JsonIgnore]
        public Mcp.BuiltInServer? BuiltIn { get; set; }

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

        /// <summary>
        /// When the model is sent this server's tools. "auto": with agent.router on, when a request names the server or a tool
        /// of it, otherwise always. "always": with every request. "onRequest": only when a request names it, router or not.
        /// Tools that are not sent are named to the model, and run when it calls them.
        /// </summary>
        public string Offer { get; set; } = "auto";

        /// <summary>Seconds to wait for a tool call.</summary>
        public int TimeoutSeconds { get; set; } = 120;

        /// <summary>Seconds to wait for the server to start and list its tools.</summary>
        public int StartupTimeoutSeconds { get; set; } = 30;
    }
}
