using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Build
{
    /// <summary>
    /// The commands in build.checks: which changed files a check covers, and running one like a build, so that a failure
    /// can go back to the model and a missing program is reported once.
    /// </summary>
    public static class FileChecks
    {
        /// <summary>The shell's exit code when it cannot find the program (cmd.exe, /bin/sh).</summary>
        static int NotFound => Compat.IsWindows ? 9009 : 127;

        const int HeadLines = 20;

        /// <summary>The entries that can run: a command and at least one glob.</summary>
        public static IReadOnlyList<FileCheck> Usable(BuildOptions build) =>
            (build.Checks ?? new List<FileCheck>())
                .Where(c => c is not null && (c.Command ?? "").Trim().Length > 0 && Patterns(c).Count > 0)
                .ToList();

        public static string NameOf(FileCheck check) => check.Name is { } name && name.Trim().Length > 0 ? name.Trim() : check.Command.Trim();

        /// <summary>
        /// The changed files the check covers, relative to the root with '/'. A glob with a '/' is matched against the path
        /// from the root, one without against the file name in any folder ("*.workflow").
        /// </summary>
        public static IReadOnlyList<string> Covered(FileCheck check, string root, IEnumerable<string> changed)
        {
            var globs = Patterns(check);
            return changed
                .Where(p => PathUtil.IsUnder(root, p))
                .Select(p => PathUtil.Relative(root, p))
                .Where(relative =>
                {
                    var name = relative.Substring(relative.LastIndexOf('/') + 1);
                    return globs.Any(g => Glob.IsMatch(g, g.IndexOf('/') >= 0 ? relative : name));
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static List<string> Patterns(FileCheck check) =>
            (check.Files ?? new List<string>())
                .Select(f => PathUtil.ToSlash((f ?? "").Trim()))
                .Select(f => f.StartsWith("./", StringComparison.Ordinal) ? f.Substring(2) : f.TrimStart('/'))
                .Where(f => f.Length > 0)
                .ToList();

        /// <summary>Runs the command in the root. Exit code 0 passes; a missing program or a timeout checks nothing.</summary>
        public static async Task<CheckReport> RunAsync(FileCheck check, string root, TimeSpan timeout, int maxChars, CancellationToken cancellationToken)
        {
            var command = check.Command.Trim();
            var name = NameOf(check);

            // cmd.exe answers a missing program with exit code 1 on newer Windows, like a check that found problems.
            if (MissingProgram(command, root) is { } program)
            {
                return new CheckReport(CheckOutcome.Unavailable, $"{name}: the program \"{program}\" was not found (build.checks command: {command}).")
                {
                    ProblemIsPermanent = true,
                };
            }

            ProcessResult result;
            try
            {
                result = await ProcessRunner.RunShellAsync(command, root, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                return new CheckReport(CheckOutcome.Unavailable, $"{name} could not start: {ex.Message}") { ProblemIsPermanent = true };
            }

            var seconds = result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
            if (result.TimedOut)
            {
                var limit = timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture);
                return new CheckReport(CheckOutcome.Unavailable, $"{name} did not finish in {limit}s and was stopped (build.checks timeoutSeconds).");
            }

            if (result.ExitCode == NotFound)
            {
                return new CheckReport(CheckOutcome.Unavailable, $"{name}: the program in \"{command}\" was not found. {FirstLine(result.Lines)}".TrimEnd())
                {
                    ProblemIsPermanent = true,
                };
            }

            if (result.ExitCode == 0) return new CheckReport(CheckOutcome.Passed, $"{name} passed ({seconds}s).");
            return new CheckReport(CheckOutcome.Failed, $"{name} failed: exit code {result.ExitCode} ({seconds}s).\n" + Output(result.Lines, Math.Max(1000, maxChars)));
        }

        static string FirstLine(IReadOnlyList<string> lines) => lines.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";

        /// <summary>Commands cmd.exe runs itself, without a program file.</summary>
        static readonly string[] Builtins =
        {
            "assoc", "call", "cd", "chdir", "cls", "color", "copy", "date", "del", "dir", "echo", "endlocal", "erase", "exit", "for",
            "ftype", "goto", "if", "md", "mkdir", "mklink", "move", "path", "pause", "popd", "prompt", "pushd", "rd", "rem", "ren",
            "rename", "rmdir", "set", "setlocal", "shift", "start", "time", "title", "type", "ver", "verify", "vol",
        };

        /// <summary>
        /// The program a command line starts, when cmd.exe would not find it: a path that does not exist from the root, or a
        /// name that is neither in the root nor on PATH (with PATHEXT). Null when it is found, built in, or cannot be told.
        /// </summary>
        internal static string? MissingProgram(string command, string root)
        {
            if (!Compat.IsWindows) return null;
            var text = command.TrimStart('@', ' ', '\t');
            string program;
            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = text.IndexOf('"', 1);
                if (end < 0) return null;
                program = text.Substring(1, end - 1).Trim();
            }
            else
            {
                int end = text.IndexOfAny(new[] { ' ', '\t', '&', '|', '<', '>', '(', ',', ';', '=' });
                program = end < 0 ? text : text.Substring(0, end);
            }

            // Variables and odd names: let cmd.exe decide.
            if (program.Length == 0 || program.IndexOfAny(new[] { '%', '!', '^', '*', '?' }) >= 0 || program.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0) return null;
            if (Builtins.Contains(program, StringComparer.OrdinalIgnoreCase)) return null;

            var extensions = new[] { "" }.Concat((Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';').Select(e => e.Trim()).Where(e => e.StartsWith(".", StringComparison.Ordinal))).ToList();
            bool Exists(string path)
            {
                try
                {
                    return extensions.Any(e => System.IO.File.Exists(path + e));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
                {
                    return false;
                }
            }

            if (program.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) return Exists(System.IO.Path.Combine(root, program)) ? null : program;

            // Like cmd.exe: the current folder first (unless NoDefaultCurrentDirectoryInExePath is set), then PATH.
            var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(f => f.Trim().Trim('"')).Where(f => f.Length > 0).ToList();
            if (Environment.GetEnvironmentVariable("NoDefaultCurrentDirectoryInExePath") is null) folders.Insert(0, root);
            return folders.Any(f => Exists(System.IO.Path.Combine(f, program))) ? null : program;
        }

        /// <summary>The output, keeping its start and above all its end (summaries come last) when it is long.</summary>
        static string Output(IReadOnlyList<string> lines, int maxChars)
        {
            if (!lines.Any(l => l.Trim().Length > 0)) return "(no output)";
            var sb = new StringBuilder();
            int total = lines.Sum(l => l.Length + 1);
            if (total <= maxChars)
            {
                foreach (var line in lines) sb.Append(line).Append('\n');
                return sb.ToString().TrimEnd();
            }

            int head = 0, used = 0;
            while (head < lines.Count && head < HeadLines && used + lines[head].Length + 1 <= maxChars / 4) used += lines[head++].Length + 1;

            int tail = lines.Count, tailUsed = 0;
            while (tail > head && tailUsed + lines[tail - 1].Length + 1 <= maxChars - used) tailUsed += lines[--tail].Length + 1;

            for (int i = 0; i < head; i++) sb.Append(lines[i]).Append('\n');
            sb.Append($"... [{tail - head} lines omitted] ...\n");
            for (int i = tail; i < lines.Count; i++) sb.Append(lines[i]).Append('\n');
            return sb.ToString().TrimEnd();
        }
    }
}
