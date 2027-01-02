using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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
            using var process = new Process { StartInfo = new ProcessStartInfo
            {
                FileName = exe, WorkingDirectory = root, Arguments = string.Join(" ", args.Select(Quote)),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            }};
            // Block Git terminal prompting, avoid inheritance of a caller's repository environment.
            foreach (var n in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES" })
                process.StartInfo.EnvironmentVariables.Remove(n);
            process.StartInfo.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            if (!string.IsNullOrEmpty(removeEnvironment)) process.StartInfo.EnvironmentVariables.Remove(removeEnvironment);
            ct.ThrowIfCancellationRequested();
            if (!process.Start()) throw new IOException("Failed to start trusted executable.");
            var stdout = DrainAsync(process.StandardOutput);
            var stderr = DrainAsync(process.StandardError);
            var deadline = Stopwatch.StartNew();
            while (!process.HasExited)
            {
                if (ct.IsCancellationRequested || deadline.Elapsed.TotalSeconds > seconds)
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    process.WaitForExit(3000);
                    throw new OperationCanceledException("Process stopped or timed out; review child process state before rerun.");
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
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
