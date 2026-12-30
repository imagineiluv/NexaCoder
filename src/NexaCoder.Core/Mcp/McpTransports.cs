using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;

using NexaCoder.Core.Config;
namespace NexaCoder.Core.Mcp
{
    static class McpMessages
    {
        public static readonly UTF8Encoding Utf8 = new(false);

        /// <summary>Messages in a JSON text: one object, or a batch array (older servers).</summary>
        public static IEnumerable<JsonObject> Parse(string json)
        {
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(json);
            }
            catch (JsonException)
            {
                yield break; // not a JSON-RPC message (a stray log line)
            }

            if (node is JsonObject single) yield return single;
            else if (node is JsonArray batch)
            {
                foreach (var item in batch.OfType<JsonObject>()) yield return item;
            }
        }
    }

    /// <summary>
    /// stdio transport: starts the server process and exchanges newline-delimited JSON on its stdin and stdout.
    /// stderr is the server's log; its last lines explain a crash.
    /// </summary>
    public sealed class StdioTransport : IMcpTransport
    {
        readonly string _command;
        readonly IReadOnlyList<string> _args;
        readonly IReadOnlyDictionary<string, string> _env;
        readonly string _workingDirectory;
        readonly AsyncQueue<JsonObject> _incoming = new();
        readonly SemaphoreSlim _writeLock = new(1, 1);
        readonly Queue<string> _stderr = new();
        Process? _process;
        Stream? _stdin;

        public StdioTransport(string command, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, string workingDirectory)
        {
            _command = command;
            _args = args;
            _env = env;
            _workingDirectory = workingDirectory;
        }

        public string? ProtocolVersion { get; set; }

        public string Diagnostics
        {
            get
            {
                var parts = new List<string>();
                try
                {
                    if (_process is { HasExited: true }) parts.Add($"exit code {_process.ExitCode}");
                }
                catch (InvalidOperationException)
                {
                }

                lock (_stderr)
                {
                    if (_stderr.Count > 0) parts.Add("stderr: " + string.Join(" | ", _stderr));
                }

                return string.Join("; ", parts);
            }
        }

        /// <summary>
        /// The file to start and its arguments. On Windows a bare name is looked up on PATH with PATHEXT (never in
        /// the repository, which could plant an npx.cmd), and .cmd/.bat files (npx, uvx shims) run through cmd.exe,
        /// which Process.Start cannot do directly.
        /// </summary>
        public static (string FileName, string Arguments) ResolveCommand(string command, IEnumerable<string> args, string workingDirectory)
        {
            var arguments = string.Join(" ", args.Select(ProcessRunner.QuoteArgument));
            if (!Compat.IsWindows) return (command, arguments);

            var path = FindProgram(command, workingDirectory);
            if (Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat")
            {
                var line = ProcessRunner.QuoteArgument(path) + (arguments.Length > 0 ? " " + arguments : "");
                return (Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /s /c \"" + line + "\"");
            }

            return (path, arguments);
        }

        /// <summary>The file a command names, or the command as it is when there is none.</summary>
        static string FindProgram(string command, string workingDirectory)
        {
            if (!Compat.IsWindows) return command;
            bool hasFolder = Path.IsPathRooted(command) || command.IndexOfAny(new[] { '\\', '/' }) >= 0;
            var names = Path.HasExtension(command)
                ? new[] { command }
                : (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';').Where(e => e.Length > 0).Select(e => command + e.ToLowerInvariant()).ToArray();
            string? path = null;
            foreach (var name in names)
            {
                if (hasFolder)
                {
                    var full = Path.GetFullPath(Path.Combine(workingDirectory, name));
                    if (File.Exists(full)) path = full;
                }
                else
                {
                    path = Toolchain.FindOnPath(name);
                }

                if (path is not null) break;
            }

            return path ?? command;
        }

        static readonly object ConsoleEncodingLock = new();

        /// <summary>
        /// .NET Framework's Process.Start wraps a redirected stdin in a StreamWriter with Console.InputEncoding and
        /// flushes it at once, which writes that encoding's preamble. On a UTF-8 console (code page 65001) that is a
        /// BOM in front of the first JSON message, and servers reject it. The same code page without a preamble
        /// changes nothing else, but setting it replaces Console.In and loses input it had buffered: call this before
        /// anything reads the console (McpManager.StartAsync does); later calls change nothing.
        /// </summary>
        public static void AvoidStdinPreamble()
        {
            lock (ConsoleEncodingLock)
            {
                try
                {
                    var encoding = Console.InputEncoding;
                    if (encoding.CodePage == 65001 && encoding.GetPreamble().Length > 0) Console.InputEncoding = McpMessages.Utf8;
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or System.Security.SecurityException or PlatformNotSupportedException)
                {
                    // No console: Process.Start then uses an encoding without a preamble.
                }
            }
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            var refused = CompanyPolicy.Current.RefuseMcp(FindProgram(_command, _workingDirectory), string.Join(" ", _args.Select(ProcessRunner.QuoteArgument)));
            if (refused is not null) throw new McpException(refused);
            AvoidStdinPreamble();
            var (fileName, arguments) = ResolveCommand(_command, _args, _workingDirectory);
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = _workingDirectory,
                StandardOutputEncoding = McpMessages.Utf8,
                StandardErrorEncoding = McpMessages.Utf8,
            };
            foreach (var pair in _env) psi.EnvironmentVariables[pair.Key] = pair.Value;

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            try
            {
                process.Start();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                process.Dispose();
                throw new McpException($"could not start {_command}: {ex.Message}", ex);
            }

            _process = process;
            _stdin = process.StandardInput.BaseStream; // written as UTF-8 bytes: .NET Framework cannot set the stdin encoding
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null || e.Data.Trim().Length == 0) return;
                lock (_stderr)
                {
                    _stderr.Enqueue(e.Data.Length > 300 ? e.Data.Substring(0, 300) + "..." : e.Data);
                    while (_stderr.Count > 5) _stderr.Dequeue();
                }
            };
            process.BeginErrorReadLine();
            _ = Task.Run(() => ReadStdoutAsync(process));
            return Task.CompletedTask;
        }

        async Task ReadStdoutAsync(Process process)
        {
            try
            {
                var reader = process.StandardOutput;
                string? line;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (line.Trim().Length == 0) continue;
                    foreach (var message in McpMessages.Parse(line)) _incoming.Enqueue(message);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
            finally
            {
                // Give a crashing server a moment to exit, so its exit code and last stderr lines can explain it.
                try
                {
                    if (process.WaitForExit(2000)) process.WaitForExit();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }

                _incoming.Complete();
            }
        }

        public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
        {
            var stdin = _stdin ?? throw new InvalidOperationException("the server is not started");
            var bytes = McpMessages.Utf8.GetBytes(message.ToJsonString() + "\n");
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await stdin.WriteAsync(bytes, 0, bytes.Length, cancellationToken).ConfigureAwait(false);
                await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public Task<JsonObject?> ReceiveAsync(CancellationToken cancellationToken) => _incoming.DequeueAsync(cancellationToken);

        public void Dispose()
        {
            var process = _process;
            _process = null;
            if (process is null) return;
            try
            {
                // Closing stdin is the polite way to stop a stdio server; then it gets a moment before the kill.
                _stdin?.Dispose();
                if (!process.WaitForExit(2000))
                {
                    ProcessRunner.KillTree(process);
                    process.WaitForExit(2000); // stopped means that its files are free, e.g. for a newer version
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            finally
            {
                process.Dispose();
                _incoming.Complete();
            }
        }
    }

    /// <summary>
    /// Streamable HTTP transport: each message is a POST; the answer comes back as JSON or as a server-sent
    /// event stream. The Mcp-Session-Id the server assigns is sent with every later request.
    /// </summary>
    public sealed class HttpTransport : IMcpTransport
    {
        readonly Uri _url;
        readonly IReadOnlyDictionary<string, string> _headers;
        readonly HttpClient _http;
        readonly AsyncQueue<JsonObject> _incoming = new();
        readonly CancellationTokenSource _closed = new();
        string? _sessionId;
        string _lastProblem = "";

        public HttpTransport(Uri url, IReadOnlyDictionary<string, string> headers, HttpMessageHandler? handler = null)
        {
            _url = url;
            _headers = headers;
            // An event stream a server keeps open holds a connection; .NET Framework allows only 2 per server by default.
            var policy = CompanyPolicy.Current;
            handler ??= new HttpClientHandler { MaxConnectionsPerServer = 16, AllowAutoRedirect = !policy.LimitsMcpServers };
            _http = new HttpClient(policy.LimitsMcpServers ? new PolicyHandler(handler, policy.RefuseMcp, reason => new McpException(reason)) : handler);
            _http.Timeout = Timeout.InfiniteTimeSpan; // each request has its own limit
        }

        public string? ProtocolVersion { get; set; }

        public string Diagnostics => _lastProblem;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        HttpRequestMessage NewRequest(HttpMethod method)
        {
            var request = new HttpRequestMessage(method, _url);
            foreach (var pair in _headers) request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            if (_sessionId is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            if (ProtocolVersion is not null) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);
            return request;
        }

        public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
        {
            var request = NewRequest(HttpMethod.Post);
            HttpResponseMessage? response = null;
            bool streaming = false;
            try
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                request.Content = new StringContent(message.ToJsonString(), McpMessages.Utf8, "application/json");

                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) _sessionId = ids.FirstOrDefault() ?? _sessionId;
                if (response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.NoContent) return;
                if (!response.IsSuccessStatusCode)
                {
                    var body = response.Content is null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (body.Length > 500) body = body.Substring(0, 500) + "...";
                    _lastProblem = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                    var hint = response.StatusCode == HttpStatusCode.NotFound && _sessionId is not null ? " (the server ended the session)" : "";
                    throw new McpException($"{_url} answered {_lastProblem}{hint}{(body.Trim().Length > 0 ? ": " + body.Trim() : "")}");
                }

                if (response.Content is null) return;
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                if (mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    // The answer comes on this stream, maybe after notifications, and the server may keep it open
                    // afterwards: read it in the background, so the caller waits for the answer, not for the stream.
                    // Task.Run, because data that is already there would otherwise be read here, before returning.
                    streaming = true;
                    var requestId = message["id"]?.ToJsonString();
                    _ = Task.Run(() => ReadEventsAsync(stream, request, response, requestId));
                    return;
                }

                using var reader = new StreamReader(stream, McpMessages.Utf8);
                var text = await reader.ReadToEndAsync().ConfigureAwait(false);
                foreach (var reply in McpMessages.Parse(text)) _incoming.Enqueue(reply);
            }
            finally
            {
                if (!streaming)
                {
                    response?.Dispose();
                    request.Dispose();
                }
            }
        }

        /// <summary>
        /// Server-sent events: "data:" lines up to a blank line make one message. The stream is read to its end, even
        /// past the answer: servers should close it after answering, and on .NET Framework closing a response early
        /// blocks until the rest of it has arrived anyway. A stream that ends without the answer fails that request
        /// at once instead of at its timeout.
        /// </summary>
        async Task ReadEventsAsync(Stream stream, HttpRequestMessage request, HttpResponseMessage response, string? requestId)
        {
            bool answered = requestId is null;
            var data = new StringBuilder();
            string? problem = null;
            try
            {
                // Closing the transport ends streams still open; off this thread, as closing one can block.
                using var registration = _closed.Token.Register(() => Task.Run(response.Dispose));
                using var reader = new StreamReader(stream, McpMessages.Utf8);
                string? line;
                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (line.Length == 0)
                    {
                        Flush();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        if (data.Length > 0) data.Append('\n');
                        data.Append(line.Length > 5 && line[5] == ' ' ? line.Substring(6) : line.Substring(5));
                    }

                    // "event:", "id:", "retry:" and comments are not needed: every MCP event is a JSON-RPC message.
                }

                Flush();
            }
            catch (Exception ex)
            {
                // Background reading: nothing may escape. A broken stream is reported through the request below.
                problem = ex.Message;
            }
            finally
            {
                response.Dispose();
                request.Dispose();
            }

            if (!answered && !_closed.IsCancellationRequested && requestId is not null)
            {
                _lastProblem = "the event stream ended before the answer" + (problem is null ? "" : ": " + problem);
                _incoming.Enqueue(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = JsonNode.Parse(requestId),
                    ["error"] = new JsonObject { ["code"] = -32000, ["message"] = $"{_url}: {_lastProblem}" },
                });
            }

            void Flush()
            {
                if (data.Length == 0) return;
                foreach (var message in McpMessages.Parse(data.ToString()))
                {
                    if (message["method"] is null && message["id"]?.ToJsonString() == requestId) answered = true;
                    _incoming.Enqueue(message);
                }

                data.Clear();
            }
        }

        public Task<JsonObject?> ReceiveAsync(CancellationToken cancellationToken) => _incoming.DequeueAsync(cancellationToken);

        public void Dispose()
        {
            if (_sessionId is not null)
            {
                try
                {
                    // Ends the session on the server; servers that do not support it answer 405, which is fine.
                    using var request = NewRequest(HttpMethod.Delete);
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    _http.SendAsync(request, limit.Token).ContinueWith(t => t.Exception, TaskScheduler.Default).Wait(TimeSpan.FromSeconds(3));
                }
                catch (Exception ex) when (ex is AggregateException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }

            _closed.Cancel();
            _http.Dispose();
            _incoming.Complete();
        }
    }
}
