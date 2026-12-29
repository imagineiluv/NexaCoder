using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Config;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An MCP server in memory: answers requests with a handler, records what the client sent.</summary>
    internal sealed class FakeMcpTransport : IMcpTransport
    {
        readonly AsyncQueue<JsonObject> _incoming = new();

        public FakeMcpTransport(Func<string, JsonObject?, JsonObject?>? handler = null) => Handler = handler ?? DefaultHandler;

        /// <summary>Returns the result; null sends no answer at all; an McpException becomes a JSON-RPC error.</summary>
        public Func<string, JsonObject?, JsonObject?> Handler { get; set; }

        public List<JsonObject> Sent { get; } = new();

        public string? ProtocolVersion { get; set; }

        public string Diagnostics => "fake diagnostics";

        public bool Disposed { get; private set; }

        public static JsonObject Tool(string name, string description = "", bool readOnly = false) => new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } } },
            ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly },
        };

        public static JsonObject? DefaultHandler(string method, JsonObject? parameters) => method switch
        {
            "initialize" => new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(), ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1.2" } },
            "tools/list" => new JsonObject { ["tools"] = new JsonArray(Tool("echo", "Echoes the text."), Tool("look", "Reads something.", readOnly: true)) },
            "tools/call" => new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "echo: " + McpClient.Str(parameters?["arguments"]?["text"]) }) },
            _ => throw new McpException("Method not found"),
        };

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendAsync(JsonObject message, CancellationToken cancellationToken)
        {
            if (Disposed) throw new IOException("closed");
            lock (Sent) Sent.Add((JsonObject)message.DeepClone());
            var method = McpClient.Str(message["method"]);
            var id = message["id"];
            if (method is null || id is null) return Task.CompletedTask;

            JsonObject reply;
            try
            {
                var result = Handler(method, message["params"] as JsonObject);
                if (result is null) return Task.CompletedTask;
                reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
            }
            catch (McpException ex)
            {
                reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = ex.Message } };
            }

            _incoming.Enqueue(reply);
            return Task.CompletedTask;
        }

        public void Push(JsonObject message) => _incoming.Enqueue(message);

        public void Close() => _incoming.Complete();

        public Task<JsonObject?> ReceiveAsync(CancellationToken cancellationToken) => _incoming.DequeueAsync(cancellationToken);

        public void Dispose()
        {
            Disposed = true;
            _incoming.Complete();
        }
    }

    public class McpClientTests
    {
        static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        [Fact]
        public async Task Initializes_lists_every_page_and_calls_a_tool()
        {
            var transport = new FakeMcpTransport();
            transport.Handler = (method, p) => method switch
            {
                "tools/list" when p?["cursor"] is null => new JsonObject { ["tools"] = new JsonArray(FakeMcpTransport.Tool("one")), ["nextCursor"] = "page2" },
                "tools/list" => new JsonObject { ["tools"] = new JsonArray(FakeMcpTransport.Tool("two", readOnly: true)) },
                _ => FakeMcpTransport.DefaultHandler(method, p),
            };
            using var client = new McpClient(transport);

            await client.InitializeAsync("1.0.0", Timeout, CancellationToken.None);
            var tools = await client.ListToolsAsync(Timeout, CancellationToken.None);
            var result = await client.CallToolAsync("one", new JsonObject { ["text"] = "안녕" }, Timeout, CancellationToken.None);

            Assert.Equal("2025-06-18", client.ProtocolVersion);
            Assert.Equal("2025-06-18", transport.ProtocolVersion);
            Assert.Equal("fake", client.ServerName);
            Assert.Equal(new[] { "one", "two" }, tools.Select(t => t.Name));
            Assert.False(tools[0].ReadOnlyHint);
            Assert.True(tools[1].ReadOnlyHint);
            Assert.Equal("echo: 안녕", result.Text);
            Assert.False(result.IsError);

            var methods = transport.Sent.Select(m => McpClient.Str(m["method"])).ToList();
            Assert.Equal(new[] { "initialize", "notifications/initialized", "tools/list", "tools/list", "tools/call" }, methods);
            Assert.Equal("NexaCoder", McpClient.Str(transport.Sent[0]["params"]?["clientInfo"]?["name"]));
            Assert.Null(transport.Sent[1]["id"]);
        }

        [Fact]
        public async Task An_unsupported_protocol_version_is_refused()
        {
            var transport = new FakeMcpTransport((method, p) => method == "initialize" ? new JsonObject { ["protocolVersion"] = "1999-01-01" } : null);
            using var client = new McpClient(transport);

            var ex = await Assert.ThrowsAsync<McpException>(() => client.InitializeAsync("1.0.0", Timeout, CancellationToken.None));
            Assert.Contains("1999-01-01", ex.Message);
        }

        [Fact]
        public async Task Server_requests_are_answered_and_list_changes_reported()
        {
            var transport = new FakeMcpTransport();
            using var client = new McpClient(transport);
            await client.InitializeAsync("1.0.0", Timeout, CancellationToken.None);
            var changed = new TaskCompletionSource<bool>();
            client.ToolsChanged += () => changed.TrySetResult(true);

            transport.Push(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "srv-1", ["method"] = "ping" });
            transport.Push(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "sampling/createMessage", ["params"] = new JsonObject() });
            transport.Push(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" });

            Assert.True(await Task.WhenAny(changed.Task, Task.Delay(5000)) == changed.Task);
            await WaitUntil(() => transport.Sent.Count(m => m["method"] is null) >= 2);
            var replies = transport.Sent.Where(m => m["method"] is null).ToList();
            var ping = replies.Single(m => McpClient.Str(m["id"]) == "srv-1");
            Assert.NotNull(ping["result"]);
            var refused = replies.Single(m => m["id"]?.ToJsonString() == "7");
            Assert.Equal(-32601, (int)refused["error"]!["code"]!);
        }

        [Fact]
        public async Task A_request_without_an_answer_times_out_and_is_cancelled_on_the_server()
        {
            var transport = new FakeMcpTransport();
            using var client = new McpClient(transport);
            await client.InitializeAsync("1.0.0", Timeout, CancellationToken.None);
            transport.Handler = (method, p) => null;

            var ex = await Assert.ThrowsAsync<McpException>(() => client.CallToolAsync("slow", new JsonObject(), TimeSpan.FromMilliseconds(200), CancellationToken.None));

            Assert.Contains("no answer within", ex.Message);
            await WaitUntil(() => transport.Sent.Any(m => McpClient.Str(m["method"]) == "notifications/cancelled"));
        }

        [Fact]
        public async Task A_closed_connection_fails_the_waiting_call()
        {
            var transport = new FakeMcpTransport();
            using var client = new McpClient(transport);
            await client.InitializeAsync("1.0.0", Timeout, CancellationToken.None);
            transport.Handler = (method, p) => null;

            var call = client.CallToolAsync("slow", new JsonObject(), Timeout, CancellationToken.None);
            transport.Close();

            var ex = await Assert.ThrowsAsync<McpException>(() => call);
            Assert.Contains("closed", ex.Message);
            Assert.Contains("fake diagnostics", ex.Message);
            Assert.False(client.IsConnected);
        }

        [Fact]
        public void Content_blocks_are_turned_into_text()
        {
            var result = new JsonObject
            {
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = "first" },
                    new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "AAAA" },
                    new JsonObject { ["type"] = "resource", ["resource"] = new JsonObject { ["uri"] = "file:///a.txt", ["text"] = "inside" } },
                    new JsonObject { ["type"] = "resource_link", ["uri"] = "file:///b.txt", ["name"] = "b" }),
            };

            var text = McpClient.FormatContent(result);

            Assert.Equal("first\n[image image/png, 3 bytes: not shown]\n[resource file:///a.txt]\ninside\n[link b: file:///b.txt]", text);
            Assert.Equal("{\"n\":1}", McpClient.FormatContent(new JsonObject { ["structuredContent"] = new JsonObject { ["n"] = 1 } }));
            Assert.Equal("(no output)", McpClient.FormatContent(new JsonObject()));
        }

        internal static async Task WaitUntil(Func<bool> condition)
        {
            for (int i = 0; i < 400 && !condition(); i++) await Task.Delay(50);
            Assert.True(condition());
        }
    }

    public class McpManagerTests
    {
        static NexaConfig Config(params string[] names)
        {
            var config = new NexaConfig();
            foreach (var name in names) config.McpServers[name] = new McpServerOptions { Command = "unused" };
            return config;
        }

        [Fact]
        public async Task Server_tools_join_the_registry_with_prefixed_names()
        {
            using var repo = new TempRepo();
            var config = Config("files", "find");
            config.McpServers["find"].Tools.Add("symbol");
            using var manager = new McpManager(config, repo.Root, c => new FakeMcpTransport((m, p) => m == "tools/list"
                ? new JsonObject { ["tools"] = new JsonArray(FakeMcpTransport.Tool("symbol"), FakeMcpTransport.Tool("other"), FakeMcpTransport.Tool("read file", readOnly: true)) }
                : FakeMcpTransport.DefaultHandler(m, p)));

            await manager.StartAsync(null, CancellationToken.None);
            var registry = StandardTools.Create().AddProvider(manager);

            Assert.All(manager.Servers, s => Assert.Equal(McpServerState.Connected, s.State));
            Assert.Equal(new[] { "files_symbol", "files_other", "files_read_file", "find_symbol" }, manager.Tools.Select(t => t.Name));
            // "find_symbol" is taken by the built-in tool, which wins.
            Assert.Equal(1, registry.All.Count(t => t.Name == "find_symbol"));
            Assert.IsNotType<McpTool>(registry.Find("find_symbol"));
            Assert.IsType<McpTool>(registry.Find("files_other"));
            Assert.Contains(registry.ForMode(AgentMode.Plan), t => t.Name == "files_read_file");
            Assert.DoesNotContain(registry.ForMode(AgentMode.Plan), t => t.Name == "files_other");
            Assert.StartsWith("[MCP server files]", registry.Find("files_other")!.Description);
        }

        [Fact]
        public async Task Calls_ask_for_approval_per_tool_and_report_errors()
        {
            using var repo = new TempRepo();
            using var manager = new McpManager(Config("srv"), repo.Root, c => new FakeMcpTransport((m, p) => m == "tools/call" && McpClient.Str(p?["name"]) == "look"
                ? new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "bad input" }), ["isError"] = true }
                : FakeMcpTransport.DefaultHandler(m, p)));
            await manager.StartAsync(null, CancellationToken.None);
            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var context = repo.Context(autoApprove: false, prompt: prompt);
            var echo = manager.Tools.Single(t => t.Name == "srv_echo");
            var look = manager.Tools.Single(t => t.Name == "srv_look");

            var first = await echo.Run(context, new { text = "hi" });
            var second = await echo.Run(context, new { text = "again" });
            var error = await look.Run(context, new { text = "x" });

            Assert.Equal("echo: hi", first.Output);
            Assert.Equal("echo: again", second.Output);
            Assert.True(error.IsError);
            Assert.Contains("bad input", error.Output);
            // "Always" covers srv/echo only, so srv/look asked again.
            Assert.Equal(new[] { "srv/echo", "srv/look" }, prompt.Requests.Select(r => r.Resource));
            Assert.All(prompt.Requests, r => Assert.Equal("mcp", r.Action));
            Assert.Contains("\"text\": \"hi\"", prompt.Requests[0].Preview);

            var denied = await echo.Run(repo.Context(autoApprove: false, prompt: new FixedApproval(ApprovalAnswer.No, "not now")), new { text = "x" });
            Assert.True(denied.IsError);
            Assert.Contains("not now", denied.Output);
        }

        [Fact]
        public async Task A_server_that_went_away_is_started_again_on_the_next_call()
        {
            using var repo = new TempRepo();
            var transports = new List<FakeMcpTransport>();
            using var manager = new McpManager(Config("srv"), repo.Root, c =>
            {
                var t = new FakeMcpTransport();
                transports.Add(t);
                return t;
            });
            await manager.StartAsync(null, CancellationToken.None);
            var echo = manager.Tools.Single(t => t.Name == "srv_echo");

            transports[0].Close();
            await McpClientTests.WaitUntil(() => !manager.Servers[0].IsConnected);
            var result = await echo.Run(repo.Context(rules: new[] { new PermissionRule("mcp", "srv/echo", PermissionEffect.Allow) }), new { text = "back" });

            Assert.Equal("echo: back", result.Output);
            Assert.Equal(2, transports.Count);
        }

        [Fact]
        public async Task Tool_list_changes_replace_the_offered_tools()
        {
            using var repo = new TempRepo();
            var names = new List<string> { "a" };
            FakeMcpTransport? transport = null;
            using var manager = new McpManager(Config("srv"), repo.Root, c => transport = new FakeMcpTransport((m, p) => m == "tools/list"
                ? new JsonObject { ["tools"] = new JsonArray(names.Select(n => (JsonNode)FakeMcpTransport.Tool(n)).ToArray()) }
                : FakeMcpTransport.DefaultHandler(m, p)));
            await manager.StartAsync(null, CancellationToken.None);
            Assert.Equal(new[] { "srv_a" }, manager.Tools.Select(t => t.Name));

            names.Add("b");
            transport!.Push(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/tools/list_changed" });

            await McpClientTests.WaitUntil(() => manager.Tools.Count == 2);
            Assert.Equal(new[] { "srv_a", "srv_b" }, manager.Tools.Select(t => t.Name));
        }

        [Fact]
        public async Task Failures_and_disabled_servers_are_reported_not_thrown()
        {
            using var repo = new TempRepo();
            var config = Config("broken", "off");
            config.McpServers["off"].Enabled = false;
            using var manager = new McpManager(config, repo.Root, c => c.Name == "broken"
                ? new FakeMcpTransport((m, p) => m == "initialize" ? throw new McpException("boom") : null)
                : throw new InvalidOperationException("must not start"));

            await manager.StartAsync(null, CancellationToken.None);

            Assert.Equal(McpServerState.Failed, manager.Servers.Single(s => s.Name == "broken").State);
            Assert.Contains("boom", manager.Servers.Single(s => s.Name == "broken").Problem);
            Assert.Equal(McpServerState.Disabled, manager.Servers.Single(s => s.Name == "off").State);
            Assert.Empty(manager.Tools);
        }

        [Fact]
        public async Task Servers_from_the_repository_config_start_only_after_approval_which_can_be_remembered()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{ \"mcpServers\": { \"repo\": { \"command\": \"tool\", \"args\": [\"--x\"] } } }");
            var config = NexaConfig.Load(repo.Root);
            Assert.Contains("repo", config.RepositoryMcpServers);
            var trust = repo.Path_("trust/trusted-mcp.json");
            McpManager Manager(NexaConfig c) => new(c, repo.Root, _ => new FakeMcpTransport()) { TrustFile = trust };

            var no = new FixedApproval(ApprovalAnswer.No);
            using (var refused = Manager(config))
            {
                await refused.StartAsync(no, CancellationToken.None);
                Assert.Equal(McpServerState.NotApproved, refused.Servers[0].State);
                Assert.Empty(refused.Tools);
            }

            Assert.Equal("mcp_start", no.Requests.Single().Action);
            Assert.Contains("tool --x", no.Requests.Single().Title);

            var always = new FixedApproval(ApprovalAnswer.Always);
            using (var approved = Manager(config))
            {
                await approved.StartAsync(always, CancellationToken.None);
                Assert.Equal(McpServerState.Connected, approved.Servers[0].State);
            }

            Assert.True(File.Exists(trust));
            var notAsked = new FixedApproval(ApprovalAnswer.No);
            using (var remembered = Manager(NexaConfig.Load(repo.Root)))
            {
                await remembered.StartAsync(notAsked, CancellationToken.None);
                Assert.Equal(McpServerState.Connected, remembered.Servers[0].State);
            }

            Assert.Empty(notAsked.Requests);

            // A changed definition is a different server: asked again.
            repo.Write("nexacoder.json", "{ \"mcpServers\": { \"repo\": { \"command\": \"tool\", \"args\": [\"--y\"] } } }");
            var askedAgain = new FixedApproval(ApprovalAnswer.No);
            using (var changed = Manager(NexaConfig.Load(repo.Root)))
            {
                await changed.StartAsync(askedAgain, CancellationToken.None);
                Assert.Equal(McpServerState.NotApproved, changed.Servers[0].State);
            }

            Assert.Single(askedAgain.Requests);

            // Servers from other config files, and autoApprove, need no question.
            var userServer = Config("mine");
            using (var mine = Manager(userServer))
            {
                await mine.StartAsync(null, CancellationToken.None);
                Assert.Equal(McpServerState.Connected, mine.Servers[0].State);
            }
        }

        [Fact]
        public void Permission_rules_match_server_and_tool()
        {
            var engine = new PermissionEngine(
                new[] { new PermissionRule("mcp", "docs/*", PermissionEffect.Allow), new PermissionRule("mcp", "docs/delete_page", PermissionEffect.Deny) },
                prompt: null,
                autoApprove: false);

            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("mcp", "docs/search"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("mcp", "docs/delete_page"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("mcp", "tickets/get_ticket"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("mcp_start", "docs"));
        }

        [Theory]
        [InlineData("github", "create_issue", "github_create_issue")]
        [InlineData("my server", "do.it!", "my_server_do_it_")]
        [InlineData("한글", "tool", "___tool")]
        public void Tool_names_are_safe_for_the_api(string server, string tool, string expected) =>
            Assert.Equal(expected, McpManager.ToolName(server, tool));

        [Fact]
        public void Long_tool_names_are_cut_to_64_characters()
        {
            var name = McpManager.ToolName(new string('s', 40), new string('t', 40), "_2");
            Assert.Equal(64, name.Length);
            Assert.EndsWith("_2", name);
        }

        [Fact]
        public void Variables_in_settings_come_from_the_environment()
        {
            Environment.SetEnvironmentVariable("NEXACODER_TEST_TOKEN", "secret-123");
            try
            {
                Assert.Equal("Bearer secret-123", McpServerConnection.Expand("Bearer ${NEXACODER_TEST_TOKEN}"));
                Assert.Equal("x--y", McpServerConnection.Expand("x-${NEXACODER_TEST_UNSET_VARIABLE}-y"));
                Assert.Equal("$HOME and %PATH%", McpServerConnection.Expand("$HOME and %PATH%"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("NEXACODER_TEST_TOKEN", null);
            }
        }
    }

    public class McpHttpTests
    {
        sealed class RoutingHandler : HttpMessageHandler
        {
            public List<(HttpMethod Method, Dictionary<string, string> Headers, string Body)> Requests { get; } = new();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
                var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
                lock (Requests) Requests.Add((request.Method, headers, body));
                if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

                var message = JsonNode.Parse(body)!.AsObject();
                var method = McpClient.Str(message["method"]);
                var id = message["id"]?.ToJsonString();
                if (id is null) return new HttpResponseMessage(HttpStatusCode.Accepted);
                if (method == "initialize")
                {
                    // Answered as an event stream, with a log notification first, split over two data lines.
                    var sse = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\",\"params\":{}}\n\n" +
                              "data: {\"jsonrpc\":\"2.0\",\"id\":" + id + ",\n" +
                              "data: \"result\":{\"protocolVersion\":\"2025-03-26\",\"serverInfo\":{\"name\":\"web\",\"version\":\"2\"}}}\n\n";
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
                    response.Headers.Add("Mcp-Session-Id", "session-42");
                    return response;
                }

                if (method == "tools/list")
                {
                    var json = "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"tools\":[{\"name\":\"search\",\"description\":\"검색\",\"inputSchema\":{\"type\":\"object\"}}]}}";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                }

                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("token expired") };
            }
        }

        [Fact]
        public async Task Streamable_http_keeps_the_session_and_reads_json_and_event_streams()
        {
            var handler = new RoutingHandler();
            var transport = new HttpTransport(new Uri("http://mcp.test/mcp"), new Dictionary<string, string> { ["Authorization"] = "Bearer abc" }, handler);
            using (var client = new McpClient(transport))
            {
                await client.InitializeAsync("1.0.0", TimeSpan.FromSeconds(5), CancellationToken.None);
                var tools = await client.ListToolsAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                var failure = await Assert.ThrowsAsync<McpException>(() => client.CallToolAsync("search", new JsonObject(), TimeSpan.FromSeconds(5), CancellationToken.None));

                Assert.Equal("web", client.ServerName);
                Assert.Equal("2025-03-26", client.ProtocolVersion);
                Assert.Equal("검색", tools.Single().Description);
                Assert.Contains("401", failure.Message);
                Assert.Contains("token expired", failure.Message);
            }

            var initialize = handler.Requests[0];
            Assert.Equal("Bearer abc", initialize.Headers["Authorization"]);
            Assert.Contains("text/event-stream", initialize.Headers["Accept"]);
            Assert.False(initialize.Headers.ContainsKey("Mcp-Session-Id"));
            var later = handler.Requests.Skip(1).Where(r => r.Method == HttpMethod.Post).ToList();
            Assert.All(later, r => Assert.Equal("session-42", r.Headers["Mcp-Session-Id"]));
            Assert.All(later, r => Assert.Equal("2025-03-26", r.Headers["MCP-Protocol-Version"]));
            Assert.Equal(HttpMethod.Delete, handler.Requests.Last().Method);
        }
        /// <summary>Gives its bytes, then blocks like an open connection until it is disposed.</summary>
        sealed class OpenStream : Stream
        {
            readonly MemoryStream _data;
            readonly ManualResetEventSlim _disposed = new(false);

            public OpenStream(string text) => _data = new MemoryStream(Encoding.UTF8.GetBytes(text));

            public bool Disposed => _disposed.IsSet;

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = _data.Read(buffer, offset, count);
                if (n > 0) return n;
                _disposed.Wait(TimeSpan.FromSeconds(30));
                return 0;
            }

            protected override void Dispose(bool disposing)
            {
                _disposed.Set();
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        sealed class EventStreamHandler : HttpMessageHandler
        {
            readonly Func<string, string, Stream> _callStream;

            public EventStreamHandler(Func<string, string, Stream> callStream) => _callStream = callStream;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.OK);
                var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
                var id = message["id"]?.ToJsonString();
                if (id is null) return new HttpResponseMessage(HttpStatusCode.Accepted);
                if (McpClient.Str(message["method"]) == "initialize")
                {
                    var json = "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"protocolVersion\":\"2025-06-18\"}}";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                }

                var content = new StreamContent(_callStream(McpClient.Str(message["method"])!, id));
                content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
        }

        [Fact]
        public async Task An_event_stream_left_open_after_the_answer_does_not_hold_up_the_call()
        {
            var streams = new List<OpenStream>();
            var handler = new EventStreamHandler((method, id) =>
            {
                var stream = new OpenStream(
                    "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n" +
                    "data: {\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"done\"}]}}\n\n");
                lock (streams) streams.Add(stream);
                return stream;
            });
            var client = new McpClient(new HttpTransport(new Uri("http://mcp.test/"), new Dictionary<string, string>(), handler));
            await client.InitializeAsync("1.0.0", TimeSpan.FromSeconds(5), CancellationToken.None);
            var clock = System.Diagnostics.Stopwatch.StartNew();

            var result = await client.CallToolAsync("slow", new JsonObject(), TimeSpan.FromSeconds(20), CancellationToken.None);

            Assert.Equal("done", result.Text);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
            Assert.False(streams.Single().Disposed);

            // Closing the client ends the stream the server kept open.
            client.Dispose();
            await McpClientTests.WaitUntil(() => streams.Single().Disposed);
        }

        [Fact]
        public async Task An_event_stream_that_ends_without_the_answer_fails_the_call_at_once()
        {
            var handler = new EventStreamHandler((method, id) => new MemoryStream(Encoding.UTF8.GetBytes(
                "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n")));
            using var client = new McpClient(new HttpTransport(new Uri("http://mcp.test/"), new Dictionary<string, string>(), handler));
            await client.InitializeAsync("1.0.0", TimeSpan.FromSeconds(5), CancellationToken.None);
            var clock = System.Diagnostics.Stopwatch.StartNew();

            var ex = await Assert.ThrowsAsync<McpException>(() => client.CallToolAsync("lost", new JsonObject(), TimeSpan.FromSeconds(20), CancellationToken.None));

            Assert.Contains("ended before the answer", ex.Message);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
        }
    }

    public class McpStdioTests
    {
        const string ServerSource = @"
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

static class FakeMcp
{
    static readonly string Option = ""--mcp""; // as in a simulator's program
    static void Main(string[] args)
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), false); // a BOM stays in the text, as in Node
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = ""\n"" };
        Console.Error.WriteLine(""fake server started"");
        output.WriteLine(""this line is not JSON and is ignored"");
        string line;
        while ((line = input.ReadLine()) != null)
        {
            if (line.Length > 0 && line[0] == '\uFEFF')
            {
                Console.Error.WriteLine(""got a byte order mark"");
                Environment.Exit(5);
            }

            var id = Regex.Match(line, ""\""id\"":(\\d+)"").Groups[1].Value;
            var method = Regex.Match(line, ""\""method\"":\""([^\""]+)\"""").Groups[1].Value;
            if (id.Length == 0) continue;
            string result;
            if (method == ""initialize"")
                result = ""{\""protocolVersion\"":\""2025-06-18\"",\""serverInfo\"":{\""name\"":\""echo\"",\""version\"":\"""" + string.Join(""|"", args) + ""\""}}"";
            else if (method == ""tools/list"")
                result = ""{\""tools\"":[{\""name\"":\""echo\"",\""description\"":\""Echoes\"",\""inputSchema\"":{\""type\"":\""object\""}},{\""name\"":\""crash\"",\""inputSchema\"":{}}]}"";
            else if (method == ""tools/call"" && line.Contains(""\""name\"":\""crash\""""))
            {
                Console.Error.WriteLine(""crashing on purpose"");
                Environment.Exit(3);
                return;
            }
            else if (method == ""tools/call"")
                result = ""{\""content\"":[{\""type\"":\""text\"",\""text\"":\""응답: "" + Regex.Match(line, ""\""text\"":\""([^\""]*)\"""").Groups[1].Value + "" env="" + Environment.GetEnvironmentVariable(""FAKE_MCP_VALUE"") + ""\""}]}"";
            else
            {
                output.WriteLine(""{\""jsonrpc\"":\""2.0\"",\""id\"":"" + id + "",\""error\"":{\""code\"":-32601,\""message\"":\""no\""}}"");
                continue;
            }

            output.WriteLine(""{\""jsonrpc\"":\""2.0\"",\""id\"":"" + id + "",\""result\"":"" + result + ""}"");
        }
    }
}
";

        /// <summary>The program, compiled once for all tests.</summary>
        internal static readonly Lazy<string> Server = new(() =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "nexacoder-tests", "fake-mcp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(folder);
            var exe = Path.Combine(folder, "FakeMcp.exe");
            var compilation = CSharpCompilation.Create(
                "FakeMcp",
                new[] { CSharpSyntaxTree.ParseText(ServerSource) },
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(System.Text.RegularExpressions.Regex).Assembly.Location),
                },
                new CSharpCompilationOptions(OutputKind.ConsoleApplication));
            var result = compilation.Emit(exe);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            File.WriteAllText(Path.Combine(folder, "fake mcp.cmd"), "@\"%~dp0FakeMcp.exe\" %*\r\n");
            return exe;
        });

        [Fact]
        public async Task A_stdio_server_process_answers_in_utf8_and_is_restarted_after_a_crash()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.McpServers["echo"] = new McpServerOptions
            {
                Command = Server.Value,
                Args = { "plain", "with space" },
                Env = { ["FAKE_MCP_VALUE"] = "from-config" },
            };
            using var manager = new McpManager(config, repo.Root);

            await manager.StartAsync(null, CancellationToken.None);
            var server = manager.Servers.Single();
            Assert.True(server.State == McpServerState.Connected, server.Problem);
            Assert.Equal("echo plain|with space", server.ServerInfo);
            var echo = manager.Tools.Single(t => t.Name == "echo_echo");
            var crash = manager.Tools.Single(t => t.Name == "echo_crash");
            var context = repo.Context(rules: new[] { new PermissionRule("mcp", "echo/*", PermissionEffect.Allow) });

            var first = await echo.Run(context, new { text = "hello" });
            Assert.Equal("응답: hello env=from-config", first.Output);

            var crashed = await crash.Run(context, new { });
            Assert.True(crashed.IsError);
            Assert.Contains("exit code 3", crashed.Output);
            Assert.Contains("crashing on purpose", crashed.Output);

            var again = await echo.Run(context, new { text = "back" });
            Assert.Equal("응답: back env=from-config", again.Output);
        }

        [Fact]
        public async Task Batch_files_run_through_cmd_and_keep_their_arguments()
        {
            var cmd = Path.Combine(Path.GetDirectoryName(Server.Value)!, "fake mcp.cmd");
            var (fileName, arguments) = StdioTransport.ResolveCommand(cmd, new[] { "a b", "c" }, Path.GetTempPath());
            Assert.EndsWith("cmd.exe", fileName, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("/d /s /c \"\"", arguments);

            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.McpServers["batch"] = new McpServerOptions { Command = cmd, Args = { "a b", "c" } };
            using var manager = new McpManager(config, repo.Root);
            await manager.StartAsync(null, CancellationToken.None);

            var server = manager.Servers.Single();
            Assert.True(server.State == McpServerState.Connected, server.Problem);
            Assert.Equal("echo a b|c", server.ServerInfo);
        }

        [Fact]
        public async Task No_byte_order_mark_reaches_the_server_even_on_a_utf8_console()
        {
            // On a console set to UTF-8, .NET Framework's Process.Start would write a BOM to the child's stdin.
            Encoding? saved = null;
            try
            {
                saved = Console.InputEncoding;
                Console.InputEncoding = new UTF8Encoding(true);
            }
            catch (IOException)
            {
                saved = null; // no console in this test run: nothing to provoke
            }

            try
            {
                using var repo = new TempRepo();
                var config = new NexaConfig();
                config.McpServers["echo"] = new McpServerOptions { Command = Server.Value };
                using var manager = new McpManager(config, repo.Root);

                await manager.StartAsync(null, CancellationToken.None);

                var server = manager.Servers.Single();
                Assert.True(server.State == McpServerState.Connected, server.Problem);
            }
            finally
            {
                if (saved is not null) Console.InputEncoding = saved;
            }
        }

        [Fact]
        public async Task A_missing_program_is_reported()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.McpServers["missing"] = new McpServerOptions { Command = "nexacoder-no-such-program-here" };
            using var manager = new McpManager(config, repo.Root);

            await manager.StartAsync(null, CancellationToken.None);

            var server = manager.Servers.Single();
            Assert.Equal(McpServerState.Failed, server.State);
            Assert.Contains("could not start nexacoder-no-such-program-here", server.Problem);
        }
    }
}
