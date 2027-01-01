using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Core.Mcp
{
    public sealed class McpException : Exception
    {
        public McpException(string message, Exception? inner = null)
            : base(message, inner)
        {
        }
    }

    /// <summary>Carries JSON-RPC messages to and from one MCP server.</summary>
    public interface IMcpTransport : IDisposable
    {
        Task StartAsync(CancellationToken cancellationToken);

        Task SendAsync(JsonObject message, CancellationToken cancellationToken);

        /// <summary>The next message from the server, or null once the connection has closed.</summary>
        Task<JsonObject?> ReceiveAsync(CancellationToken cancellationToken);

        /// <summary>The protocol version agreed in initialize (HTTP sends it as a header).</summary>
        string? ProtocolVersion { get; set; }

        /// <summary>What is known about a failure: the server's last stderr lines, its exit code.</summary>
        string Diagnostics { get; }
    }

    /// <summary>A queue that a reader awaits; completing it wakes the reader with null.</summary>
    public sealed class AsyncQueue<T>
        where T : class
    {
        readonly ConcurrentQueue<T> _items = new();
        readonly SemaphoreSlim _available = new(0);
        volatile bool _completed;

        public void Enqueue(T item)
        {
            if (_completed) return;
            _items.Enqueue(item);
            _available.Release();
        }

        public void Complete()
        {
            if (_completed) return;
            _completed = true;
            _available.Release();
        }

        public async Task<T?> DequeueAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (_items.TryDequeue(out var item)) return item;
                if (_completed)
                {
                    _available.Release(); // wake any other reader too
                    return null;
                }

                await _available.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public sealed record McpToolInfo(string Name, string? Title, string Description, JsonObject InputSchema, bool ReadOnlyHint);

    public sealed record McpCallResult(string Text, bool IsError);

    /// <summary>
    /// A minimal MCP client (JSON-RPC 2.0): initialize, tools/list, tools/call; it answers ping and
    /// reports tools/list_changed. No SDK, so it builds on .NET Framework 4.8 without new packages.
    /// </summary>
    public sealed partial class McpClient : IDisposable
    {
        public const string LatestProtocolVersion = "2025-06-18";

        public static readonly IReadOnlyList<string> SupportedProtocolVersions = new[] { "2025-06-18", "2025-03-26", "2024-11-05" };

        readonly IMcpTransport _transport;
        readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
        readonly CancellationTokenSource _closing = new();
        long _nextId;
        Task? _readLoop;
        volatile bool _connected;

        public McpClient(IMcpTransport transport) => _transport = transport;

        public bool IsConnected => _connected;

        public string? ServerName { get; private set; }

        public string? ServerVersion { get; private set; }

        public string? ProtocolVersion { get; private set; }

        /// <summary>Usage notes the server sent in its initialize result.</summary>
        public string? Instructions { get; private set; }

        /// <summary>Why the connection closed, when it did.</summary>
        public string? CloseReason { get; private set; }

        /// <summary>Raised on the reader thread when the server says its tool list changed.</summary>
        public event Action? ToolsChanged;

        public async Task InitializeAsync(string clientVersion, TimeSpan timeout, CancellationToken cancellationToken)
        {
            await _transport.StartAsync(cancellationToken).ConfigureAwait(false);
            _connected = true;
            _readLoop = Task.Run(ReadLoopAsync);

            var result = await RequestAsync(
                "initialize",
                new JsonObject
                {
                    ["protocolVersion"] = LatestProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "NexaCoder", ["version"] = clientVersion },
                },
                timeout,
                cancellationToken).ConfigureAwait(false);

            var version = Str(result["protocolVersion"]);
            if (version is null || !SupportedProtocolVersions.Contains(version))
            {
                throw new McpException($"the server uses MCP protocol version {version ?? "(none)"}; NexaCoder supports {string.Join(", ", SupportedProtocolVersions)}");
            }

            SupportsResources = result["capabilities"] is JsonObject caps && caps["resources"] is JsonObject;
            SupportsPrompts = result["capabilities"] is JsonObject caps2 && caps2["prompts"] is JsonObject;
            DeclaresTools = result["capabilities"] is JsonObject caps3 && caps3["tools"] is JsonObject;
            ProtocolVersion = version;
            _transport.ProtocolVersion = version;
            if (result["serverInfo"] is JsonObject info)
            {
                ServerName = Str(info["name"]);
                ServerVersion = Str(info["version"]);
            }

            Instructions = Str(result["instructions"]);
            await NotifyAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
        }

        public async Task<List<McpToolInfo>> ListToolsAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            var tools = new List<McpToolInfo>();
            string? cursor = null;
            for (int page = 0; page < 100; page++)
            {
                var parameters = cursor is null ? null : new JsonObject { ["cursor"] = cursor };
                var result = await RequestAsync("tools/list", parameters, timeout, cancellationToken).ConfigureAwait(false);
                if (result["tools"] is JsonArray array)
                {
                    foreach (var node in array.OfType<JsonObject>())
                    {
                        var name = Str(node["name"]);
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        var schema = node["inputSchema"] is JsonObject s ? (JsonObject)s.DeepClone() : new JsonObject();
                        bool readOnly = node["annotations"] is JsonObject annotations && annotations["readOnlyHint"] is JsonValue hint
                                        && hint.TryGetValue<bool>(out var value) && value;
                        tools.Add(new McpToolInfo(name!, Str(node["title"]), Str(node["description"]) ?? "", schema, readOnly));
                    }
                }

                cursor = Str(result["nextCursor"]);
                if (string.IsNullOrEmpty(cursor)) break;
            }

            return tools;
        }

        readonly ConcurrentDictionary<string,Action<string>> _progress=new();

        public async Task<McpCallResult> CallToolAsync(string name, JsonObject arguments, TimeSpan timeout,
            CancellationToken cancellationToken,Action<string>? progress=null)
        {
            var parameters=new JsonObject { ["name"]=name,["arguments"]=arguments.DeepClone() };
            string key=Guid.NewGuid().ToString("N");
            if (progress!=null)
            {
                parameters["_meta"]=new JsonObject { ["progressToken"]=key };
                _progress[key]=progress;
            }
            try
            {
                var result=await RequestAsync("tools/call",parameters,timeout,cancellationToken).ConfigureAwait(false);
                bool isError=result["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var e) && e;
                return new McpCallResult(FormatContent(result),isError);
            }
            finally { if (progress!=null) _progress.TryRemove(key,out _); }
        }
        /// <summary>Text for the model: text blocks as they are, other blocks described in one line.</summary>
        public static string FormatContent(JsonObject result)
        {
            var parts = new List<string>();
            if (result["content"] is JsonArray content)
            {
                foreach (var block in content.OfType<JsonObject>())
                {
                    var type = Str(block["type"]);
                    switch (type)
                    {
                        case "text":
                            parts.Add(Str(block["text"]) ?? "");
                            break;
                        case "image" or "audio":
                            var data = Str(block["data"]) ?? "";
                            parts.Add($"[{type} {Str(block["mimeType"]) ?? ""}, {data.Length * 3 / 4:N0} bytes: not shown]");
                            break;
                        case "resource":
                            var resource = block["resource"] as JsonObject;
                            var uri = Str(resource?["uri"]) ?? "";
                            var text = Str(resource?["text"]);
                            parts.Add(text is null ? $"[resource {uri}: binary, not shown]" : $"[resource {uri}]\n{text}");
                            break;
                        case "resource_link":
                            parts.Add($"[link {Str(block["name"]) ?? ""}: {Str(block["uri"]) ?? ""}]");
                            break;
                        default:
                            parts.Add(block.ToJsonString());
                            break;
                    }
                }
            }

            if (parts.Count == 0 && result["structuredContent"] is JsonNode structured) parts.Add(structured.ToJsonString());
            return parts.Count == 0 ? "(no output)" : string.Join("\n", parts);
        }

        public async Task<JsonObject> RequestAsync(string method, JsonObject? parameters, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!_connected) throw new McpException("not connected" + (CloseReason is null ? "" : ": " + CloseReason));
            long id = Interlocked.Increment(ref _nextId);
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null) message["params"] = parameters;
            var response = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = response;

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            limit.CancelAfter(timeout);
            JsonObject reply;
            try
            {
                using (limit.Token.Register(() => response.TrySetCanceled()))
                {
                    await _transport.SendAsync(message, limit.Token).ConfigureAwait(false);
                    reply = await response.Task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!_closing.IsCancellationRequested)
            {
                // Tell the server to stop working on it; it may not listen, and that is fine.
                _ = NotifyQuietlyAsync("notifications/cancelled", new JsonObject { ["requestId"] = id, ["reason"] = "cancelled by the client" });
                cancellationToken.ThrowIfCancellationRequested();
                throw new McpException($"{method} got no answer within {timeout.TotalSeconds:0} seconds");
            }
            catch (OperationCanceledException)
            {
                throw new McpException("the connection closed" + (CloseReason is null ? "" : ": " + CloseReason));
            }
            catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException or InvalidOperationException or System.Net.Http.HttpRequestException)
            {
                throw new McpException(ex.Message + Suffix(_transport.Diagnostics), ex);
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }

            if (reply["error"] is JsonObject error)
            {
                throw new McpException($"{method} failed: {Str(error["message"]) ?? "unknown error"} (code {error["code"]?.ToJsonString() ?? "?"})");
            }

            return reply["result"] as JsonObject ?? new JsonObject();
        }

        public Task NotifyAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (parameters is not null) message["params"] = parameters;
            return _transport.SendAsync(message, cancellationToken);
        }

        async Task NotifyQuietlyAsync(string method, JsonObject parameters)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await NotifyAsync(method, parameters, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is McpException or OperationCanceledException or System.IO.IOException or ObjectDisposedException or InvalidOperationException or System.Net.Http.HttpRequestException)
            {
            }
        }

        async Task ReadLoopAsync()
        {
            try
            {
                while (true)
                {
                    var message = await _transport.ReceiveAsync(_closing.Token).ConfigureAwait(false);
                    if (message is null) break;
                    Dispatch(message);
                }

                CloseReason ??= "the server closed the connection" + Suffix(_transport.Diagnostics);
            }
            catch (OperationCanceledException)
            {
                CloseReason ??= "closed by NexaCoder";
            }
            catch (Exception ex)
            {
                CloseReason ??= ex.Message + Suffix(_transport.Diagnostics);
            }
            finally
            {
                _connected = false;
                foreach (var pending in _pending.Values) pending.TrySetException(new McpException("the connection closed: " + CloseReason));
            }
        }

        /// <summary>A string value, or null for anything else: servers are not trusted to send the right types.</summary>
        public static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        static string Suffix(string diagnostics) => diagnostics.Length == 0 ? "" : " (" + diagnostics + ")";

        void Dispatch(JsonObject message)
        {
            var id = message["id"];
            var method = Str(message["method"]);
            if (method is not null)
            {
                if (id is null)
                {
                    if (method == "notifications/tools/list_changed" && ShouldListTools) ToolsChanged?.Invoke();
                    if (method=="notifications/progress" && message["params"] is JsonObject p &&
                        Str(p["progressToken"]) is string key && Str(p["message"]) is string update &&
                        _progress.TryGetValue(key,out var report))
                    {
                        try { report(update); }
                        catch (Exception) { /* An observer cannot terminate the MCP read loop. */ }
                    }
                    return;
                }

                // A request from the server. NexaCoder declares no client capabilities, so only ping is answered.
                var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
                if (method == "ping") reply["result"] = new JsonObject();
                else reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = method == "elicitation/create" ? "Elicitation is disabled: no user data or URL will be forwarded." : "Method not found" };
                _ = SendQuietlyAsync(reply);
                return;
            }

            if (id is not null && long.TryParse(id.ToJsonString().Trim('"'), out var number) && _pending.TryGetValue(number, out var pending))
            {
                pending.TrySetResult(message);
            }
        }

        async Task SendQuietlyAsync(JsonObject message)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _transport.SendAsync(message, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is McpException or OperationCanceledException or System.IO.IOException or ObjectDisposedException or InvalidOperationException or System.Net.Http.HttpRequestException)
            {
            }
        }

        public void Dispose()
        {
            CloseReason ??= "closed by NexaCoder";
            _closing.Cancel();
            _transport.Dispose();
            try
            {
                _readLoop?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
            }

            _connected = false;
        }
    }
}
