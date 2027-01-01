using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using Xunit;

namespace System.Runtime.CompilerServices
{
    /// <summary>For C# 9 on .NET Framework, which does not have it.</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ModuleInitializerAttribute : Attribute
    {
    }
}

namespace NexaCoder.Tests
{
    internal static class OwnSettings
    {
        /// <summary>
        /// The settings of the person who runs the tests are not read: a test would find another model than it expects, and could
        /// send something to that person's server with their key.
        /// </summary>
        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void Hide()
        {
            Environment.SetEnvironmentVariable("NEXACODER_USER_DIR", Path.Combine(Path.GetTempPath(), "nexacoder-tests", "no-user-settings"));
            foreach (var name in new[] { "NEXACODER_BASE_URL", "NEXACODER_MODEL", "NEXACODER_API_KEY", "NEXACODER_CONTEXT_WINDOW" }) Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>
    /// The limit of a wait that only ends a test that hangs. All test classes start at once, and the rest of an async test queues
    /// behind them for one of xUnit's threads: that took 5.8 s, and a limit of 5 s ran out without a mistake in the code.
    /// A test whose limit has to be short awaits <see cref="Turn"/> first.
    /// </summary>
    internal static class Patience
    {
        public static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

        /// <summary>Over when the test has had its first turn; after that the turns come at once.</summary>
        public static async Task Turn() => await Task.Yield();
    }

    /// <summary>A temporary repository folder, deleted on dispose.</summary>
    internal sealed class TempRepo : IDisposable
    {
        public TempRepo()
        {
            Root = PathUtil.Normalize(Path.Combine(Path.GetTempPath(), "nexacoder-tests", Guid.NewGuid().ToString("N").Substring(0, 12)));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Path_(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

        public string Write(string relative, string content, Encoding? encoding = null)
        {
            var full = Path_(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content, encoding ?? new UTF8Encoding(false));
            return full;
        }

        public string Read(string relative) => File.ReadAllText(Path_(relative));

        public ToolContext Context(bool autoApprove = true, IApprovalPrompt? prompt = null, NexaConfig? config = null, IEnumerable<PermissionRule>? rules = null)
        {
            config ??= new NexaConfig();
            return new ToolContext
            {
                Root = Root,
                Config = config,
                Permissions = new PermissionEngine(rules ?? config.Permissions, prompt, autoApprove, config.DefaultPermissions, config.RequireOsIsolation, config.OwnerConfigPaths) { Root = Root },
                Tracker = new FileTracker(),
                Backups = new BackupStore(Path.Combine(Root, ".nexacoder", "backups", "test")),
                Walker = new FileWalker(Root),
            };
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static class ToolTestExtensions
    {
        public static Task<ToolResult> Run(this ITool tool, ToolContext context, object args) =>
            tool.ExecuteAsync(new ToolArgs(JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(args))!.AsObject()), context, CancellationToken.None);
    }

    /// <summary>Replays canned responses and records the requests it received.</summary>
    internal sealed class ScriptedLlm : ILlmClient
    {
        readonly Queue<Func<ChatRequest, ChatResponse>> _responses = new();

        public List<ChatRequest> Requests { get; } = new();

        /// <summary>Asked the same once more, it says the same once more; that is not in <see cref="Requests"/>.</summary>
        public bool KeepsToIt { get; init; }

        ChatResponse? _last;

        public ScriptedLlm Then(ChatResponse response) => Then(_ => response);

        public ScriptedLlm Then(Func<ChatRequest, ChatResponse> response)
        {
            _responses.Enqueue(response);
            return this;
        }

        public ScriptedLlm ThenCall(string name, object args, string content = "") => Then(new ChatResponse
        {
            Content = content,
            ToolCalls = new ToolCall[] { new ToolCall(ToolCallIds.New(), name, System.Text.Json.JsonSerializer.Serialize(args)) },
        });

        public ScriptedLlm ThenAnswer(string text) => Then(new ChatResponse { Content = text });

        public ScriptedLlm ThenFail(LlmException error)
        {
            _responses.Enqueue(_ => throw error);
            return this;
        }

        public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (KeepsToIt && request.Varied && _last is not null) return Task.FromResult(_last);
            Requests.Add(new ChatRequest { Messages = request.Messages.ToList(), Tools = request.Tools, KnownToolNames = request.KnownToolNames, MaxTokens = request.MaxTokens, RequireTool = request.RequireTool, RequiredToolName = request.RequiredToolName, ThinkLess = request.ThinkLess, Varied = request.Varied, JsonSchema = request.JsonSchema });
            if (_responses.Count == 0) throw new InvalidOperationException("No scripted response left.");
            var response = _responses.Dequeue()(request);
            if (response.Content.Length > 0) observer?.OnTextDelta(response.Content);
            return Task.FromResult(_last = response);
        }
    }

    /// <summary>Gives its bytes, then blocks like an open connection until it is disposed.</summary>
    internal sealed class OpenStream : Stream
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

    internal static class LocalPort
    {
        /// <summary>A server on a free local port. Another program or test may take the port before the listener does: then the next one.</summary>
        public static System.Net.HttpListener Listen(out string url)
        {
            for (int attempt = 0; ; attempt++)
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                probe.Start();
                url = $"http://localhost:{((System.Net.IPEndPoint)probe.LocalEndpoint).Port}/";
                probe.Stop();
                var listener = new System.Net.HttpListener();
                listener.Prefixes.Add(url);
                try
                {
                    listener.Start();
                    return listener;
                }
                catch (System.Net.HttpListenerException) when (attempt < 20)
                {
                }
            }
        }
    }

    /// <summary>Serves a fixed HTTP response (SSE or JSON) and captures the request body.</summary>
    internal sealed class FakeHttpHandler : HttpMessageHandler
    {
        readonly string _body;
        readonly string _mediaType;
        readonly System.Net.HttpStatusCode _status;

        public FakeHttpHandler(string body, string mediaType = "text/event-stream", System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK)
        {
            _body = body;
            _mediaType = mediaType;
            _status = status;
        }

        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return new HttpResponseMessage(_status) { Content = new StringContent(_body, Encoding.UTF8, _mediaType) };
        }
    }

    /// <summary>Answers each request with the next of the given responses and records every request body.</summary>
    internal sealed class SequenceHttpHandler : HttpMessageHandler
    {
        readonly Queue<(System.Net.HttpStatusCode Status, string Body)> _responses;

        /// <summary>Event streams, each answered with 200 OK.</summary>
        public SequenceHttpHandler(params string[] bodies)
            : this(bodies.Select(b => (System.Net.HttpStatusCode.OK, b)).ToArray())
        {
        }

        /// <summary>Responses with their status: an error status gets a JSON body, OK an event stream.</summary>
        public SequenceHttpHandler(params (System.Net.HttpStatusCode Status, string Body)[] responses) =>
            _responses = new Queue<(System.Net.HttpStatusCode, string)>(responses);

        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync());
            var (status, body) = _responses.Dequeue();
            var mediaType = status == System.Net.HttpStatusCode.OK ? "text/event-stream" : "application/json";
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        }
    }

    internal sealed class FixedApproval : IApprovalPrompt
    {
        readonly ApprovalAnswer _answer;
        readonly string? _feedback;

        public FixedApproval(ApprovalAnswer answer, string? feedback = null)
        {
            _answer = answer;
            _feedback = feedback;
        }

        public List<PermissionRequest> Requests { get; } = new();

        public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new ApprovalDecision(_answer, _feedback));
        }
    }
}
