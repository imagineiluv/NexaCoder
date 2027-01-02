using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaSwarmer.Core;

namespace NexaSwarmer.Worker
{
    internal sealed class CommandResult
    {
        public int ExitCode { get; set; }
        public string Output { get; set; } = "";
        public string Error { get; set; } = "";
    }
    internal static class ProcessRunner
    {
        // No shell. Windows CRT-compatible quoting; callers provide every argument separately.
        public static string Quote(string value)
        {
            var b = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') b.Append('\\', slashes * 2 + 1);
                else b.Append('\\', slashes);
                b.Append(c); slashes = 0;
            }
            b.Append('\\', slashes * 2).Append('"'); return b.ToString();
        }

        public static async Task<CommandResult> RunAsync(string exe, string root, string[] args, int seconds, CancellationToken ct, string? removeEnvironment = null)
        {
            ct.ThrowIfCancellationRequested();
            var environment = OwnedProcess.RestrictedEnvironment(removeEnvironment == null ? null : new[] { removeEnvironment });
            using var owner = OwnedProcess.Start(exe, args, root, environment, true);
            var process = owner.Process;
            var stdout = DrainAsync(owner.StandardOutput!);
            var stderr = DrainAsync(owner.StandardError!);
            var deadline = Stopwatch.StartNew();
            while (!process.HasExited)
            {
                if (ct.IsCancellationRequested || deadline.Elapsed.TotalSeconds > seconds)
                {
                    owner.StopAndWait(TimeSpan.FromSeconds(3));
                    throw new OperationCanceledException("Owned command cancelled/timed out; tree exit verified. Review worktree before rerun.");
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
            owner.StopAndWait(TimeSpan.FromSeconds(3));
            var drained = Task.WhenAll(stdout, stderr);
            if (await Task.WhenAny(drained, Task.Delay(3000)).ConfigureAwait(false) != drained)
                throw new OperationCanceledException("Child process may retain output handles; execution is uncertain.");
            var values = await drained.ConfigureAwait(false);
            return new CommandResult { ExitCode = process.ExitCode, Output = values[0], Error = values[1] };
        }

        static async Task<string> DrainAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            var b = new StringBuilder();
            bool truncated = false;
            int n;
            while ((n = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                int count = Math.Min(n, 262144 - b.Length);
                b.Append(buffer, 0, count);
                if (count != n) truncated = true;
            }
            if (truncated) throw new IOException("Process output exceeded 256 KiB; refusing to use truncated evidence.");
            return b.ToString();
        }
    }
}
