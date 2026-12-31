using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexaCoder.Core.Files;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Core.Config
{
    public sealed class McpSettingsField
    {
        internal McpSettingsField(string key, string label, string value, string hint)
        { Key = key; Label = label; Value = value; Hint = hint; }
        public string Key { get; }
        public string Label { get; }
        public string Value { get; }
        public string Hint { get; }
    }

    /// <summary>Offline settings transaction. Never starts or reconfigures a live MCP manager.</summary>
    public sealed class McpSettingsEditor
    {
        readonly string _root, _user, _section, _name;
        readonly string? _app;
        readonly bool _builtIn, _project;
        readonly Dictionary<string, byte[]?> _snapshots;
        readonly JsonObject _document;
        readonly NexaConfig _initial;
        readonly List<McpSettingsField> _fields = new();

        public string TargetPath { get; }
        public string? BackupPath { get; private set; }
        public IReadOnlyList<McpSettingsField> Fields => _fields;
        public string Sources { get; }
        public bool ProjectScope => _project;
        public bool CanChooseProject => _builtIn && (_name == SimulatorServers.Plc || _name == SimulatorServers.Secs);
        public string EffectiveMode { get; }

        public static McpSettingsEditor Open(string root, string? appPath, string name, bool builtIn, bool projectScope = false)
            => Open(root, appPath, name, builtIn, projectScope, NexaConfig.UserConfigPath);

        internal static McpSettingsEditor Open(string root, string? appPath, string name, bool builtIn, bool projectScope, string userPath)
            => new(root, appPath, name, builtIn, projectScope, userPath);

        McpSettingsEditor(string root, string? appPath, string name, bool builtIn, bool projectScope, string userPath)
        {
            _root = Path.GetFullPath(root); _app = appPath; _user = userPath;
            _name = name; _builtIn = builtIn;
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("MCP name is empty.");
            var personal = NexaConfig.ExistingFile(userPath);
            var repository = NexaConfig.ExistingFile(Path.Combine(_root, NexaConfig.ProjectFileName));
            var app = appPath is null ? null : NexaConfig.ExistingFile(appPath);
            bool distinctProject = !SamePath(repository, personal) && (app is null || !SamePath(repository, app));
            _snapshots = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in new[] { personal, repository, app }.Where(p => p is not null))
            {
                foreach (var candidate in new[] { path!, Path.ChangeExtension(path!, ".json"), Path.ChangeExtension(path!, ".yaml"), Path.ChangeExtension(path!, ".yml") })
                    if (!_snapshots.ContainsKey(Path.GetFullPath(candidate)))
                        _snapshots[Path.GetFullPath(candidate)] = ReadBytes(candidate);
            }
            _initial = NexaConfig.LoadDraft(_root, _app, _user, null, null);
            _section = builtIn ? name == BuiltInMcpRegistry.Svn ? "svn" : name == BuiltInMcpRegistry.TestBench ? "testBench" : "simulators" : "mcpServers";
            if (builtIn && name != BuiltInMcpRegistry.Svn && name != BuiltInMcpRegistry.TestBench && name != SimulatorServers.Plc && name != SimulatorServers.Secs)
                throw new InvalidDataException("Unknown built-in MCP.");
            var projectDoc = distinctProject && File.Exists(repository) ? ReadDocument(repository) : new JsonObject();
            // Keep a repository-specified command in the repository trust boundary.
            _project = builtIn ? projectScope && CanChooseProject && distinctProject :
                distinctProject && Find(Find(projectDoc, _section) as JsonObject, name) is JsonObject;
            TargetPath = Path.GetFullPath(_project ? repository : personal);
            if (!PathUtil.IsSafePath(TargetPath)) throw new InvalidDataException("Settings path is not safe (link or reparse point).");
            _document = File.Exists(TargetPath) ? ReadDocument(TargetPath) : new JsonObject();
            Sources = string.Join(Environment.NewLine, new[] { app, personal, repository }.Where(p => p is not null && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase)) +
                Environment.NewLine + "Later sources override earlier ones; repository installation paths are ignored.";
            EffectiveMode = builtIn ? "Local built-in" : "Not configured";
            if (builtIn && name == BuiltInMcpRegistry.Svn)
            {
                Add("enabled", "Enable SVN", Bool(_initial.Svn.Enabled), "true or false");
                Add("executable", "SVN executable", _initial.Svn.Executable, "Absolute local svn.exe outside the project; blank = automatic discovery.");
            }

            else if (builtIn && name == BuiltInMcpRegistry.TestBench)
            {
                Add("enabled", "Enable NexaOps.Work TestBench", Bool(_initial.TestBench.Enabled), "true or false");
                Add("executable", "TestBench executable", _initial.TestBench.Executable, "Local NexaTestBench.Console.exe (NexaTestBench.Cli.exe in older packages) with NexaTestBench.Mcp.v1 beside it, outside the opened project; blank = automatic discovery.");
                Add("allowDraftWrite", "Allow validated local draft creation", Bool(_initial.TestBench.AllowDraftWrite), "Off by default. The agent still needs permission for tool calls.");
                Add("allowLocalRun", "Allow local simulator scenario runs", Bool(_initial.TestBench.AllowLocalRun), "Off by default. Loopback only; no physical equipment. Tool calls still require permission.");
            }

            else if (builtIn)
            {
                if (!_project)
                {
                    Add("enabled", "Enable PLC and SECS (shared)", Bool(_initial.Simulators.Enabled), "true or false; applies to both simulators");
                    Add("folder", "Simulator installation folder (shared)", _initial.Simulators.Folder, "Absolute local folder; blank = automatic discovery.");
                }
                Add(name == SimulatorServers.Plc ? "plcSettings" : "secsSettings", "Settings YAML", name == SimulatorServers.Plc ?
                    _initial.Simulators.PlcSettings : _initial.Simulators.SecsSettings, "Absolute or project-relative .yaml/.yml; blank = automatic discovery.");
            }
            else
            {
                if (!_initial.McpServers.TryGetValue(name, out var option)) throw new InvalidDataException("The configured MCP server no longer exists. Reload the project.");
                EffectiveMode = string.IsNullOrWhiteSpace(option.Url) ? "stdio" : "HTTP";
                Add("enabled", "Enable server", Bool(option.Enabled), "true or false");
                Add("command", "stdio command", option.Command, "Leave blank for HTTP.");
                Add("args", "stdio arguments (JSON array)", JsonSerializer.Serialize(option.Args), "Example: [\"--mcp\", \"path with spaces\"]");
                Add("cwd", "stdio working folder", option.Cwd, "Blank = project folder.");
                Add("url", "HTTP endpoint", option.Url, "Leave blank for stdio. Only one transport may be active.");
                Add("timeoutSeconds", "Tool timeout (seconds)", option.TimeoutSeconds.ToString(CultureInfo.InvariantCulture), "Positive integer.");
                Add("startupTimeoutSeconds", "Startup timeout (seconds)", option.StartupTimeoutSeconds.ToString(CultureInfo.InvariantCulture), "Positive integer.");
            }
            CheckSnapshots();
        }

        void Add(string key, string label, string? value, string hint) => _fields.Add(new McpSettingsField(key, label, value ?? "", hint));
        static string Bool(bool b) => b ? "true" : "false";
        static bool SamePath(string a, string b) => Path.GetFullPath(a).Equals(Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        static JsonNode? Find(JsonObject? obj, string key) => obj?.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
        static string Key(JsonObject obj, string key) => obj.Select(p => p.Key).FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;
        static JsonObject Object(JsonObject parent, string key)
        {
            key = Key(parent, key);
            if (parent[key] is JsonObject obj) return obj;
            if (parent[key] is not null) throw new InvalidDataException("Settings section is not an object: " + key);
            var created = new JsonObject(); parent[key] = created; return created;
        }
        static bool IsYaml(string p) => Path.GetExtension(p).Equals(".yaml", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(p).Equals(".yml", StringComparison.OrdinalIgnoreCase);
        static JsonObject ReadDocument(string p) => IsYaml(p) ? YamlConfig.Read(p) :
            JsonNode.Parse(File.ReadAllText(p), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject
                ?? throw new InvalidDataException("Settings must contain an object.");
        static byte[]? ReadBytes(string path)
        {
            if (!File.Exists(path)) return null;
            if (!PathUtil.IsSafePath(path)) throw new InvalidDataException("Settings file uses an unsafe path.");
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Settings exceed 1 MiB; use the file editor.");
            return File.ReadAllBytes(path);
        }
        void CheckSnapshots()
        {
            foreach (var pair in _snapshots)
            {
                var current = ReadBytes(pair.Key);
                if ((current is null) != (pair.Value is null) || current is not null && !current.SequenceEqual(pair.Value!))
                    throw new InvalidDataException("A settings file changed outside this window. Close and reopen the editor.");
            }
        }

        JsonNode? Value(McpSettingsField field, string text)
        {
            if (field.Key == "enabled" || field.Key == "allowLocalRun" || field.Key == "allowDraftWrite")
            {
                if (!bool.TryParse(text, out var b)) throw new InvalidDataException("Enable must be true or false.");
                return JsonValue.Create(b);
            }
            if (field.Key.EndsWith("Seconds", StringComparison.Ordinal))
            {
                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > 86400)
                    throw new InvalidDataException("Timeout must be 1–86400 seconds.");
                return JsonValue.Create(n);
            }
            if (field.Key == "args")
            {
                try
                {
                    var args = JsonNode.Parse(text) as JsonArray ?? throw new InvalidDataException("Arguments must be a JSON array of strings.");
                    if (args.Any(a => a is not JsonValue v || !v.TryGetValue<string>(out _))) throw new InvalidDataException("Arguments must be strings.");
                    return args;
                }
                catch (JsonException) { throw new InvalidDataException("Arguments must be a valid JSON array of strings."); }
            }
            text = text.Trim();
            if (text.Length == 0) return null;
            if (field.Key == "folder" || field.Key == "executable")
            {
                var volume = Path.GetPathRoot(text);
                if (volume is not { Length: 3 } || volume[1] != ':' || !PathUtil.IsSafePath(text) || text.Contains("${"))
                    throw new InvalidDataException("Use a safe absolute local path.");
                if (field.Key == "executable")
                {
                    if (_name == BuiltInMcpRegistry.TestBench)
                    {
                        if (!BuiltInMcpRegistry.IsTestBenchExecutable(text, _root))
                            throw new InvalidDataException("Select an existing NexaTestBench.Console.exe outside the opened project with NexaTestBench.Mcp.v1 beside it.");
                    }
                    else if (!Path.GetFileName(text).Equals("svn.exe", StringComparison.OrdinalIgnoreCase) ||
                        !File.Exists(text) || PathUtil.IsAtOrBelow(_root, PathUtil.Normalize(text)))
                        throw new InvalidDataException("Select an existing svn.exe outside the opened project.");
                }
                if (field.Key == "folder" && (!Directory.Exists(text) || PathUtil.IsAtOrBelow(_root, PathUtil.Normalize(text))))
                    throw new InvalidDataException("Choose an existing installation folder outside the opened project.");
            }
            if (field.Key.EndsWith("Settings", StringComparison.Ordinal) && !IsYaml(text))
                throw new InvalidDataException("Choose a .yaml or .yml settings path.");
            if (field.Key == "url" && (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo)))
                throw new InvalidDataException("Enter a valid HTTP(S) endpoint without embedded credentials.");
            return JsonValue.Create(text);
        }

        /// <summary>Validate against the same layered loader without changing any file, then replace the selected file atomically.</summary>
        public bool Save(IReadOnlyDictionary<string, string> values)
        {
            CheckSnapshots();
            var draft = (JsonObject)_document.DeepClone();
            var section = Object(draft, _section);
            var target = _builtIn ? section : Object(section, _name);
            var changed = new Dictionary<string, JsonNode?>();
            foreach (var field in _fields)
            {
                if (!values.TryGetValue(field.Key, out var text)) throw new InvalidDataException("Missing field: " + field.Label);
                if (text == field.Value) continue;
                var value = Value(field, text);
                changed[field.Key] = value;
                target[Key(target, field.Key)] = value?.DeepClone();
            }
            if (changed.Count == 0) return false;
            var next = NexaConfig.LoadDraft(_root, _app, _user, TargetPath, draft);
            JsonObject effective;
            if (_builtIn)
                effective = JsonSerializer.SerializeToNode(_name == BuiltInMcpRegistry.Svn ? (object)next.Svn : _name == BuiltInMcpRegistry.TestBench ? next.TestBench : (object)next.Simulators, NexaConfig.JsonOptions)!.AsObject();
            else
            {
                if (!next.McpServers.TryGetValue(_name, out var proposed)) throw new InvalidDataException("Server definition is missing.");
                bool hasCommand = !string.IsNullOrWhiteSpace(proposed.Command), hasUrl = !string.IsNullOrWhiteSpace(proposed.Url);
                if (hasCommand == hasUrl && proposed.Enabled) throw new InvalidDataException("Specify exactly one effective transport: stdio command or HTTP URL. Clear the other field.");
                var old = _initial.McpServers[_name];
                if (old.Headers.Count > 0 && changed.ContainsKey("url") && hasUrl &&
                    (string.IsNullOrWhiteSpace(old.Url) || !NexaConfig.SameServer(old.Url!, proposed.Url!)))
                    throw new InvalidDataException("Existing HTTP headers could contain secrets. Review the owning settings file before changing the destination.");
                if (old.Env.Count > 0 && hasCommand && (changed.ContainsKey("command") && proposed.Command != old.Command || changed.ContainsKey("cwd")))
                    throw new InvalidDataException("Existing process environment can contain secrets. Review the owning settings file before changing the program.");
                effective = JsonSerializer.SerializeToNode(proposed, NexaConfig.JsonOptions)!.AsObject();
            }
            foreach (var pair in changed)
                if (!JsonNode.DeepEquals(Find(effective, pair.Key), pair.Value))
                    throw new InvalidDataException("A higher-priority source overrides '" + pair.Key + "'. Edit that source (for simulator YAML, select Project settings).");
            // Reparse serialized content before replacing; YAML stays a YAML mapping with its unrelated values.
            var content = IsYaml(TargetPath) ? WriteYaml(draft) : draft.ToJsonString(NexaConfig.JsonOptions) + Environment.NewLine;
            if (Encoding.UTF8.GetByteCount(content) > 1024 * 1024) throw new InvalidDataException("Settings exceed 1 MiB.");
            var folder = Path.GetDirectoryName(TargetPath)!;
            if (!PathUtil.IsSafePath(TargetPath)) throw new InvalidDataException("Settings path is not safe.");
            Directory.CreateDirectory(folder);
            var temp = Path.Combine(folder, ".mcp-settings-" + Guid.NewGuid().ToString("N") + (IsYaml(TargetPath) ? ".yaml" : ".json"));
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(false));
                if (!JsonNode.DeepEquals(ReadDocument(temp), draft)) throw new InvalidDataException("Settings serialization did not round trip.");
                CheckSnapshots();
                if (!PathUtil.IsSafePath(TargetPath)) throw new InvalidDataException("Settings path is not safe.");
                if (File.Exists(TargetPath))
                {
                    // Keep the exact original, including comments, in the owner settings directory, never beside a repository file.
                    var backupFolder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_user))!, "mcp-settings-backups");
                    if (!PathUtil.IsSafePath(backupFolder)) throw new InvalidDataException("Backup folder is not safe.");
                    Directory.CreateDirectory(backupFolder);
                    var backup = Path.Combine(backupFolder, Guid.NewGuid().ToString("N") + Path.GetExtension(TargetPath));
                    using (var stream = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var original = _snapshots[TargetPath]!;
                        stream.Write(original, 0, original.Length);
                        stream.Flush(true);
                    }
                    CheckSnapshots();
                    File.Replace(temp, TargetPath, null);
                    BackupPath = backup;
                }
                else File.Move(temp, TargetPath);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return true;
        }

        // Quoted JSON scalars and flow arrays are valid YAML; mappings remain indented YAML.
        static string WriteYaml(JsonObject obj)
        {
            var result = new StringBuilder();
            void Mapping(JsonObject map, int indent)
            {
                foreach (var p in map)
                {
                    result.Append(' ', indent).Append(JsonSerializer.Serialize(p.Key)).Append(':');
                    if (p.Value is JsonObject nested && nested.Count > 0) { result.AppendLine(); Mapping(nested, indent + 2); }
                    else result.Append(' ').Append(p.Value?.ToJsonString() ?? "null").AppendLine();
                }
            }
            if (obj.Count == 0) return "{}" + Environment.NewLine;
            Mapping(obj, 0);
            return result.ToString();
        }
    }
}