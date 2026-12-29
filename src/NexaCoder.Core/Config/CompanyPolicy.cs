using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;

namespace NexaCoder.Core.Config
{
    /// <summary>
    /// What the company allows on this PC: the servers NexaCoder may connect to, the folders it may work in and stricter permissions.
    /// It only takes away. Nothing the user, a repository, the command line or an "Always" says can give it back, so it is no part of
    /// <see cref="NexaConfig"/>: the places that connect and open files ask it themselves.
    /// </summary>
    public sealed class CompanyPolicy
    {
        const string InProgramData = "policy.json";
        const string NextToProgram = "nexacoder.policy.json";

        /// <summary>Every setting; another name in the file is an error, because a misspelled one would allow what it was to forbid.</summary>
        static readonly string[] Settings = { "name", "llmServers", "mcpServers", "webHosts", "folders", "readOnlyFolders", "permissions", "allowAutoApprove" };

        static readonly Lazy<CompanyPolicy> OnThisPc = new(() => Load(Places));
        static readonly AsyncLocal<CompanyPolicy?> Used = new();

        readonly IReadOnlyList<Part> _parts;

        CompanyPolicy(IReadOnlyList<Part> parts)
        {
            _parts = parts;
            Rules = parts.SelectMany(p => p.Rules).ToList();
        }

        /// <summary>
        /// Where a policy is looked for, .yaml and .yml too. Each file that is there holds. The ProgramData folder comes from
        /// Windows and not from the environment, which the user can change.
        /// </summary>
        public static IReadOnlyList<string> Places { get; } = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexaCoder", InProgramData),
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, NextToProgram),
        };

        /// <summary>The policy of this PC, read once per run. Throws <see cref="InvalidDataException"/> when a file cannot be read: then nothing is allowed.</summary>
        public static CompanyPolicy Current => Used.Value ?? OnThisPc.Value;

        /// <summary>For tests: another policy until the result is disposed, for what the caller runs.</summary>
        internal static IDisposable Use(CompanyPolicy policy)
        {
            Used.Value = policy;
            return new Restore();
        }

        sealed class Restore : IDisposable
        {
            public void Dispose() => Used.Value = null;
        }

        /// <summary>The rules of the policy files; they only narrow.</summary>
        public IReadOnlyList<PermissionRule> Rules { get; }

        /// <summary>The policy files that hold.</summary>
        public IReadOnlyList<string> Files => _parts.Select(p => p.File).ToList();

        public bool Exists => _parts.Count > 0;
        public bool AllowsAutoApprove => _parts.All(p => p.AllowAutoApprove);
        public bool LimitsLlmServers => _parts.Any(p => p.LlmServers is not null);
        public bool LimitsMcpServers => _parts.Any(p => p.McpServers is not null);
        public bool LimitsFolders => _parts.Any(p => p.Folders is not null || p.ReadOnlyFolders.Count > 0);

        /// <summary>False: no address on the web is allowed, so the web tools are not offered.</summary>
        public bool AllowsWeb => _parts.All(p => p.WebHosts is null or { Count: > 0 });

        public static CompanyPolicy Load(IEnumerable<string> places)
        {
            var parts = new List<Part>();
            foreach (var place in places)
            {
                foreach (var file in new[] { place, Path.ChangeExtension(place, ".yaml"), Path.ChangeExtension(place, ".yml") }.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(file)) parts.Add(Read(file));
                }
            }

            return new CompanyPolicy(parts);
        }

        /// <summary>One policy file, also one that is not in its place yet.</summary>
        public static CompanyPolicy LoadFile(string file) =>
            File.Exists(file) ? new CompanyPolicy(new[] { Read(file) }) : throw new FileNotFoundException($"Policy file not found: {file}");

        static Part Read(string file)
        {
            try
            {
                var node = Path.GetExtension(file).Equals(".json", StringComparison.OrdinalIgnoreCase)
                    ? JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                    : YamlConfig.Read(file);
                return new Part(file, node as JsonObject ?? throw new InvalidDataException("the root must be an object."));
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                throw new InvalidDataException($"The company policy {file} cannot be used, so NexaCoder does not start: {ex.Message}", ex);
            }
        }

        // ---- what it refuses: null when it is allowed, else the sentence for the user and the model ----------------------

        public string? RefuseLlm(Uri server, string kind = "model server") => Refuse(p => p.LlmServers, server, kind, "llmServers");

        public string? RefuseMcp(Uri server) => Refuse(p => p.McpServers?.Select(m => m.Server).OfType<ServerPattern>().ToList(), server, "MCP server", "mcpServers");

        public string? RefuseWeb(Uri address) => Refuse(p => p.WebHosts, address, "web address", "webHosts");

        /// <summary>An MCP server that is a program on this PC, by its full path and its arguments.</summary>
        public string? RefuseMcp(string program, string arguments)
        {
            var line = (PathUtil.ToSlash(program) + " " + arguments).Trim();
            foreach (var part in _parts)
            {
                if (part.McpServers is not { } allowed || allowed.Any(m => m.Program?.IsMatch(line) == true)) continue;
                return $"{Named(part)} does not allow the MCP program {line} (mcpServers).";
            }

            return null;
        }

        string? Refuse(Func<Part, IReadOnlyList<ServerPattern>?> list, Uri server, string kind, string setting)
        {
            foreach (var part in _parts)
            {
                if (list(part) is not { } allowed || allowed.Any(p => p.Matches(server))) continue;
                return $"{Named(part)} does not allow the {kind} {server.GetLeftPart(UriPartial.Authority)} ({setting}: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}).";
            }

            return null;
        }

        /// <summary>The folder to work in: one of "folders", also when a link in its path would lead elsewhere.</summary>
        public string? RefuseRoot(string root)
        {
            if (!LimitsFolders || PathUtil.Normalize(root).Equals(PathUtil.Normalize(FilesFolder), PathUtil.Comparison)) return null;
            if (RefusePath(root, write: true) is { } refused) return refused;
            return PathUtil.IsSafePath(root) ? null : $"The company policy limits the folders, and {root} is or goes through a link.";
        }

        /// <summary>Where the desktop app keeps the questions about files that belong to no project; nothing of the user's is in it.</summary>
        static string FilesFolder => Path.Combine(NexaConfig.UserFolder, "file-requests");

        /// <param name="path">A full path.</param>
        public string? RefusePath(string path, bool write)
        {
            foreach (var part in _parts)
            {
                if (part.Folders is null && part.ReadOnlyFolders.Count == 0) continue;
                string full;
                try
                {
                    full = PathUtil.ToSlash(PathUtil.Normalize(path));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
                {
                    return $"{Named(part)} limits the folders, and {path} is no path that can be checked.";
                }

                bool readOnly = part.ReadOnlyFolders.Any(f => f.Contains(full));
                if (readOnly && !write) continue;
                if (readOnly) return $"{Named(part)} allows only reading in {full} (readOnlyFolders).";
                if (part.Folders is { } folders && !folders.Any(f => f.Contains(full)))
                {
                    return $"{Named(part)} does not allow {full} (folders: {(folders.Count == 0 ? "none" : string.Join(", ", folders))}).";
                }
            }

            return null;
        }

        /// <summary>
        /// The same for a resource of a permission request. A path relative to the opened folder may be read, as that folder was
        /// allowed when it was opened; it may still be in a part that is only for reading.
        /// </summary>
        internal string? RefuseFile(string action, string resource, string? root)
        {
            if (!LimitsFolders) return null;
            bool write = action.Equals("edit", StringComparison.OrdinalIgnoreCase) || action.Equals("external_directory", StringComparison.OrdinalIgnoreCase);
            if (!write && !action.Equals("read", StringComparison.OrdinalIgnoreCase) && !action.Equals(PermissionEngine.ExternalReadAction, StringComparison.OrdinalIgnoreCase)) return null;
            if (Folder.IsFull(PathUtil.ToSlash(resource))) return RefusePath(resource, write);
            if (!write || root is null) return null;
            var full = PathUtil.ToSlash(PathUtil.Normalize(Path.Combine(root, resource)));
            var part = _parts.FirstOrDefault(p => p.ReadOnlyFolders.Any(f => f.Contains(full)));
            return part is null ? null : $"{Named(part)} allows only reading in {full} (readOnlyFolders).";
        }

        public string AutoApproveRefused => $"{(_parts.FirstOrDefault(p => !p.AllowAutoApprove) is { } part ? Named(part) : "The company policy")} does not allow auto-approve (allowAutoApprove).";

        static string Named(Part part) => $"The company policy{(part.Name is null ? "" : " \"" + part.Name + "\"")} ({part.File})";

        /// <summary>One line for /status; "" without a policy.</summary>
        public string Summary => string.Join(", ", _parts.Select(p => p.Name is null ? p.File : $"{p.Name} ({p.File})"));

        /// <summary>What it allows, a line each, for the person who wrote it and the one who works under it.</summary>
        public string Describe()
        {
            var lines = new List<string>();
            foreach (var part in _parts)
            {
                lines.Add($"{part.File}{(part.Name is null ? "" : $"  \"{part.Name}\"")}");
                lines.Add("  Model servers:     " + List(part.LlmServers, "any"));
                lines.Add("  MCP servers:       " + List(part.McpServers, "any"));
                lines.Add("  Web addresses:     " + List(part.WebHosts, "any (web.enabled turns the web tools on)"));
                lines.Add("  Folders:           " + List(part.Folders, "any"));
                if (part.ReadOnlyFolders.Count > 0) lines.Add("  Only for reading:  " + List(part.ReadOnlyFolders, ""));
                lines.Add("  Auto-approve:      " + (part.AllowAutoApprove ? "allowed" : "not allowed"));
                foreach (var rule in part.Rules) lines.Add($"  Rule:              {rule.Action} {rule.Path} {rule.Effect.ToString().ToLowerInvariant()}");
            }

            return string.Join("\n", lines);

            static string List<T>(IReadOnlyList<T>? items, string all) => items is null ? all : items.Count == 0 ? "none" : string.Join(", ", items);
        }

        // ---- one file ----------------------------------------------------------------------------------------------------

        sealed class Part
        {
            public Part(string file, JsonObject given)
            {
                File = file;
                var unknown = given.Select(p => p.Key).FirstOrDefault(k => !Settings.Contains(k, StringComparer.OrdinalIgnoreCase));
                if (unknown is not null) throw new InvalidDataException($"there is no setting '{unknown}'. The settings are {string.Join(", ", Settings)}.");
                Name = Value(given, "name") is { } name ? Text(name, "name") : null;
                LlmServers = List(given, "llmServers", ServerPattern.Parse);
                McpServers = List(given, "mcpServers", McpPattern.Parse);
                WebHosts = List(given, "webHosts", ServerPattern.Parse);
                Folders = List(given, "folders", Folder.Parse);
                ReadOnlyFolders = List(given, "readOnlyFolders", Folder.Parse) ?? Array.Empty<Folder>();
                AllowAutoApprove = Value(given, "allowAutoApprove") is not { } auto || (auto is JsonValue v && v.TryGetValue<bool>(out var on) ? on : throw new InvalidDataException("allowAutoApprove must be true or false."));
                Rules = ReadRules(Value(given, "permissions"));
            }

            public string File { get; }
            public string? Name { get; }

            /// <summary>Null where the file says nothing: no limit. Empty: none is allowed.</summary>
            public IReadOnlyList<ServerPattern>? LlmServers { get; }
            public IReadOnlyList<McpPattern>? McpServers { get; }
            public IReadOnlyList<ServerPattern>? WebHosts { get; }
            public IReadOnlyList<Folder>? Folders { get; }
            public IReadOnlyList<Folder> ReadOnlyFolders { get; }
            public bool AllowAutoApprove { get; }
            public IReadOnlyList<PermissionRule> Rules { get; }

            static JsonNode? Value(JsonObject given, string name)
            {
                foreach (var pair in given)
                {
                    if (!pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                    return pair.Value ?? throw new InvalidDataException($"{name} has no value. Leave it out when it is not to be limited.");
                }

                return null;
            }

            static string Text(JsonNode? node, string setting) =>
                node is JsonValue v && v.TryGetValue<string>(out var text) && text.Trim().Length > 0 ? text.Trim() : throw new InvalidDataException($"{setting} must be text.");

            static IReadOnlyList<T>? List<T>(JsonObject given, string name, Func<string, T> parse)
            {
                if (Value(given, name) is not { } value) return null;
                if (value is not JsonArray items) throw new InvalidDataException($"{name} must be a list.");
                return items.Select(item =>
                {
                    var text = Text(item, name);
                    try
                    {
                        return parse(text);
                    }
                    catch (FormatException ex)
                    {
                        throw new InvalidDataException($"{name}: '{text}' {ex.Message}");
                    }
                }).ToList();
            }

            static IReadOnlyList<PermissionRule> ReadRules(JsonNode? node)
            {
                if (node is null) return Array.Empty<PermissionRule>();
                if (node is not JsonArray items) throw new InvalidDataException("permissions must be a list.");
                var rules = new List<PermissionRule>();
                foreach (var item in items)
                {
                    if (item is not JsonObject given) throw new InvalidDataException("permissions: a rule is an object with action, path and effect.");
                    var unknown = given.Select(p => p.Key).FirstOrDefault(k => k.ToLowerInvariant() is not ("action" or "path" or "effect"));
                    if (unknown is not null) throw new InvalidDataException($"permissions: a rule has action, path and effect, not '{unknown}'.");
                    var action = Text(Value(given, "action"), "permissions: action");
                    if (action != "*" && PermissionEngine.NormalizeAction(action) is null && !action.Equals(PermissionEngine.McpStartAction, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("permissions: " + PermissionEngine.UnknownActionMessage(action));
                    }

                    var effect = Text(Value(given, "effect"), "permissions: effect").ToLowerInvariant() switch
                    {
                        "ask" => PermissionEffect.Ask,
                        "deny" => PermissionEffect.Deny,
                        _ => throw new InvalidDataException("permissions: effect must be ask or deny. A policy only takes away; what is allowed is up to the settings."),
                    };
                    rules.Add(new PermissionRule(action, Value(given, "path") is { } path ? Text(path, "permissions: path") : "**", effect) { RestrictsOnly = true });
                }

                return rules;
            }
        }

        /// <summary>"10.20.0.5", "10.20.0.5:8000", "10.20.*", "*.corp", "http://llm.corp:8000". Without a port: every port.</summary>
        sealed class ServerPattern
        {
            static readonly Regex Form = new(@"^(?:(?<scheme>https?)://)?(?<host>\[[0-9a-f:.]+\]|[^\s:/\[\]@?#]+)(?::(?<port>[0-9]{1,5}))?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            readonly string _text;
            readonly string? _scheme;
            readonly string _host;
            readonly int? _port;

            ServerPattern(string text, Match form)
            {
                _text = text;
                _scheme = form.Groups["scheme"].Success ? form.Groups["scheme"].Value : null;
                _host = form.Groups["host"].Value.Trim('[', ']').TrimEnd('.');
                _port = form.Groups["port"].Success ? int.Parse(form.Groups["port"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
            }

            public static ServerPattern Parse(string text)
            {
                var form = Form.Match(text);
                if (!form.Success) throw new FormatException("is not a server. Write a host or address, with a port if only that one is meant, and no path: llm.corp, 10.20.0.5:8000, http://llm.corp:8000.");
                var pattern = new ServerPattern(text, form);
                var rest = pattern._host.StartsWith("*.", StringComparison.Ordinal) ? pattern._host.Substring(2) : pattern.IsAddressRange ? "" : pattern._host;
                if (pattern._host != "*" && rest.Contains("*")) throw new FormatException("has a * in a place that is not possible: *.corp, 10.20.* or * alone.");
                return pattern;
            }

            /// <summary>Only for addresses: as a name, "10.20.*" would also be 10.20.example.com.</summary>
            bool IsAddressRange => Regex.IsMatch(_host, @"^[0-9]{1,3}(\.[0-9]{1,3}){0,2}\.\*$");

            public bool Matches(Uri server)
            {
                if (_scheme is not null && !_scheme.Equals(server.Scheme, StringComparison.OrdinalIgnoreCase)) return false;
                if (_port is { } port && port != server.Port) return false;
                var host = server.Host.Trim('[', ']').TrimEnd('.');
                if (_host == "*") return true;
                if (IsAddressRange) return server.HostNameType == UriHostNameType.IPv4 && host.StartsWith(_host.Substring(0, _host.Length - 1), StringComparison.Ordinal);
                if (_host.StartsWith("*.", StringComparison.Ordinal)) return host.EndsWith(_host.Substring(1), StringComparison.OrdinalIgnoreCase);
                return host.Equals(_host, StringComparison.OrdinalIgnoreCase) || (server.IsLoopback && _host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1");
            }

            public override string ToString() => _text;
        }

        /// <summary>An MCP server over HTTP, or a program: "C:/Tools/server.exe", "C:/Program Files/nodejs/npx.cmd -y @corp/*".</summary>
        sealed class McpPattern
        {
            readonly string _text;

            McpPattern(string text, ServerPattern? server, Regex? program)
            {
                _text = text;
                Server = server;
                Program = program;
            }

            public ServerPattern? Server { get; }

            /// <summary>For the full path of a program and its arguments.</summary>
            public Regex? Program { get; }

            public static McpPattern Parse(string text)
            {
                if (Regex.IsMatch(text, "^https?://", RegexOptions.IgnoreCase)) return new McpPattern(text, ServerPattern.Parse(text), null);
                var line = Regex.Replace(PathUtil.ToSlash(text), "^\"([^\"]+)\"", "$1");
                if (!Folder.IsFull(line)) throw new FormatException("is neither a server (http://10.20.0.5:3000) nor a program with its full path (C:/Tools/server.exe). Add \" *\" for any arguments.");
                bool anyArguments = line.EndsWith(" *", StringComparison.Ordinal);
                var regex = Regex.Escape(anyArguments ? line.Substring(0, line.Length - 2) : line).Replace("\\*", ".*") + (anyArguments ? "(?: .*)?" : "");
                return new McpPattern(text, null, new Regex("^" + regex + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline));
            }

            public override string ToString() => _text;
        }

        /// <summary>A folder and what is below it: "D:/Work", "//server/share/docs", "C:/Users/*/source". A * is one folder name.</summary>
        sealed class Folder
        {
            readonly string _text;
            readonly Regex _regex;

            Folder(string text, Regex regex)
            {
                _text = text;
                _regex = regex;
            }

            public static bool IsFull(string path) => Regex.IsMatch(path, "^(?:[A-Za-z]:/|//[^/])");

            public static Folder Parse(string text)
            {
                var path = PathUtil.ToSlash(text);
                if (path.EndsWith("/**", StringComparison.Ordinal)) path = path.Substring(0, path.Length - 3);
                path = Regex.IsMatch(path, "^[A-Za-z]:$") ? path + "/" : path;
                if (!IsFull(path)) throw new FormatException("is not a full path (D:/Work, //server/share/docs).");
                if (path.Split('/').Any(s => s is "." or ".." or "**")) throw new FormatException("must not contain . or .. or **.");
                var regex = Regex.Escape(path.TrimEnd('/')).Replace("\\*", "[^/]*");
                return new Folder(text, new Regex("^" + regex + "(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline));
            }

            public bool Contains(string slashed) => _regex.IsMatch(slashed);

            public override string ToString() => _text;
        }
    }

    /// <summary>Stops a request to a server the company policy does not allow before anything is sent.</summary>
    public sealed class PolicyHandler : DelegatingHandler
    {
        readonly Func<Uri, string?> _refuse;
        readonly Func<string, Exception> _error;

        /// <param name="error">The kind of error that the code which sends the request shows as it is.</param>
        public PolicyHandler(HttpMessageHandler inner, Func<Uri, string?> refuse, Func<string, Exception> error) : base(inner)
        {
            _refuse = refuse;
            _error = error;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _refuse(request.RequestUri!) is { } reason ? Task.FromException<HttpResponseMessage>(_error(reason)) : base.SendAsync(request, cancellationToken);
        }
    }
}
