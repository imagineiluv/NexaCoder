using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Build
{
    public sealed class ProcessResult
    {
        public ProcessResult(int exitCode, IReadOnlyList<string> lines, bool timedOut, TimeSpan duration, bool truncated)
        {
            ExitCode = exitCode;
            Lines = lines;
            TimedOut = timedOut;
            Duration = duration;
            Truncated = truncated;
        }

        public int ExitCode { get; }

        /// <summary>Standard output and standard error, in the order the lines arrived.</summary>
        public IReadOnlyList<string> Lines { get; }

        public bool TimedOut { get; }
        public TimeSpan Duration { get; }

        /// <summary>True when the output was longer than the line limit and the middle was dropped.</summary>
        public bool Truncated { get; }

        public string Text => string.Join("\n", Lines);
    }

    /// <summary>
    /// Runs a console program without a window and collects its output. Standard input is closed, so a program
    /// that asks a question gets end-of-file instead of waiting forever. On timeout or cancellation termination of the
    /// process tree is attempted (MSBuild and test hosts start child processes). This is best-effort cleanup, not a sandbox.
    /// </summary>
    public static class ProcessRunner
    {
        static readonly Regex AnsiEscape = new("\u001B\\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

        /// <summary>Environment for every child: English messages (models know them best), no banners, no prompts.</summary>
        public static readonly IReadOnlyDictionary<string, string> DefaultEnvironment = new Dictionary<string, string>
        {
            ["DOTNET_CLI_UI_LANGUAGE"] = "en",
            ["VSLANG"] = "1033",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["MSBUILDTERMINALLOGGER"] = "off",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_PAGER"] = "cat",
        };

        public static async Task<ProcessResult> RunAsync(
            string fileName,
            string arguments,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? environment = null,
            int maxLines = 20000)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var pair in DefaultEnvironment) psi.EnvironmentVariables[pair.Key] = pair.Value;
            if (environment is not null)
            {
                foreach (var pair in environment) psi.EnvironmentVariables[pair.Key] = pair.Value;
            }

            var sink = new LineSink(Math.Max(100, maxLines));
            var exited = new TaskCompletionSource<bool>();
            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Exited += (_, _) => exited.TrySetResult(true);

            var watch = Stopwatch.StartNew();
            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException($"Cannot start {fileName}: {ex.Message}", ex);
            }

            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The program exited already.
            }

            var stdout = PumpAsync(process.StandardOutput.BaseStream, sink);
            var stderr = PumpAsync(process.StandardError.BaseStream, sink);
            if (process.HasExited) exited.TrySetResult(true);

            bool timedOut = false;
            using (var timer = new CancellationTokenSource(timeout))
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, cancellationToken))
            {
                var stopped = new TaskCompletionSource<bool>();
                using (stop.Token.Register(() => stopped.TrySetResult(true)))
                {
                    if (await Task.WhenAny(exited.Task, stopped.Task).ConfigureAwait(false) != exited.Task)
                    {
                        timedOut = !cancellationToken.IsCancellationRequested;
                        KillTree(process);
                        await Task.WhenAny(exited.Task, Task.Delay(5000)).ConfigureAwait(false);
                    }
                }
            }

            // Give the readers a moment to drain. A child that inherited the output pipes (a build server)
            // can keep them open after the program exits, so do not wait for end-of-file forever.
            await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(3000)).ConfigureAwait(false);
            watch.Stop();
            cancellationToken.ThrowIfCancellationRequested();

            int exitCode;
            try
            {
                exitCode = process.HasExited ? process.ExitCode : -1;
            }
            catch (InvalidOperationException)
            {
                exitCode = -1;
            }

            return sink.ToResult(exitCode, timedOut, watch.Elapsed);
        }

        /// <summary>Runs a command line with cmd.exe (Windows) or /bin/sh.</summary>
        public static Task<ProcessResult> RunShellAsync(
            string command, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken, int maxLines = 20000)
        {
            return Compat.IsWindows
                ? RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /s /c \"" + command + "\"", workingDirectory, timeout, cancellationToken, null, maxLines)
                : RunAsync("/bin/sh", "-c " + QuoteArgument(command), workingDirectory, timeout, cancellationToken, null, maxLines);
        }

        /// <summary>Quotes one argument the way CommandLineToArgvW and the C runtime read it back.</summary>
        public static string QuoteArgument(string value)
        {
            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '"', '\n' }) < 0) return value;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (var c in value)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                }
                else
                {
                    sb.Append('\\', backslashes);
                }

                backslashes = 0;
                sb.Append(c);
            }

            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        static async Task PumpAsync(Stream stream, LineSink sink)
        {
            var buffer = new byte[8192];
            var line = new MemoryStream();
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] == (byte)'\n')
                        {
                            sink.Add(line.ToArray());
                            line.SetLength(0);
                        }
                        else
                        {
                            line.WriteByte(buffer[i]);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The process was killed or disposed while we were reading.
            }

            if (line.Length > 0) sink.Add(line.ToArray());
        }

        public static void KillTree(Process process)
        {
            if (Compat.IsWindows)
            {
                try
                {
                    var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"), $"/PID {process.Id} /T /F")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using var kill = Process.Start(psi);
                    kill?.WaitForExit(10000);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Fall back to killing the main process only.
                }
            }

            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // It exited meanwhile.
            }
        }

        /// <summary>Decodes each line on its own: one program may write UTF-8 while another writes the ANSI code page.</summary>
        sealed class LineSink
        {
            readonly object _gate = new();
            readonly int _max;
            readonly List<string> _head = new();
            readonly Queue<string> _tail = new();
            int _dropped;

            public LineSink(int max) => _max = max;

            public void Add(byte[] bytes)
            {
                var text = TextFile.Decode(bytes).Text.TrimEnd('\r', '\n');
                if (text.IndexOf('\u001B') >= 0) text = AnsiEscape.Replace(text, "");
                lock (_gate)
                {
                    // Keep the first half and the last half; build errors are usually at the end.
                    if (_head.Count < _max / 2)
                    {
                        _head.Add(text);
                        return;
                    }

                    _tail.Enqueue(text);
                    if (_tail.Count > _max - _max / 2)
                    {
                        _tail.Dequeue();
                        _dropped++;
                    }
                }
            }

            public ProcessResult ToResult(int exitCode, bool timedOut, TimeSpan duration)
            {
                lock (_gate)
                {
                    var lines = new List<string>(_head.Count + _tail.Count + 1);
                    lines.AddRange(_head);
                    if (_dropped > 0) lines.Add($"... [{_dropped} lines omitted] ...");
                    lines.AddRange(_tail);
                    return new ProcessResult(exitCode, lines, timedOut, duration, _dropped > 0);
                }
            }
        }
    }
}
