using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core;
using NexaCoder.Core.Mcp;

namespace NexaCoder.Tools.Screen
{
    /// <summary>Something about a window that the model can be told in these words.</summary>
    public sealed class ScreenException : Exception
    {
        public ScreenException(string message, Exception? inner = null) : base(message, inner) { }

        /// <summary>The question was asked and no answer came: what it asked for may have been done.</summary>
        public bool Unanswered { get; init; }
    }

    /// <summary>Answers what is on the screen: "windows", "read" and "table", as nexacoder-screen.exe does.</summary>
    public interface IScreen : IDisposable
    {
        /// <exception cref="ScreenException">It could not be read; the message says why.</exception>
        Task<JsonNode> AskAsync(string method, JsonObject parameters, CancellationToken cancellationToken);
    }

    /// <summary>
    /// nexacoder-screen.exe, started with the first question and kept, as its numbers for the controls are only good while it runs.
    /// It is another process because a program that hangs can hang whoever reads its window: then it is stopped and started again.
    /// </summary>
    public sealed class ScreenProcess : IScreen
    {
        readonly string _program;
        readonly Func<int> _seconds;
        readonly SemaphoreSlim _one = new(1, 1);
        IMcpTransport? _transport;
        int _last;

        public ScreenProcess(Func<int> seconds, string? program = null)
        {
            _seconds = seconds;
            _program = program ?? Path.Combine(AppContext.BaseDirectory, "nexacoder-screen.exe");
        }

        /// <summary>A single call into the other program can take this long before Windows gives it up, after the time for the whole window has passed.</summary>
        internal int MoreSeconds { get; init; } = 15;

        public async Task<JsonNode> AskAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
        {
            await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
            int seconds = Math.Max(1, _seconds());
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bool asked = false;
            try
            {
                limit.CancelAfter(TimeSpan.FromSeconds(seconds + MoreSeconds));
                parameters["seconds"] = seconds;
                int id = ++_last;
                var transport = _transport ??= await StartAsync(limit.Token).ConfigureAwait(false);
                asked = true;
                await transport.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, limit.Token).ConfigureAwait(false);
                while (true)
                {
                    var answer = await transport.ReceiveAsync(limit.Token).ConfigureAwait(false) ?? throw new IOException(transport.Diagnostics);
                    if ((int?)answer["id"] != id) continue;
                    if (answer["error"] is JsonObject error) throw new ScreenException((string?)error["message"] ?? "The window could not be read.");
                    return answer["result"] ?? new JsonObject();
                }
            }
            catch (OperationCanceledException)
            {
                Stop();
                cancellationToken.ThrowIfCancellationRequested();
                throw new ScreenException($"The window did not answer within {seconds + MoreSeconds} second{(seconds + MoreSeconds == 1 ? "" : "s")}: its program is busy or hangs.") { Unanswered = asked };
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or McpException)
            {
                Stop();
                throw new ScreenException($"nexacoder-screen.exe ended ({ex.Message.Trim()}). Ask again: it is started anew.", ex) { Unanswered = asked };
            }
            finally
            {
                _one.Release();
            }
        }

        async Task<IMcpTransport> StartAsync(CancellationToken cancellationToken)
        {
            if (!File.Exists(_program)) throw new ScreenException($"{_program} is missing: it belongs next to the program.");
            var transport = new StdioTransport(_program, Array.Empty<string>(), new System.Collections.Generic.Dictionary<string, string>(), Path.GetDirectoryName(_program)!);
            await transport.StartAsync(cancellationToken).ConfigureAwait(false);
            return transport;
        }

        void Stop()
        {
            _transport?.Dispose();
            _transport = null;
        }

        public void Dispose() => Stop();
    }
}
