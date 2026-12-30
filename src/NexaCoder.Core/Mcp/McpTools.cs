using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Mcp
{
    public enum McpServerState
    {
        /// <summary>Off in the settings.</summary>
        Disabled,

        /// <summary>A server NexaCoder knows, whose program is not on this PC (or too old).</summary>
        Missing,
        NotApproved,

        /// <summary>Starts when a request needs it.</summary>
        Idle,
        Starting,
        Connected,

        /// <summary>The user stopped it.</summary>
        Stopped,
        Failed,
    }

    /// <summary>One configured MCP server: its connection, its tools, and why it is not running when it is not.</summary>
    public sealed class McpServerConnection : IDisposable
    {
        static readonly string ClientVersion = typeof(McpClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        readonly string _root;
        readonly Func<McpServerConnection, IMcpTransport> _transportFactory;
        readonly SemaphoreSlim _connectLock = new(1, 1);
        McpClient? _client;
        IReadOnlyList<McpToolInfo> _tools = Array.Empty<McpToolInfo>();
        bool _disposed;

        public McpServerConnection(string name, McpServerOptions options, string root, Func<McpServerConnection, IMcpTransport>? transportFactory = null)
        {
            Name = name;
            Options = options;
            _root = root;
            _transportFactory = transportFactory ?? (c => c.CreateTransport());
            _onDemand = options.BuiltIn is not null && string.Equals(options.Offer, "onRequest", StringComparison.OrdinalIgnoreCase);
            _state = !options.Enabled ? McpServerState.Disabled
                : options.BuiltIn?.Missing is not null ? McpServerState.Missing
                : _onDemand ? McpServerState.Idle
                : McpServerState.Starting;
            Problem = options.BuiltIn?.Missing;
        }

        readonly bool _onDemand;

        public string Name { get; }

        public McpServerOptions Options { get; }

        public McpServerState State
        {
            get => _state;
            internal set
            {
                if (_state == value) return;
                _state = value;
                StateChanged?.Invoke();
            }
        }

        McpServerState _state;

        /// <summary>Raised, on any thread, when <see cref="State"/> changed; <see cref="Problem"/> and <see cref="Tools"/> are set by then.</summary>
        public event Action? StateChanged;

        /// <summary>The state in words, for the user.</summary>
        public string StateText => State switch
        {
            McpServerState.Disabled => "off in the settings",
            McpServerState.Missing => "not available",
            McpServerState.NotApproved => "not approved",
            McpServerState.Idle => "starts when needed",
            McpServerState.Connected => IsConnected ? "connected" : "ended, starts again when it is called",
            var state => state.ToString().ToLowerInvariant(),
        };

        /// <summary>Why the server is not connected (failure message, or the reason it was not started).</summary>
        public string? Problem { get; internal set; }

        public IReadOnlyList<McpToolInfo> Tools => Volatile.Read(ref _tools);

        public bool IsConnected => _client?.IsConnected == true;

        public string? ServerInfo => _client?.ServerName is { } n ? n + (_client.ServerVersion is { } v ? " " + v : "") : null;

        /// <summary>Raised when the server's tool list changed (after tools/list_changed and a fresh tools/list).</summary>
        public event Action? ToolsChanged;

        /// <summary>"npx -y server" or the URL: what the user approves when the repository defines the server.</summary>
        public string Describe() =>
            Options.Url is { Length: > 0 } url
                ? url
                : string.Join(" ", new[] { Options.Command ?? "" }.Concat(Options.Args).Select(a => a.IndexOf(' ') >= 0 ? "\"" + a + "\"" : a));

        public static string Expand(string text) => NexaConfig.ExpandVariables(text);

        IMcpTransport CreateTransport()
        {
            if (Options.Url is { Length: > 0 } url)
            {
                if (!Uri.TryCreate(Expand(url), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new McpException($"url must be an http or https address: {url}");
                }

                return new HttpTransport(uri, Options.Headers.ToDictionary(p => p.Key, p => Expand(p.Value)));
            }

            if (Options.Command is not { Length: > 0 } command) throw new McpException("give either command (a program to start) or url (an HTTP endpoint)");
            var cwd = Options.Cwd is { Length: > 0 } c ? PathUtil.Normalize(Path.Combine(_root, Expand(c))) : _root;
            if (!Directory.Exists(cwd)) throw new McpException($"cwd does not exist: {cwd}");
            return new StdioTransport(
                Expand(command),
                Options.Args.Select(Expand).ToList(),
                Options.Env.ToDictionary(p => p.Key, p => Expand(p.Value)),
                cwd);
        }

        /// <summary>Starts the server (or reconnects to it) and lists its tools. Failures end up in <see cref="Problem"/>.</summary>
        public async Task<bool> ConnectAsync(CancellationToken cancellationToken)
        {
            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_disposed) return false;
                _client?.Dispose();
                _client = null;
                State = McpServerState.Starting;
                McpClient? client = null;
                try
                {
                    client = new McpClient(_transportFactory(this));
                    var timeout = TimeSpan.FromSeconds(Math.Max(1, Options.StartupTimeoutSeconds));
                    await client.InitializeAsync(ClientVersion, timeout, cancellationToken).ConfigureAwait(false);
                    var tools = Filter(await client.ListToolsAsync(timeout, cancellationToken).ConfigureAwait(false));
                    client.ToolsChanged += () => _ = RefreshToolsAsync(client);
                    _client = client;
                    Volatile.Write(ref _tools, tools);
                    Problem = null;
                    State = McpServerState.Connected;
                    return true;
                }
                catch (Exception ex) when (ex is McpException or IOException or InvalidOperationException or System.Net.Http.HttpRequestException
                                               || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    client?.Dispose();
                    Volatile.Write(ref _tools, Array.Empty<McpToolInfo>());
                    Problem = ex.Message;
                    State = McpServerState.Failed;
                    return false;
                }
                catch
                {
                    // Stopped by the user while it started.
                    client?.Dispose();
                    Volatile.Write(ref _tools, Array.Empty<McpToolInfo>());
                    Problem = null;
                    State = _onDemand ? McpServerState.Idle : McpServerState.Stopped;
                    throw;
                }
            }
            finally
            {
                _connectLock.Release();
            }
        }

        /// <summary>Ends the server; it stays off until it is started again.</summary>
        public async Task StopAsync()
        {
            await _connectLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var client = _client;
                _client = null;
                Volatile.Write(ref _tools, Array.Empty<McpToolInfo>());
                Problem = null;
                State = McpServerState.Stopped;
                if (client is not null) await Task.Run(client.Dispose).ConfigureAwait(false); // waits for the program to end
            }
            finally
            {
                _connectLock.Release();
            }
        }

        IReadOnlyList<McpToolInfo> Filter(List<McpToolInfo> tools) =>
            Options.Tools.Count == 0 ? tools : tools.Where(t => Options.Tools.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();

        async Task RefreshToolsAsync(McpClient client)
        {
            try
            {
                var tools = Filter(await client.ListToolsAsync(TimeSpan.FromSeconds(Math.Max(1, Options.StartupTimeoutSeconds)), CancellationToken.None).ConfigureAwait(false));
                if (!ReferenceEquals(client, _client)) return;
                Volatile.Write(ref _tools, tools);
                ToolsChanged?.Invoke();
            }
            catch (Exception ex) when (ex is McpException or IOException or InvalidOperationException or OperationCanceledException or System.Net.Http.HttpRequestException)
            {
                // Keep the old list; a call of a removed tool reports the server's error.
            }
        }

        /// <summary>Calls a tool; a server that has exited since is started again once.</summary>
        public async Task<McpCallResult> CallAsync(string tool, JsonObject arguments, CancellationToken cancellationToken)
        {
            var client = _client;
            if (State == McpServerState.Stopped) throw new McpException("the user stopped this server");
            if (client is null || !client.IsConnected)
            {
                var reason = client?.CloseReason ?? Problem;
                if (!await ConnectAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new McpException($"the server is not running ({reason ?? "not started"}) and did not restart: {Problem}");
                }

                client = _client!;
            }

            return await client.CallToolAsync(tool, arguments, TimeSpan.FromSeconds(Math.Max(1, Options.TimeoutSeconds)), cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _disposed = true;
            _client?.Dispose();
            _client = null;
        }
    }

    /// <summary>A tool of an MCP server, as the agent sees it: "server_tool", asking before every call by default.</summary>
    public sealed class McpTool : ITool
    {
        const int MaxDescription = 2000;

        readonly McpServerConnection _server;
        readonly McpToolInfo _info;

        public McpTool(string name, McpServerConnection server, McpToolInfo info)
        {
            Name = name;
            _server = server;
            _info = info;
            var description = info.Description.Trim().Length > 0 ? info.Description.Trim() : info.Title ?? info.Name;
            if (description.Length > MaxDescription) description = description.Substring(0, MaxDescription) + "...";
            Description = $"[MCP server {server.Name}] {description}";
            if (IsTestBenchRetest) Description += " Separate operator confirmation and reset acknowledgement are required. Never resend on unknown state.";
            Parameters = CleanSchema(info.InputSchema);
        }

        public string Name { get; }

        public string Description { get; }

        public JsonObject Parameters { get; }

        /// <summary>The server's readOnlyHint: such tools are offered in plan mode too (and still ask before running).</summary>
        public bool IsReadOnly => _info.ReadOnlyHint && !(IsBuiltInTestBench &&
            (_info.Name is "tb_create_draft" or "tb_run_start" or "tb_run_cancel" || IsTestBenchRetest));

        bool IsBuiltInTestBench => _server.Options.BuiltIn is not null &&
            _server.Name.Equals(BuiltInMcpRegistry.TestBench, StringComparison.OrdinalIgnoreCase);

        bool IsTestBenchRetest => IsBuiltInTestBench && _info.Name.Equals("tb_run_retest", StringComparison.OrdinalIgnoreCase);

        static bool TrueFlag(JsonObject arguments, string name) =>
            arguments[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

        public string ServerName => _server.Name;

        public string ToolName => _info.Name;

        /// <summary>mcpServers.*.offer is "always".</summary>
        public bool AlwaysOffered => OfferIs("always");

        /// <summary>mcpServers.*.offer is "onRequest".</summary>
        public bool OnRequestOnly => OfferIs("onRequest");

        /// <summary>Whether a request is about this server without naming it, for one that NexaCoder knows.</summary>
        public bool IsWantedFor(string request) => _server.Options.BuiltIn?.IsWantedFor(request, inUse: true) == true;

        bool OfferIs(string value) => string.Equals(_server.Options.Offer?.Trim(), value, StringComparison.OrdinalIgnoreCase);

        public string Summarize(ToolArgs args)
        {
            var json = args.Raw.ToJsonString();
            return $"{_server.Name}/{_info.Name} {(json.Length > 100 ? json.Substring(0, 97) + "..." : json)}";
        }

        /// <summary>The input schema as an object schema; "$schema" is dropped because some local servers reject it.</summary>
        static JsonObject CleanSchema(JsonObject schema)
        {
            var clean = (JsonObject)schema.DeepClone();
            clean.Remove("$schema");
            if (clean["type"] is null) clean["type"] = "object";
            if (clean["properties"] is null) clean["properties"] = new JsonObject();
            return clean;
        }

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            // The local-run opt-in is separate from approval of this particular new run.
            // Do not trust a server's readOnlyHint, an old tool instance or model-generated flags as human consent.
            var retest = IsTestBenchRetest;
            if (retest && (!_server.Options.Args.Contains("--allow-local-run", StringComparer.Ordinal) ||
                           !_server.Options.Tools.Contains(_info.Name, StringComparer.OrdinalIgnoreCase)))
                return ToolResult.Error("Local TestBench runs are not enabled in the owner's settings.");
            if (retest && (!TrueFlag(args.Raw, "confirm") || !TrueFlag(args.Raw, "resetConfirmed")))
                return ToolResult.Error("Retest requires confirm=true and resetConfirmed=true after the operator confirms the local test state was reset.");

            var preview = args.Raw.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n");
            if (retest && preview.Length > 2000)
                return ToolResult.Error("Retest arguments are too long for complete approval. Shorten the arguments.");
            if (preview.Length > 2000) preview = preview.Substring(0, 2000) + "\n...";
            var title = retest ? "Start a new local TestBench retest after confirming the test state was reset"
                : $"Call {_info.Name} of MCP server {_server.Name}";
            var permission = await context.Permissions.RequestAsync(
                new PermissionRequest(PermissionEngine.McpAction, $"{_server.Name}/{_info.Name}", title, preview) { EveryTime = retest },
                cancellationToken).ConfigureAwait(false);
            if (!permission.Allowed) return ToolResult.Error(permission.Reason ?? "Not allowed.");

            try
            {
                var result = await _server.CallAsync(_info.Name, args.Raw, cancellationToken).ConfigureAwait(false);
                return result.IsError ? ToolResult.Error(result.Text) : ToolResult.Ok(result.Text);
            }
            catch (McpException ex)
            {
                return ToolResult.Error($"MCP server {_server.Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Starts the configured MCP servers and offers their tools to the agent.</summary>
    public sealed class McpManager : IOnDemandToolProvider, IDisposable
    {
        readonly List<McpServerConnection> _servers;
        readonly NexaConfig _config;
        readonly string _root;
        IReadOnlyList<ITool> _tools = Array.Empty<ITool>();
        IApprovalPrompt? _prompt;

        public McpManager(NexaConfig config, string root, Func<McpServerConnection, IMcpTransport>? transportFactory = null)
        {
            _config = config;
            _root = root;
            _servers = config.McpServers
                .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => new McpServerConnection(p.Key, p.Value, root, transportFactory))
                .ToList();
            foreach (var server in _servers)
            {
                server.ToolsChanged += Rebuild;
                server.StateChanged += () => Changed?.Invoke();
            }
        }

        /// <summary>Raised, on any thread, when a server started, stopped or failed.</summary>
        public event Action? Changed;

        public McpServerConnection? Find(string name) => _servers.FirstOrDefault(s => s.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

        public IReadOnlyList<McpServerConnection> Servers => _servers;

        public IReadOnlyList<ITool> Tools => Volatile.Read(ref _tools);

        /// <summary>Remembered approvals of servers defined by repositories (overridable for tests).</summary>
        public string TrustFile { get; set; } = Path.Combine(Path.GetDirectoryName(NexaConfig.UserConfigPath) ?? ".", "trusted-mcp.json");

        /// <summary>
        /// Starts every enabled server, at the same time. A server that the repository's nexacoder.json defines
        /// starts only once the user agrees (or a permission rule or autoApprove allows "mcp_start").
        /// </summary>
        public async Task StartAsync(IApprovalPrompt? prompt, CancellationToken cancellationToken)
        {
            // Before anything reads the console: changing its encoding later would drop input already buffered.
            StdioTransport.AvoidStdinPreamble();
            _prompt = prompt;
            var starting = new List<Task>();
            foreach (var server in _servers.Where(s => s.State == McpServerState.Starting))
            {
                if (await ApproveAsync(server, cancellationToken).ConfigureAwait(false)) starting.Add(server.ConnectAsync(cancellationToken));
            }

            await Task.WhenAll(starting).ConfigureAwait(false);
            Rebuild();
        }

        /// <summary>Starts one server, or starts it anew when it runs. False, with the reason in its Problem, when it did not start.</summary>
        public async Task<bool> StartServerAsync(McpServerConnection server, CancellationToken cancellationToken)
        {
            if (server.Options.BuiltIn?.Missing is not null) return false;
            try
            {
                return await ApproveAsync(server, cancellationToken).ConfigureAwait(false) && await server.ConnectAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Rebuild();
            }
        }

        public async Task StopServerAsync(McpServerConnection server)
        {
            await server.StopAsync().ConfigureAwait(false);
            Rebuild();
        }

        /// <summary>Starts the servers that wait for a request like this one.</summary>
        public async Task PrepareAsync(string request, Action<string> tell, CancellationToken cancellationToken)
        {
            foreach (var server in _servers.Where(s => s.State == McpServerState.Idle && s.Options.BuiltIn?.IsWantedFor(request, inUse: false) == true).ToList())
            {
                tell($"Starting {server.Options.BuiltIn!.Title} (MCP server {server.Name}) for this request...");
                if (!await StartServerAsync(server, cancellationToken).ConfigureAwait(false)) tell($"MCP server {server.Name} is not available: {server.Problem}");
            }
        }

        /// <summary>True when the server may start: it is the user's own, or the user agrees to this one of the repository.</summary>
        async Task<bool> ApproveAsync(McpServerConnection server, CancellationToken cancellationToken)
        {
            // Deny also applies to trusted built-ins; only repository programs require startup approval by default.
            var prompt = _prompt;
            var permissions = new PermissionEngine(_config.Permissions, prompt, _config.AutoApprove, _config.DefaultPermissions);
            var effect = permissions.Evaluate(PermissionEngine.McpStartAction, server.Name);
            if (effect == PermissionEffect.Deny)
            {
                return Refuse(server, "blocked by a permission rule (mcp_start)");
            }

            if (!_config.RepositoryMcpServers.Contains(server.Name) || effect == PermissionEffect.Allow) return true;
            var fingerprint = Fingerprint(server);
            var trusted = ReadTrust();
            if (trusted.Contains(fingerprint) && !permissions.RequiresExplicitApproval(PermissionEngine.McpStartAction, server.Name)) return true;
            if (prompt is null) return Refuse(server, server.Options.BuiltIn is null ? "defined by this repository's nexacoder.json and not approved" : "its program is in the opened folder, and it was not approved");

            var decision = await prompt.AskAsync(
                new PermissionRequest(
                    PermissionEngine.McpStartAction,
                    server.Name,
                    $"Start MCP server '{server.Name}' {(server.Options.BuiltIn is null ? $"defined in this repository's {NexaConfig.ProjectFileName}" : "from the opened folder")}? It runs: {server.Describe()}",
                    null),
                cancellationToken).ConfigureAwait(false);
            switch (decision.Answer)
            {
                case ApprovalAnswer.Always:
                    trusted.Add(fingerprint);
                    WriteTrust(trusted);
                    return true;
                case ApprovalAnswer.Yes:
                    return true;
                default:
                    return Refuse(server, "not approved");
            }
        }

        static bool Refuse(McpServerConnection server, string reason)
        {
            server.Problem = reason;
            server.State = McpServerState.NotApproved;
            return false;
        }

        /// <summary>The repository, the name and every setting: a changed definition needs a new approval.</summary>
        string Fingerprint(McpServerConnection server)
        {
            var text = PathUtil.Normalize(_root).ToLowerInvariant() + "\n" + server.Name + "\n" + JsonSerializer.Serialize(server.Options, NexaConfig.JsonOptions);
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("x2")));
        }

        HashSet<string> ReadTrust()
        {
            try
            {
                if (File.Exists(TrustFile) && JsonNode.Parse(File.ReadAllText(TrustFile)) is JsonArray array)
                {
                    return new HashSet<string>(array.Select(McpClient.Str).Where(s => s is not null).Select(s => s!), StringComparer.Ordinal);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
            }

            return new HashSet<string>(StringComparer.Ordinal);
        }

        void WriteTrust(HashSet<string> trusted)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TrustFile)!);
                var array = new JsonArray();
                foreach (var entry in trusted.OrderBy(s => s, StringComparer.Ordinal)) array.Add(entry);
                File.WriteAllText(TrustFile, array.ToJsonString(), new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not remembered; the user is asked again next time.
            }
        }

        /// <summary>"server_tool" names, made safe for OpenAI-style APIs (letters, digits, _ and -, at most 64).</summary>
        void Rebuild()
        {
            var tools = new List<ITool>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var server in _servers.Where(s => s.State == McpServerState.Connected))
            {
                foreach (var info in server.Tools)
                {
                    var name = ToolName(server.Name, info.Name);
                    for (int i = 2; !names.Add(name); i++) name = ToolName(server.Name, info.Name, "_" + i);
                    tools.Add(new McpTool(name, server, info));
                }
            }

            Volatile.Write(ref _tools, tools);
        }

        public static string ToolName(string server, string tool, string suffix = "")
        {
            static string Safe(string s) => Regex.Replace(s, "[^A-Za-z0-9_-]", "_");
            var name = Safe(server) + "_" + Safe(tool);
            if (name.Length + suffix.Length > 64) name = name.Substring(0, 64 - suffix.Length);
            return name + suffix;
        }

        public void Dispose()
        {
            foreach (var server in _servers) server.Dispose();
        }
    }
}
