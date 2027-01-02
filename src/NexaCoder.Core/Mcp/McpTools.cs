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
        readonly Func<string,bool>? _mayInspectCatalog;

        public McpServerConnection(string name, McpServerOptions options, string root, Func<McpServerConnection, IMcpTransport>? transportFactory = null,Func<string,bool>? mayInspectCatalog=null)
        {
            Name = name;
            Options = options;
            _root = root;
            _mayInspectCatalog=mayInspectCatalog;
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

        internal McpClient? ContextClient => IsConnected ? _client : null;
        public string ContextStatus => !IsConnected || !(_client?.SupportsResources == true || _client?.SupportsPrompts == true) ? "" :
            "Resources: " + (_client?.SupportsResources == true ? "preview" : "not declared") +
            "; prompts: " + (_client?.SupportsPrompts == true ? "preview" : "not declared") + "; elicitation: disabled";

        public string AuthoringStatus => IsConnected ? _authoring : "";
        string _authoring = "";

        public McpAuthoringCatalog? AuthoringCatalog => IsConnected ? Volatile.Read(ref _catalog) : null;
        McpAuthoringCatalog? _catalog;
        int _catalogGeneration;
        readonly object _catalogGate=new();
        int InvalidateCatalog()
        {
            lock(_catalogGate)
            {
                int generation=Interlocked.Increment(ref _catalogGeneration);
                Volatile.Write(ref _catalog,null);
                _authoring="";
                return generation;
            }
        }

        // Catalog discovery remains restricted to the exact owner-enabled local built-in server.
        // A third-party readOnlyHint alone never triggers a call.
        async Task<(string Status,McpAuthoringCatalog? Catalog)> InspectAuthoringAsync(McpClient client, IReadOnlyList<McpToolInfo> tools, TimeSpan timeout, CancellationToken token)
        {
            if (Options.BuiltIn == null) return ("",null);
            bool Has(string name) => tools.Any(t => t.Name == name && t.ReadOnlyHint);
            if (!Has("authoring_catalog") || Options.Url != null)
            {
                if (Has("emu_nodes") && Has("emu_check")) return ("Workflow · emu_nodes → emu_check",null);
                if (Has("sim_guide") && Has("sim_check")) return ("SECS scenario · sim_guide → sim_check",null);
                return ("",null);
            }
            const string unavailable="Scenario guide unavailable";
            if(_mayInspectCatalog?.Invoke("authoring_catalog")==false)return (unavailable,null);
            try
            {
                var answer=await client.CallToolAsync("authoring_catalog",new JsonObject(),timeout,token).ConfigureAwait(false);
                if(answer.IsError||answer.Text.Length>16384)return (unavailable,null);
                var root=AuthoringValidation.Object(answer.Text,16384);
                McpAuthoringCatalog? catalog=null;
                string v2Failure="";
                if(root.ContainsKey("schema"))
                {
                    try {catalog=McpAuthoringCatalog.Parse(answer.Text,tools);}
                    catch(ArgumentException){v2Failure=" (v2 catalog unavailable; legacy discovery only)";}
                }
                // Preserve v1 UI and agent hint during the additive contract transition. No silent downgrade of a malformed v2 contract.
                if(Name!=BuiltInMcpRegistry.TestBench||root["version"]?.ToJsonString()!="1"||root["skills"] is not JsonArray skills)
                    return (catalog==null?unavailable:$"{catalog.Skills.Count} authoring skills",catalog);
                if(skills.Count==0)return ("No authoring skills",catalog);
                foreach(var item in skills.OfType<JsonObject>())
                {
                    if(McpClient.Str(item["skillId"])!="testbench-scenario" ||
                        McpClient.Str(item["artifactKind"])!="scenario" ||
                        McpClient.Str(item["format"])!="nexa-scenario/0.1" ||
                        McpClient.Str(item["guideTool"])!="tb_authoring_guide" ||
                        McpClient.Str(item["checkTool"])!="tb_validate_draft" ||
                        !Has("tb_authoring_guide")||!Has("tb_validate_draft"))continue;
                    var version=McpClient.Str(item["version"]);
                    if(version==null||!Regex.IsMatch(version,@"\A[0-9]{1,4}(\.[0-9]{1,4}){1,3}\z"))return (unavailable,null);
                    return ($"TestBench scenario v{version} · tb_authoring_guide → tb_validate_draft"+v2Failure,catalog);
                }
                return (catalog==null?unavailable:$"{catalog.Skills.Count} authoring skills",catalog);
            }
            catch(Exception ex) when(ex is JsonException or McpException or InvalidOperationException or ArgumentException or IOException)
            {return (unavailable,null);}
        }

        // Explicit generic authoring broker, read-only foundation. Never reconnect or reissue a bound capability.
        // Existing domain tool execution remains unchanged until the owner API provides full revision-safe mutation receipts.
        public Task<ToolResult> InvokeAuthoringAsync(McpAuthoringCapability capability,JsonObject arguments,ToolContext context,CancellationToken cancellationToken,McpArtifactRef? artifact=null)
            => InvokeAuthoringAsync(capability,arguments,context,cancellationToken,artifact,null);
        public async Task<ToolResult> InvokeAuthoringAsync(McpAuthoringCapability capability,JsonObject arguments,ToolContext context,CancellationToken cancellationToken,McpArtifactRef? artifact,Func<bool>? sourceCurrent)
        {
            var catalog=AuthoringCatalog;var client=_client;int generation=Volatile.Read(ref _catalogGeneration);
            bool Current()
            {
                if(catalog==null||client==null||!ReferenceEquals(catalog,AuthoringCatalog)||!ReferenceEquals(client,_client)||
                    generation!=Volatile.Read(ref _catalogGeneration)||!Options.Enabled||Options.BuiltIn==null||Options.Url!=null||
                    (capability.Tool=="tb_debug_inspect"&&!LocalObservationAllowed)||
                    State!=McpServerState.Connected||!client.IsConnected)return false;
                return catalog.Skills.Any(s=>s.Capabilities.Any(c=>ReferenceEquals(c,capability))) &&
                       Tools.Count(t=>capability.Matches(t))==1;
            }
            if(!Current()||!string.Equals(PathUtil.Normalize(_root),PathUtil.Normalize(context.Root),StringComparison.OrdinalIgnoreCase) ||
                context.Permissions.Evaluate(PermissionEngine.McpStartAction,Name)==PermissionEffect.Deny)
                return ToolResult.Error("Authoring capability is unavailable or stale; refresh the owner connection.");
            var args=(JsonObject)arguments.DeepClone();
            if(!capability.Accepts(args))return ToolResult.Error("Invalid authoring arguments.");
            if(capability.RequiresExactRevision)
            {
                // A declaration does not establish revision binding. The request must carry the matching exact digest.
                if(artifact==null||!catalog!.Skills.Any(s=>s.Capabilities.Any(c=>ReferenceEquals(c,capability))&&s.ArtifactKind==artifact.ArtifactKind&&s.Formats.Contains(artifact.Format))||
                    McpClient.Str(args["sourceRevision"])!=artifact.Revision)
                    return ToolResult.Error("An exact artifact source revision is required by this capability.");
            }
            var preview=args.ToJsonString(new JsonSerializerOptions{WriteIndented=true});
            if(capability.RequiresFreshConfirmation&&preview.Length>2000)return ToolResult.Error("Complete authoring approval preview exceeds the limit.");
            if(preview.Length>2000)preview=preview.Substring(0,2000)+"\n...";
            var permission=await context.Permissions.RequestAsync(new PermissionRequest(PermissionEngine.McpAction,
                Name+"/"+capability.Tool,$"Call {capability.Tool} of MCP server {Name}",preview){EveryTime=capability.RequiresFreshConfirmation},cancellationToken).ConfigureAwait(false);
            if(!permission.Allowed)return ToolResult.Error(permission.Reason??"Not allowed.");
            if(!Current()||context.Permissions.Evaluate(PermissionEngine.McpAction,Name+"/"+capability.Tool)==PermissionEffect.Deny)
                return ToolResult.Error("Authoring capability changed while approval was pending; refresh before calling.");
            if(sourceCurrent!=null&&!sourceCurrent())return ToolResult.Error("Source changed while approval was pending; read evidence again.");
            try
            {
                var result=await client!.CallToolAsync(capability.Tool,args,TimeSpan.FromSeconds(Math.Max(1,Options.TimeoutSeconds)),cancellationToken).ConfigureAwait(false);
                if(!Current())return ToolResult.Error("Authoring response belongs to an expired connection or tool catalog.");
                if(result.IsError)return ToolResult.Error(result.Text);
                return capability.AcceptsReceipt(result.Text)?ToolResult.Ok(result.Text):ToolResult.Error("Invalid authoring receipt; no result verified.");
            }
            catch(McpException e){return ToolResult.Error($"MCP server {Name}: {e.Message}");}
        }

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
                InvalidateCatalog();
                _client?.Dispose();
                _client = null;
                State = McpServerState.Starting;
                McpClient? client = null;
                try
                {
                    client = new McpClient(_transportFactory(this));
                    var timeout = TimeSpan.FromSeconds(Math.Max(1, Options.StartupTimeoutSeconds));
                    await client.InitializeAsync(ClientVersion, timeout, cancellationToken).ConfigureAwait(false);
                    var tools = !client.ShouldListTools
                        ? Array.Empty<McpToolInfo>() : Filter(await client.ListToolsAsync(timeout, cancellationToken).ConfigureAwait(false));
                    var inspection = await InspectAuthoringAsync(client, tools, timeout, cancellationToken).ConfigureAwait(false);
                    _authoring = inspection.Status;
                    Volatile.Write(ref _catalog,inspection.Catalog);
                    if (client.ShouldListTools) client.ToolsChanged += () => _ = RefreshToolsAsync(client);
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
                InvalidateCatalog();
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

        internal bool LocalObservationAllowed => Options.BuiltIn!=null && Name.Equals(BuiltInMcpRegistry.TestBench,StringComparison.OrdinalIgnoreCase) &&
            Options.Enabled && Options.Url==null && Options.Args.Contains("--allow-local-run",StringComparer.Ordinal) && Options.Tools.Contains("tb_debug_inspect",StringComparer.OrdinalIgnoreCase);
        // An owner runtime scope must never survive a reconnect or an approval wait spanning a catalog generation.
        internal int CurrentGeneration=>Volatile.Read(ref _catalogGeneration);
        internal async Task<McpCallResult> CallCurrentAsync(string tool,JsonObject args,int generation,CancellationToken token)
        {
            var client=_client;
            bool Current()=>client!=null && ReferenceEquals(client,_client) && generation==CurrentGeneration && IsConnected && LocalObservationAllowed;
            if(!Current())throw new McpException("Owner runtime connection is unavailable or stale; no request was sent.");
            var result=await client!.CallToolAsync(tool,args,TimeSpan.FromSeconds(Math.Max(1,Options.TimeoutSeconds)),token).ConfigureAwait(false);
            if(!Current())throw new McpException("Owner runtime connection changed; outcome unknown, do not repeat.");
            return result;
        }

        IReadOnlyList<McpToolInfo> Filter(List<McpToolInfo> tools)
        {
            bool testBench=Options.BuiltIn!=null && Name.Equals(BuiltInMcpRegistry.TestBench,StringComparison.OrdinalIgnoreCase);
            return tools.Where(t=>(Options.Tools.Count==0 || Options.Tools.Contains(t.Name,StringComparer.OrdinalIgnoreCase)) &&
                (!testBench || !new[]{"tb_spec_review","tb_coverage_plan","tb_document_review","tb_debug_inspect"}.Contains(t.Name,StringComparer.OrdinalIgnoreCase) || t.ReadOnlyHint) &&
                (!testBench || !t.Name.Equals("tb_debug_inspect",StringComparison.OrdinalIgnoreCase) || LocalObservationAllowed)).ToList();
        }

        async Task RefreshToolsAsync(McpClient client)
        {
            if (!client.ShouldListTools || !ReferenceEquals(client,_client)) return;
            int generation=InvalidateCatalog();
            try
            {
                var tools = Filter(await client.ListToolsAsync(TimeSpan.FromSeconds(Math.Max(1, Options.StartupTimeoutSeconds)), CancellationToken.None).ConfigureAwait(false));
                var status = await InspectAuthoringAsync(client, tools, TimeSpan.FromSeconds(Math.Max(1, Options.StartupTimeoutSeconds)), CancellationToken.None).ConfigureAwait(false);
                lock(_catalogGate)
                {
                    if (!ReferenceEquals(client, _client) || generation!=Volatile.Read(ref _catalogGeneration)) return;
                    _authoring = status.Status;
                    Volatile.Write(ref _tools, tools);
                    Volatile.Write(ref _catalog,status.Catalog);
                }
                ToolsChanged?.Invoke();
            }
            catch (Exception ex) when (ex is McpException or IOException or InvalidOperationException or OperationCanceledException or System.Net.Http.HttpRequestException)
            {
                // Keep the old list; a call of a removed tool reports the server's error.
            }
        }

        /// <summary>Calls a tool; a server that has exited since is started again once.</summary>
        public async Task<McpCallResult> CallAsync(string tool, JsonObject arguments, CancellationToken cancellationToken,Action<string>? progress=null)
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

            return await client.CallToolAsync(tool, arguments, TimeSpan.FromSeconds(Math.Max(1, Options.TimeoutSeconds)), cancellationToken,progress).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _disposed = true;
            InvalidateCatalog();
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
            if (IsBuiltInTestBench && server.AuthoringStatus.StartsWith("TestBench scenario v", StringComparison.Ordinal)
                && info.Name is "tb_profiles" or "tb_validate_draft" or "tb_authoring_guide" or "tb_create_draft")
                Description += $" For scenario authoring, read {McpManager.ToolName(server.Name, "tb_authoring_guide")} first, then check each candidate with {McpManager.ToolName(server.Name, "tb_validate_draft")}. Check valid and workflowValid separately from execution.";
            if (IsTestBenchRetest) Description += " Separate operator confirmation and reset acknowledgement are required. Never resend on unknown state.";
            if (IsTestBenchRunStart) Description += " A group-derived case requires a matching group preview, reset acknowledgement and separate operator confirmation. Never resend on unknown state.";
            Parameters = CleanSchema(info.InputSchema);
        }

        public string Name { get; }

        public string Description { get; }

        public JsonObject Parameters { get; }

        /// <summary>The server's readOnlyHint: such tools are offered in plan mode too (and still ask before running).</summary>
        public bool IsReadOnly => _info.ReadOnlyHint && !(IsBuiltInTestBench &&
            (_info.Name is "tb_create_draft" or "tb_label_case" or "tb_run_cancel" or "tb_debug_control" or "tb_debug_write" || IsTestBenchRunStart || IsTestBenchRetest));

        bool IsBuiltInTestBench => _server.Options.BuiltIn is not null &&
            _server.Name.Equals(BuiltInMcpRegistry.TestBench, StringComparison.OrdinalIgnoreCase);

        bool IsTestBenchRunStart => IsBuiltInTestBench && _info.Name.Equals("tb_run_start", StringComparison.OrdinalIgnoreCase);

        bool IsTestBenchRetest => IsBuiltInTestBench && _info.Name.Equals("tb_run_retest", StringComparison.OrdinalIgnoreCase);

        bool LocalRunEnabled => _server.Options.Args.Contains("--allow-local-run", StringComparer.Ordinal) &&
            _server.Options.Tools.Contains(_info.Name, StringComparer.OrdinalIgnoreCase);

        static bool TrueFlag(JsonObject arguments, string name) =>
            arguments[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

        static readonly string[] GroupPlanFields = { "group", "ungrouped", "planFingerprint", "skipScenarioIds" };

        static bool HasGroupPlanFields(JsonObject arguments) =>
            arguments.Any(pair => GroupPlanFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase));

        static bool TextValue(JsonNode? node, out string text)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var result) && !string.IsNullOrWhiteSpace(result))
            {
                text = result!;
                return true;
            }
            text = "";
            return false;
        }

        // Only the TestBench server can verify the remembered same-session preview and exact scenario binding.
        // The client rejects partial/ambiguous group requests before prompting, including misspelled group field casing.
        static bool ValidGroupPlanArguments(JsonObject arguments)
        {
            if (arguments.Any(pair => GroupPlanFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) &&
                                      !GroupPlanFields.Contains(pair.Key, StringComparer.Ordinal)))
                return false;
            var named = arguments.ContainsKey("group");
            var ungrouped = arguments.ContainsKey("ungrouped");
            if (named == ungrouped || (named ? !TextValue(arguments["group"], out _) : !TrueFlag(arguments, "ungrouped")))
                return false;
            if (!TextValue(arguments["scenario"], out _) ||
                !TextValue(arguments["planFingerprint"], out var fingerprint) || fingerprint.Length != 64 ||
                !fingerprint.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
            if (arguments.ContainsKey("skipScenarioIds"))
            {
                if (arguments["skipScenarioIds"] is not JsonArray skips) return false;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in skips)
                    if (!TextValue(item, out var id) || !ids.Add(id)) return false;
            }
            return true;
        }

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
            // Local-run opt-in is separate from approval of each retest or group-derived case.
            // Keep legacy single-case starts on their existing permission path if no group fields are supplied.
            var retest = IsTestBenchRetest;
            var inspection=IsBuiltInTestBench && _info.Name=="tb_debug_inspect";
            bool observationFlag=false;
            if(IsTestBenchRunStart && args.Raw.ContainsKey("observeSecsMetadata") &&
               (args.Raw["observeSecsMetadata"] is not JsonValue observed || !observed.TryGetValue<bool>(out observationFlag)))
                return ToolResult.Error("observeSecsMetadata must be boolean.");
            int observationGeneration=_server.CurrentGeneration;
            var grouped = (IsTestBenchRunStart || retest) && HasGroupPlanFields(args.Raw);
            var debugWrite = IsBuiltInTestBench && _info.Name == "tb_debug_write";
            var label = IsBuiltInTestBench && _info.Name == "tb_label_case";
            if (label && !TrueFlag(args.Raw,"confirm")) return ToolResult.Error("Confirm the local label simulation first.");
            var freshApproval = retest || grouped || debugWrite || label || observationFlag;
            // Freeze the exact arguments presented for approval before awaiting the operator.
            var arguments = freshApproval || inspection ? (JsonObject)args.Raw.DeepClone() : args.Raw;
            if((observationFlag||inspection)&&!_server.LocalObservationAllowed)
                return ToolResult.Error("Owner SECS observation is not enabled for this isolated connection.");
            if(observationFlag && (!TrueFlag(arguments,"confirm") || !TextValue(arguments["profileRevision"],out var revision) ||
                revision.Length!=64 || !revision.All(c=>c>='0'&&c<='9'||c>='a'&&c<='f')))
                return ToolResult.Error("SECS observation requires explicit confirmation and an exact profile revision.");
            if (freshApproval && !LocalRunEnabled)
                return ToolResult.Error("Local TestBench runs are not enabled in the owner's settings.");
            if (grouped && !ValidGroupPlanArguments(arguments))
                return ToolResult.Error("Group-derived execution requires exactly one group or ungrouped=true, an exact scenario, a 64-character lowercase hexadecimal planFingerprint and an optional valid skipScenarioIds array. Preview the group first.");
            if (debugWrite && !TrueFlag(arguments,"confirm")) return ToolResult.Error("Explicit confirmation is required for debug writes.");
            if ((retest || grouped) && (!TrueFlag(arguments, "confirm") || !TrueFlag(arguments, "resetConfirmed")))
                return ToolResult.Error("TestBench retest or group-derived execution requires confirm=true and resetConfirmed=true after the operator confirms the local test state was reset.");

            var preview = arguments.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n");
            if (freshApproval && preview.Length > 2000)
                return ToolResult.Error("TestBench execution arguments are too long for complete approval. Shorten the arguments.");
            if (preview.Length > 2000) preview = preview.Substring(0, 2000) + "\n...";
            var title = grouped ? (retest ? "Retest the selected local TestBench group case after confirming the test state was reset" : "Start the selected local TestBench group case after confirming the test state was reset")
                : retest ? "Start a new local TestBench retest after confirming the test state was reset"
                : observationFlag ? "Start the expressly approved isolated TestBench run with read-only SECS metadata observation"
                : $"Call {_info.Name} of MCP server {_server.Name}";
            var permission = await context.Permissions.RequestAsync(
                new PermissionRequest(PermissionEngine.McpAction, $"{_server.Name}/{_info.Name}", title, preview) { EveryTime = freshApproval },
                cancellationToken).ConfigureAwait(false);
            if (!permission.Allowed) return ToolResult.Error(permission.Reason ?? "Not allowed.");
            if (freshApproval && !LocalRunEnabled)
                return ToolResult.Error("Local TestBench runs are no longer enabled in the owner's settings.");

            try
            {
                var result = observationFlag||inspection
                    ? await _server.CallCurrentAsync(_info.Name,arguments,observationGeneration,cancellationToken).ConfigureAwait(false)
                    : await _server.CallAsync(_info.Name, arguments, cancellationToken).ConfigureAwait(false);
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
                .Select(p => new McpServerConnection(p.Key, p.Value, root, transportFactory,tool=>
                    new PermissionEngine(_config.Permissions,null,_config.AutoApprove,_config.DefaultPermissions,_config.RequireOsIsolation,_config.OwnerConfigPaths)
                        .Evaluate(PermissionEngine.McpAction,p.Key+"/"+tool)!=PermissionEffect.Deny))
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
        /// <summary>Returns all matching live skills; callers must resolve ambiguity rather than selecting the first server.</summary>
        public IReadOnlyList<(McpServerConnection Server,McpAuthoringSkill Skill)> FindAuthoringSkills(string artifactKind,string format,string? serverName=null)
        {
            AuthoringValidation.Id(artifactKind);AuthoringValidation.Format(format);
            var matches=new List<(McpServerConnection,McpAuthoringSkill)>();
            foreach(var server in _servers)
            {
                if(serverName!=null&&!server.Name.Equals(serverName,StringComparison.OrdinalIgnoreCase))continue;
                var catalog=server.AuthoringCatalog;
                if(catalog==null)continue;
                matches.AddRange(catalog.Skills.Where(s=>s.ArtifactKind==artifactKind&&s.Formats.Contains(format)).Select(s=>(server,s)));
            }
            return matches.AsReadOnly();
        }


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
            var permissions = new PermissionEngine(_config.Permissions, prompt, _config.AutoApprove, _config.DefaultPermissions, _config.RequireOsIsolation, _config.OwnerConfigPaths);
            var effect = permissions.Evaluate(PermissionEngine.McpStartAction, server.Name);
            if (effect == PermissionEffect.Deny)
            {
                return Refuse(server, permissions.IsolationBlocks(PermissionEngine.McpStartAction) ? PermissionEngine.IsolationUnavailableReason : "blocked by a permission rule (mcp_start)");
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
                    // Evidence-bound owner previews are invoked only through the generic broker, never as raw model-supplied evidence.
                    if(server.Options.BuiltIn!=null && server.Name.Equals(BuiltInMcpRegistry.TestBench,StringComparison.OrdinalIgnoreCase) && info.Name=="tb_document_review")continue;
                    if(server.AuthoringCatalog?.Skills.SelectMany(s=>s.Capabilities).Any(c=>c.Matches(info) &&
                        (string?)c.RequestSchema["properties"]?["evidence"]?["type"]=="string" &&
                        c.RequestSchema["required"] is JsonArray required && required.Any(x=>(string?)x=="evidence"))==true)continue;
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

        /// <summary>Operator-only preview. Never offers these actions to the model or starts a disconnected server.</summary>
        public async Task<string> PreviewContextAsync(McpContextCommand command, CancellationToken token)
        {
            McpContextCommand.Validate(command.Method,command.Parameters);
            var server=Find(command.Server) ?? throw new McpException("MCP server not found.");
            var client=server.ContextClient ?? throw new McpException("MCP server is not connected. Start it explicitly using /mcp start.");
            if (!(command.Method.StartsWith("resources/",StringComparison.Ordinal) ? client.SupportsResources : client.SupportsPrompts))
                throw new McpException("The server did not declare this capability.");
            var parameters=command.Parameters?.DeepClone() as JsonObject;
            var permissions=new PermissionEngine(_config.Permissions,_prompt,_config.AutoApprove,_config.DefaultPermissions,_config.RequireOsIsolation,_config.OwnerConfigPaths);
            if (permissions.Evaluate(PermissionEngine.McpStartAction,server.Name)==PermissionEffect.Deny)
                throw new McpException(permissions.IsolationBlocks(PermissionEngine.McpStartAction) ? PermissionEngine.IsolationUnavailableReason : "MCP server is blocked by its start permission.");
            var permission=await permissions.RequestAsync(
                new PermissionRequest(PermissionEngine.McpAction,server.Name+"/"+command.Method,
                    $"Preview {command.Method} from MCP server {server.Name}? Arguments will be sent to that server. Do not send secrets.",
                    parameters?.ToJsonString() ?? "(no arguments)") { EveryTime=true },token).ConfigureAwait(false);
            if (!permission.Allowed) throw new McpException(permission.Reason ?? "MCP preview not approved.");
            if (_config.RequireOsIsolation) throw new McpException(PermissionEngine.IsolationUnavailableReason);
            if (!ReferenceEquals(client,server.ContextClient) ||
                permissions.Evaluate(PermissionEngine.McpStartAction,server.Name)==PermissionEffect.Deny)
                throw new McpException("MCP connection changed after approval; retry explicitly.");
            return await client.PreviewContextAsync(command.Method,parameters,TimeSpan.FromSeconds(Math.Max(1,server.Options.TimeoutSeconds)),token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            foreach (var server in _servers) server.Dispose();
        }
    }
}
