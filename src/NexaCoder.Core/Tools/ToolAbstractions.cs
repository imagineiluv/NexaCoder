using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Tools
{
    public enum AgentMode
    {
        /// <summary>All tools.</summary>
        Build,

        /// <summary>Read-only tools; the agent produces a plan.</summary>
        Plan,
    }

    public interface ITool
    {
        string Name { get; }
        string Description { get; }
        JsonObject Parameters { get; }
        bool IsReadOnly { get; }

        /// <summary>Short label for the UI, e.g. "read src/A.cs:10+40".</summary>
        string Summarize(ToolArgs args);

        Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken);
    }

    /// <summary>A tool that takes long enough to show the user what it is doing.</summary>
    public interface IObservedTool : ITool
    {
        Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, IAgentObserver observer, CancellationToken cancellationToken);
    }

    /// <summary>A source of tools that may change over time; read on every request.</summary>
    public interface IToolProvider
    {
        IReadOnlyList<ITool> Tools { get; }
    }

    /// <summary>A provider with tools that only come when a request needs them, such as those of a server that is not started before.</summary>
    public interface IOnDemandToolProvider : IToolProvider
    {
        /// <param name="tell">Shown to the user: what is started, or why it could not be.</param>
        Task PrepareAsync(string request, Action<string> tell, CancellationToken cancellationToken);
    }

    /// <summary>Bounded in-memory image evidence from an authorized workbook read; never persisted in tool output.</summary>
    public sealed record WorkbookPicture(string Source, byte[] Bytes);

    /// <summary>Exact authorized text-file bytes whose source output is included in a native read batch.</summary>
    public sealed record PresentedFileRead(string Path, string Hash);

    public sealed record ToolResult(string Output, bool IsError = false)
    {
        public IReadOnlyList<WorkbookPicture>? WorkbookPictures { get; init; }

        /// <summary>Trusted client-side evidence, committed only when the entire batch result is presented.</summary>
        public IReadOnlyList<PresentedFileRead>? PresentedReads { get; init; }

        /// <summary>What a window looks like: it goes to the model after the results of the round, when the model sees pictures.</summary>
        public ChatImage? Picture { get; init; }

        public static ToolResult Ok(string output) => new(output);
        public static ToolResult Error(string message) => new("ERROR: " + message, true);
    }

    public sealed class ToolArgException : Exception
    {
        public ToolArgException(string message)
            : base(message)
        {
        }
    }

    /// <summary>Lenient argument access: local models often send numbers and booleans as strings.</summary>
    public sealed class ToolArgs
    {
        public ToolArgs(JsonObject raw) => Raw = raw;

        public JsonObject Raw { get; }

        public string? GetString(string name)
        {
            var node = Raw[name];
            return node switch
            {
                null => null,
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonValue v => v.ToJsonString(),
                _ => node.ToJsonString(),
            };
        }

        public string RequireString(string name)
        {
            var value = GetString(name);
            if (value is null || value.Length == 0) throw new ToolArgException($"Missing required parameter '{name}'.");
            return value;
        }

        public int? GetInt(string name)
        {
            var node = Raw[name];
            if (node is JsonValue v)
            {
                if (v.TryGetValue<int>(out var i)) return i;
                if (v.TryGetValue<double>(out var d)) return (int)d;
                if (v.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
            }

            return null;
        }

        public bool GetBool(string name, bool defaultValue = false)
        {
            var node = Raw[name];
            if (node is JsonValue v)
            {
                if (v.TryGetValue<bool>(out var b)) return b;
                if (v.TryGetValue<int>(out var i)) return i != 0;
                if (v.TryGetValue<string>(out var s))
                {
                    s = s.Trim();
                    if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1") return true;
                    if (s.Equals("false", StringComparison.OrdinalIgnoreCase) || s == "0") return false;
                }
            }

            return defaultValue;
        }
    }

    /// <summary>Small JSON-schema builders for tool parameters.</summary>
    public static class Schema
    {
        public static JsonObject Object(params (string Name, JsonObject Schema, bool Required)[] properties)
        {
            var props = new JsonObject();
            var required = new JsonArray();
            foreach (var (name, schema, isRequired) in properties)
            {
                props[name] = schema;
                if (isRequired) required.Add(name);
            }

            return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required };
        }

        public static JsonObject String(string description) => new() { ["type"] = "string", ["description"] = description };
        public static JsonObject Integer(string description) => new() { ["type"] = "integer", ["description"] = description };
        public static JsonObject Boolean(string description) => new() { ["type"] = "boolean", ["description"] = description };

        public static JsonObject Enum(string description, params string[] values)
        {
            var array = new JsonArray();
            foreach (var v in values) array.Add(v);
            return new JsonObject { ["type"] = "string", ["enum"] = array, ["description"] = description };
        }

        public static IReadOnlyList<string> Required(JsonObject schema) =>
            schema["required"] is JsonArray a ? a.Select(n => n?.ToString() ?? "").Where(s => s.Length > 0).ToList() : new List<string>();
    }

    /// <param name="Before">Empty for a new file.</param>
    /// <param name="Breaks">The code would not compile any more.</param>
    public sealed record ChangePreview(string Path, string Before, string After, bool Breaks = false)
    {
        /// <summary>Project/semantic evidence is unavailable; this is not a verified nonbreaking preview.</summary>
        public bool VerificationIncomplete { get; init; }
        /// <summary>Loose-source previews may vote on changed text locations only, never on compilation success.</summary>
        public bool LocationOnlyVote { get; init; }
    }

    /// <summary>Everything a tool needs: repository root, limits, permissions and file state.</summary>
    public sealed class ToolContext
    {
        // Set all of these with an object initializer.
        public string Root { get; init; } = "";
        public NexaConfig Config { get; init; } = null!;
        public PermissionEngine Permissions { get; init; } = null!;
        public FileTracker Tracker { get; init; } = null!;
        public BackupStore Backups { get; init; } = null!;
        public FileWalker Walker { get; init; } = null!;

        /// <summary>When the repository was last built or tested, for the automatic check after a turn.</summary>
        public VerificationState Verification { get; init; } = new();

        /// <summary>What went wrong or was repaired so far; the eval report lists it.</summary>
        public AgentStats Stats { get; init; } = new();

        /// <summary>Folders outside <see cref="Root"/> that the user opened too or the requests named.</summary>
        public OtherFolders Others { get; init; } = new();

        /// <summary>The request asks for tests and says that the code stays as it is, or asks for nothing else.</summary>
        internal bool CodeStays { get; set; }

        /// <summary>What the user asked for last, empty when that is not known.</summary>
        public string Request { get; set; } = "";

        /// <summary>What the model wrote with the calls that run now.</summary>
        public string Said { get; set; } = "";

        /// <summary>Files that an edit left with compile errors, until they are seen to compile.</summary>
        public HashSet<string> DoNotCompile { get; } = new(PathUtil.Comparer);

        readonly Dictionary<string, (string Text, int Turn)> _refused = new(PathUtil.Comparer);

        /// <summary>
        /// Keeps the text of a new file that was not created because of its syntax errors. The next call of a small model is an edit of that file nearly every time,
        /// as if it was there.
        /// </summary>
        public void KeepRefused(string path, string text) => _refused[path] = (text, Backups.CurrentTurn);

        /// <summary>The text kept for a file of this request that is still not there, or null.</summary>
        public string? Refused(string path) => _refused.TryGetValue(path, out var kept) && kept.Turn == Backups.CurrentTurn && !File.Exists(path) ? kept.Text : null;

        public ToolLimits Limits => Config.Limits;
        public string CurrentRequest { get; set; } = "";

        /// <summary>The files the request limits its changes to ("only Order.cs"); null: no limit.</summary>
        internal FileMutationScope? MutationScope { get; set; }
        public bool IsScopedTestSource(string path) => RepairEvidence.TestsOnly(CurrentRequest) && Agent.Goals.BugReproduction.IsTestFile(Display(path));

        /// <summary>Set: the edit tools only add here what they would write. Nothing is written, asked about or counted.</summary>
        public List<ChangePreview>? Previews { get; init; }

        /// <summary>Optional strict caller limit: present complete normalized before/after content or refuse edits.</summary>
        public int CompleteEditPreviewMaxChars { get; init; }

        /// <summary>
        /// Set after the final review named something in the changes: what of it is still there. An edit that changes nothing is answered with it. An 8B
        /// model that corrected one of three points sent the next code as it was, heard that nothing was left to do, and answered OK.
        /// </summary>
        public Func<CancellationToken, Task<string?>>? StillFound { get; set; }

        /// <summary>With <see cref="Previews"/>: it is only asked whether the file would change (edit.unchanged in <see cref="Stats"/>). Then nothing is compiled, and there is no preview.</summary>
        public bool OnlyCompares { get; private init; }

        public ToolContext ForPreview(List<ChangePreview> previews, bool onlyCompares = false) => new()
        {
            OnlyCompares = onlyCompares,
            Root = Root, Config = Config, Permissions = Permissions, Tracker = Tracker, Backups = Backups, Walker = Walker,
            Verification = Verification, Others = Others, Previews = previews, Request = Request, Said = Said, CurrentRequest = CurrentRequest, MutationScope = MutationScope, CompleteEditPreviewMaxChars = CompleteEditPreviewMaxChars,
        };

        /// <summary>Repository-local read batch context. Share authorization and state, but defer file-read evidence until output is shown.</summary>
        public ToolContext ForBatchRead(FileTracker tracker)
        {
            var read = new ToolContext
            {
                Root = Root, Config = Config, Permissions = Permissions, Tracker = tracker, Backups = Backups, Walker = Walker,
                Verification = Verification, Stats = Stats, Request = Request, Said = Said, CurrentRequest = CurrentRequest,
                MutationScope = MutationScope, CompleteEditPreviewMaxChars = CompleteEditPreviewMaxChars, CodeStays = CodeStays
            };
            // Batch scope is repository-local: deliberately do not inherit extra search folders.
            foreach (var path in HandedOver) read.HandOver(path);
            foreach (var item in _refused) read._refused.Add(item.Key, item.Value);
            read.DoNotCompile.UnionWith(DoNotCompile);
            return read;
        }

        readonly HashSet<string> _handedOver = new(PathUtil.Comparer);

        /// <summary>
        /// The user put this very file into the request by hand (dropped it on the window, chose it in a dialog): reading it is
        /// not asked about for being outside the repository. Changing it is, and a rule that denies the place still does.
        /// </summary>
        public void HandOver(string fullPath)
        {
            lock (_handedOver) _handedOver.Add(PathUtil.Normalize(fullPath));
        }

        internal IReadOnlyList<string> HandedOver
        {
            get
            {
                lock (_handedOver) return _handedOver.ToList();
            }
        }

        /// <summary>
        /// The user put this file into the request, or opened the folder it is in (/add-dir): reading it is not asked about for
        /// being outside the repository.
        /// </summary>
        public bool IsHandedOver(string fullPath)
        {
            lock (_handedOver) if (!_handedOver.Contains(fullPath) && !Others.IsAdded(fullPath)) return false;
            return Permissions.Evaluate("external_directory", PathUtil.ToSlash(fullPath)) != PermissionEffect.Deny
                && !Permissions.RequiresExplicitApproval("external_directory", PathUtil.ToSlash(fullPath));
        }

        /// <summary>
        /// Resolves a model-supplied path against the repository root. On Windows a leading "/" means the
        /// repository root, because models often write repository paths that way.
        /// </summary>
        public string ResolvePath(string? input)
        {
            var p = BackslashesBack((input ?? "").Trim()).Trim('"', '\'', '`');
            if (p.Length == 0 || p == "." || p == "./") return Root;
            if (p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            {
                p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p.Substring(2));
            }
            else if (Compat.IsWindows && (p[0] == '/' || p[0] == '\\') && !(p.Length > 1 && (p[1] == '/' || p[1] == '\\')))
            {
                p = p.TrimStart('/', '\\');
            }
            else if (!Compat.IsWindows && p[0] == '/' && !PathUtil.IsUnder(Root, p))
            {
                var candidate = Path.Combine(Root, p.TrimStart('/'));
                if (File.Exists(candidate) || Directory.Exists(candidate)) p = candidate;
            }

            return PathUtil.Normalize(Path.IsPathRooted(p) ? p : Path.Combine(Root, p));
        }

        static readonly char[] EscapedControls = { '\n', '\r', '\t', '\b', '\f' };

        /// <summary>
        /// A Windows path written in JSON without escaping its backslashes ("src\new", "src\tests", "src\bin") arrives with a
        /// line break, tab or other control character where a backslash and a letter were. No path can hold one: put them back.
        /// </summary>
        static string BackslashesBack(string path) =>
            path.IndexOfAny(EscapedControls) < 0
                ? path
                : path.Replace("\n", @"\n").Replace("\r", @"\r").Replace("\t", @"\t").Replace("\b", @"\b").Replace("\f", @"\f");

        public bool IsInsideRoot(string fullPath) => PathUtil.IsUnder(Root, fullPath);

        /// <summary>
        /// Repository-relative path with '/' separators, or the full path for files outside the repository. Only the text of a
        /// path, for showing it and for permission rules, asked for every file of a search: it does not look at the disk. Whether
        /// a file may be used is up to <see cref="AuthorizeAsync"/> and <see cref="IsInsideRoot"/>, which do.
        /// </summary>
        public string Display(string fullPath)
        {
            try
            {
                var full = PathUtil.Normalize(fullPath);
                return PathUtil.IsBelow(Root, full) ? PathUtil.Below(Root, full) : full.Equals(Root, PathUtil.Comparison) ? "." : PathUtil.ToSlash(fullPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
            {
                return PathUtil.ToSlash(fullPath); // not a path
            }
        }

        /// <summary>Checks external-directory and action permissions. Returns an error message, or null when allowed.</summary>
        public async Task<string?> AuthorizeAsync(string action, string fullPath, string title, string? preview, CancellationToken cancellationToken)
        {
            if (action != "read" && MutationScope?.Refusal(this, fullPath) is { } outside) return outside;
            if (!PathUtil.IsSafePath(fullPath)) return "Unsafe path: links/reparse points and unverifiable paths are blocked.";
            if (Permissions.Evaluate(action, Display(fullPath)) == PermissionEffect.Deny)
            {
                var denied = await Permissions.RequestAsync(new PermissionRequest(action, Display(fullPath), title, preview), cancellationToken);
                return denied.Reason ?? "Blocked by a permission rule.";
            }
            if (!IsInsideRoot(fullPath) && !(action == "read" && IsHandedOver(fullPath)))
            {
                var external = await Permissions.RequestAsync(
                    action == "read"
                        ? new PermissionRequest(PermissionEngine.ExternalReadAction, PathUtil.ToSlash(fullPath), $"Read outside the repository: {fullPath}", null)
                        : new PermissionRequest("external_directory", PathUtil.ToSlash(fullPath), $"Access outside the repository: {fullPath}", null),
                    cancellationToken);
                if (!external.Allowed) return external.Reason;
            }

            var result = await Permissions.RequestAsync(new PermissionRequest(action, Display(fullPath), title, preview), cancellationToken);
            return !result.Allowed ? result.Reason : !PathUtil.IsSafePath(fullPath) ? "Path changed or became unsafe while awaiting approval." : null;
        }
    }

    public sealed class ToolRegistry
    {
        static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["read_file"] = "read", ["view"] = "read", ["cat"] = "read", ["open"] = "read",
            ["ls"] = "read", ["list_dir"] = "read", ["list_directory"] = "read", ["list_files"] = "glob",
            ["find_files"] = "glob", ["search"] = "grep", ["search_files"] = "grep", ["grep_search"] = "grep",
            ["write_file"] = "write", ["create_file"] = "write",
            ["edit_file"] = "edit", ["str_replace"] = "edit", ["replace"] = "edit", ["replace_in_file"] = "edit",
            ["rename"] = "rename_symbol", ["refactor_rename"] = "rename_symbol",
            ["compare_folders"] = "compare_projects", ["diff_projects"] = "compare_projects", ["compare"] = "compare_projects",
            ["file_outline"] = "outline", ["symbols"] = "outline", ["find_definition"] = "find_symbol",
            ["references"] = "find_references", ["find_usages"] = "find_references", ["usages"] = "find_references", ["find_all_references"] = "find_references",
            ["diff"] = "changes", ["git_diff"] = "changes", ["show_changes"] = "changes",
            ["compile"] = "build", ["dotnet_build"] = "build", ["msbuild"] = "build",
            ["run_tests"] = "test", ["dotnet_test"] = "test", ["tests"] = "test",
            ["bash"] = "run_command", ["shell"] = "run_command", ["cmd"] = "run_command", ["execute_command"] = "run_command",
            ["run_shell_command"] = "run_command", ["run_terminal_cmd"] = "run_command", ["exec"] = "run_command",
            ["save_memory"] = "remember", ["memorize"] = "remember", ["memory"] = "remember", ["add_memory"] = "remember",
            ["task"] = "subagent", ["delegate"] = "subagent", ["agent"] = "subagent", ["dispatch_agent"] = "subagent", ["spawn_agent"] = "subagent",
            ["sqlite"] = "sqlite_query", ["sqlite3"] = "sqlite_query", ["sql"] = "sqlite_query", ["sql_query"] = "sqlite_query", ["run_sql"] = "sqlite_query",
            ["query_database"] = "sqlite_query", ["sqlite_select"] = "sqlite_query", ["execute_sql"] = "sqlite_execute", ["sqlite_exec"] = "sqlite_execute", ["sqlite_update"] = "sqlite_execute",
        };

        readonly List<ITool> _tools = new();
        readonly List<IToolProvider> _providers = new();
        readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The built-in tools, then the providers' current tools; a provider tool never shadows a name already taken.</summary>
        public IReadOnlyList<ITool> All
        {
            get
            {
                if (_providers.Count == 0) return _tools;
                var all = new List<ITool>(_tools);
                var names = new HashSet<string>(_tools.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var tool in _providers.SelectMany(p => p.Tools))
                {
                    if (names.Add(tool.Name)) all.Add(tool);
                }

                return all;
            }
        }

        public ToolRegistry Add(ITool tool)
        {
            _tools.Add(tool);
            return this;
        }

        /// <summary>Tools the model is not told about. A call to one still works, when the model knows it from an older session.</summary>
        public ToolRegistry Hide(IEnumerable<string> names)
        {
            _hidden.UnionWith(names);
            return this;
        }

        /// <summary>Adds tools that can change while the agent runs, such as those of MCP servers.</summary>
        public ToolRegistry AddProvider(IToolProvider provider)
        {
            _providers.Add(provider);
            return this;
        }

        /// <summary>Lets the providers bring the tools this request needs, before its tools are chosen.</summary>
        public async Task PrepareAsync(string request, Action<string> tell, CancellationToken cancellationToken)
        {
            foreach (var provider in _providers.OfType<IOnDemandToolProvider>()) await provider.PrepareAsync(request, tell, cancellationToken);
        }

        public ITool? Find(string name)
        {
            var n = Strip(name);
            var all = All;
            var tool = all.FirstOrDefault(t => t.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (tool is null && Aliases.TryGetValue(n, out var alias)) tool = all.FirstOrDefault(t => t.Name == alias);
            return tool;
        }

        /// <summary>The standard tool name for a name the model used, e.g. "bash" becomes "run_command".</summary>
        public static string CanonicalName(string name)
        {
            var n = Strip(name);
            return Aliases.TryGetValue(n, out var alias) ? alias : n.ToLowerInvariant();
        }

        /// <summary>"read" for "functions.read", and for "read.read" or "read.", as Muse Glimmer 1.5 may write a name.</summary>
        internal static string Strip(string name)
        {
            var n = name.Trim();
            if (n.StartsWith("functions.", StringComparison.OrdinalIgnoreCase)) n = n.Substring("functions.".Length);
            int dot = n.IndexOf('.');
            if (dot <= 0) return n;
            var (first, rest) = (n.Substring(0, dot), n.Substring(dot + 1));
            return rest.Length == 0 || rest.Equals(first, StringComparison.OrdinalIgnoreCase) ? first : n;
        }

        public IReadOnlyList<ITool> ForMode(AgentMode mode) =>
            ToolGroups.Sort(All.Where(t => (mode != AgentMode.Plan || t.IsReadOnly) && !_hidden.Contains(t.Name)));

        /// <summary>Every name a call may use, also of tools that are not offered: the tools' names and their aliases.</summary>
        public IReadOnlyCollection<string> KnownNames
        {
            get
            {
                var names = new HashSet<string>(All.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var alias in Aliases.Where(a => names.Contains(a.Value)).Select(a => a.Key).ToList()) names.Add(alias);
                return names;
            }
        }

        public IReadOnlyList<ToolDefinition> Definitions(AgentMode mode) =>
            ForMode(mode).Select(t => new ToolDefinition(t.Name, t.Description, t.Parameters)).ToList();
    }
}
