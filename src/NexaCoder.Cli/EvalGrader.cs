using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Cli
{
    /// <summary>
    /// Grades a task's working folder after the agent ran. The checks run in this order, whatever their order in task.json:
    /// changedFiles (compared with the starting files), the text checks, build, test (after adding hidden/), testFails.
    /// </summary>
    internal static class EvalGrader
    {
        public static readonly HashSet<string> TextChecks = new(StringComparer.Ordinal)
        {
            "fileContains", "fileNotContains", "csharpValid", "match", "noMatch", "responseContains", "responseMatches",
        };

        public static readonly HashSet<string> KnownChecks = new(TextChecks.Concat(new[] { "changedFiles", "build", "test", "testFails" }), StringComparer.Ordinal);

        public static async Task<List<string>> GradeAsync(
            EvalTask task, string work, string response, IReadOnlyCollection<string> changed, BuildOptions build, CancellationToken cancellationToken,
            bool stopAtFirstFailure = false)
        {
            var checks = task.Checks.OfType<JsonObject>().ToList();
            var failures = new List<string>();

            foreach (var c in checks.Where(c => Type(c) == "changedFiles")) failures.AddRange(CheckChangedFiles(c, changed));
            failures.AddRange(Check(task.Checks, work, response));
            foreach (var c in checks.Where(c => !KnownChecks.Contains(Type(c)))) failures.Add($"unknown check type '{Type(c)}'");
            if (stopAtFirstFailure && failures.Count > 0) return failures;

            bool buildFails = false;
            foreach (var c in checks.Where(c => Type(c) == "build"))
            {
                var report = await RunCheckAsync(work, build, test: false, cancellationToken);
                if (report.Outcome != CheckOutcome.Passed)
                {
                    buildFails = true;
                    failures.Add("build: " + Describe(report));
                }
            }

            if (stopAtFirstFailure && failures.Count > 0) return failures;

            foreach (var c in checks.Where(c => Type(c) == "test"))
            {
                if (buildFails)
                {
                    failures.Add("test: not run, the build fails");
                    continue;
                }

                AddHiddenFiles(task, work);
                var report = await RunCheckAsync(work, build, test: true, cancellationToken);
                int? minPassed = c["minPassed"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;
                if (report.Outcome != CheckOutcome.Passed) failures.Add("test: " + Describe(report));
                else if (minPassed is int min && (report.Tests?.Passed ?? 0) < min)
                {
                    failures.Add(report.Tests is null
                        ? $"test: the number of passed tests is unknown (expected at least {min})"
                        : $"test: {report.Tests.Passed} passed, expected at least {min} (tests missing, or not in the project file)");
                }
            }

            if (stopAtFirstFailure && failures.Count > 0) return failures;

            foreach (var c in checks.Where(c => Type(c) == "testFails"))
            {
                var mutant = c["mutant"]?.ToString() ?? "";
                if (buildFails)
                {
                    failures.Add($"testFails {mutant}: not run, the build fails");
                    continue;
                }

                failures.AddRange(await CheckTestsCatchMutantAsync(task, work, mutant, build, cancellationToken));
            }

            return failures;
        }

        static string Type(JsonObject check) => check["type"]?.ToString() ?? "";

        /// <summary>
        /// The checks that need no build: fileContains / fileNotContains (path, value), csharpValid (path),
        /// match / noMatch (files: glob, pattern: regex), responseContains (value), responseMatches (pattern).
        /// Other check types are ignored here.
        /// </summary>
        internal static List<string> Check(JsonArray? checks, string work, string response)
        {
            var failures = new List<string>();
            if (checks is null) return failures;
            foreach (var c in checks.OfType<JsonObject>())
            {
                var type = Type(c);
                var path = c["path"]?.ToString();
                var value = c["value"]?.ToString() ?? "";
                var pattern = c["pattern"]?.ToString() ?? "";
                var full = path is null ? null : Path.Combine(work, path);
                string? FileText() => full is not null && File.Exists(full) ? File.ReadAllText(full) : null;

                switch (type)
                {
                    case "fileContains":
                        if (FileText() is not { } a) failures.Add($"{path} is missing");
                        else if (!a.Contains(value, StringComparison.Ordinal)) failures.Add($"{path} does not contain \"{value}\"");
                        break;
                    case "fileNotContains":
                        if (FileText() is { } b && b.Contains(value, StringComparison.Ordinal)) failures.Add($"{path} still contains \"{value}\"");
                        break;
                    case "csharpValid":
                        if (FileText() is not { } cs) failures.Add($"{path} is missing");
                        else if (SyntaxChecker.Errors(cs) is { Count: > 0 } errors) failures.Add($"{path} has syntax errors: {errors[0].Id} {errors[0].Message} (line {errors[0].Line})");
                        break;
                    case "match":
                    case "noMatch":
                        var files = c["files"]?.ToString() ?? "**/*";
                        var hit = FirstMatch(work, files, pattern);
                        if (type == "match" && hit is null) failures.Add($"no file matching {files} contains /{pattern}/");
                        if (type == "noMatch" && hit is not null) failures.Add($"{hit} still matches /{pattern}/");
                        break;
                    case "responseContains":
                        if (!response.Contains(value, StringComparison.OrdinalIgnoreCase)) failures.Add($"the answer does not mention \"{value}\"");
                        break;
                    case "responseMatches":
                        if (!Regex.IsMatch(response, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) failures.Add($"the answer does not match /{pattern}/");
                        break;
                }
            }

            return failures;
        }

        /// <summary>"file:line" of the first line matching <paramref name="pattern"/> in the files matching the glob, or null.</summary>
        static string? FirstMatch(string work, string glob, string pattern)
        {
            var regex = new Regex(pattern, RegexOptions.CultureInvariant);
            foreach (var file in new FileWalker(work).EnumerateFiles(work).OrderBy(f => f, StringComparer.Ordinal))
            {
                var relative = PathUtil.Relative(work, file);
                if (!Glob.IsMatch(glob, relative)) continue;
                var lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (regex.IsMatch(lines[i])) return $"{relative}:{i + 1}";
                }
            }

            return null;
        }

        internal static IEnumerable<string> CheckChangedFiles(JsonObject check, IReadOnlyCollection<string> changed)
        {
            var allow = (check["allow"] as JsonArray)?.Select(n => n?.ToString() ?? "").Where(g => g.Length > 0).ToList() ?? new List<string>();
            var outside = changed.Where(p => !allow.Any(g => Glob.IsMatch(g, p))).ToList();
            if (outside.Count == 0) yield break;
            var shown = string.Join(", ", outside.Take(5)) + (outside.Count > 5 ? $" and {outside.Count - 5} more" : "");
            yield return allow.Count == 0
                ? $"changed files although the task changes nothing: {shown}"
                : $"changed files the task does not allow: {shown} (allowed: {string.Join(", ", allow)})";
        }

        static async Task<List<string>> CheckTestsCatchMutantAsync(EvalTask task, string work, string mutant, BuildOptions build, CancellationToken cancellationToken)
        {
            var source = Path.Combine(task.Dir, mutant);
            if (mutant.Length == 0 || !Directory.Exists(source)) return new List<string> { $"testFails: mutant folder not found: {mutant}" };

            // Put the broken implementation in, run the tests, then put the files back.
            var saved = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(work, Compat.GetRelativePath(source, file));
                saved[target] = File.Exists(target) ? File.ReadAllBytes(target) : null;
            }

            CheckReport report;
            try
            {
                EvalTask.CopyDirectory(source, work);
                report = await RunCheckAsync(work, build, test: true, cancellationToken);
            }
            finally
            {
                foreach (var pair in saved)
                {
                    if (pair.Value is null) File.Delete(pair.Key);
                    else File.WriteAllBytes(pair.Key, pair.Value);
                }
            }

            var name = Path.GetFileName(mutant.TrimEnd('/', '\\'));
            if (report.Tests is { Failed: > 0 }) return new List<string>();
            if (report.Outcome == CheckOutcome.Passed) return new List<string> { $"testFails {name}: the tests still pass when the code is broken this way" };
            return new List<string> { $"testFails {name}: the tests did not run with the broken code: {Describe(report)}" };
        }

        public static async Task<CheckReport> RunCheckAsync(string work, BuildOptions build, bool test, CancellationToken cancellationToken)
        {
            var runner = new BuildRunner(work, build, new FileWalker(work));
            var job = await runner.PlanAsync(test, null, null, cancellationToken);
            if (job.Problem is not null) return new CheckReport(CheckOutcome.Unavailable, job.Problem);
            try
            {
                return await runner.RunAsync(job, Array.Empty<string>(), cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                return new CheckReport(CheckOutcome.Unavailable, ex.Message);
            }
        }

        /// <summary>The first lines of a failed build or test run: the result, then the first errors or failed tests.</summary>
        public static string Describe(CheckReport report)
        {
            if (report.Tests is { Failures: { Count: > 0 } } tests)
            {
                var names = tests.Failures.Take(3).Select(f => f.Name.Split('.').Reverse().Take(2).Reverse().Aggregate((a, b) => a + "." + b));
                return $"{tests.Failed} failed: {string.Join(", ", names)}" + (tests.Failures.Count > 3 ? ", ..." : "");
            }

            var lines = report.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(2).ToList();
            var text = string.Join(" | ", lines);
            return text.Length > 300 ? text.Substring(0, 300) + "..." : text;
        }

        /// <summary>
        /// Copies hidden/ into the working folder. A C# file in a classic project (one that lists its files) is added to
        /// that project file, so it compiles; SDK-style projects pick it up by themselves.
        /// </summary>
        public static void AddHiddenFiles(EvalTask task, string work)
        {
            if (!Directory.Exists(task.HiddenDir)) return;
            foreach (var file in EvalTask.CopyDirectory(task.HiddenDir, work))
            {
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) AddToProject(work, file);
            }
        }

        /// <summary>Adds &lt;Compile Include="..."/&gt; for <paramref name="file"/> to the nearest classic project file above it.</summary>
        public static void AddToProject(string work, string file)
        {
            var root = Path.GetFullPath(work).TrimEnd('\\', '/');
            var dir = Path.GetDirectoryName(Path.GetFullPath(file));
            string? project = null;
            while (dir is not null && dir.Length >= root.Length)
            {
                project = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.csproj").OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault() : null;
                if (project is not null) break;
                dir = Path.GetDirectoryName(dir);
            }

            if (project is null) return;
            var bytes = File.ReadAllBytes(project);
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));

            var include = Compat.GetRelativePath(Path.GetDirectoryName(project)!, file).Replace('/', '\\');
            var existing = Regex.Matches(text, @"<Compile\s+Include=""([^""]*)""", RegexOptions.IgnoreCase);
            if (existing.Count == 0) return; // SDK-style: every .cs file under the project compiles
            if (existing.Cast<Match>().Any(m => string.Equals(m.Groups[1].Value.Replace('/', '\\'), include, StringComparison.OrdinalIgnoreCase))) return;

            // Insert a whole element before the first Compile item, with its indentation.
            int at = existing[0].Index;
            int lineStart = text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
            var indent = text.Substring(lineStart, at - lineStart);
            if (indent.Trim().Length > 0) indent = "    ";
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            text = text.Insert(lineStart, $"{indent}<Compile Include=\"{include}\" />{newline}");

            var output = new UTF8Encoding(bom).GetBytes(text);
            File.WriteAllBytes(project, bom ? new UTF8Encoding(true).GetPreamble().Concat(output).ToArray() : output);
        }

        /// <summary>The repository's files (as the agent's tools see them) with their contents, by '/' path. Test results are left out.</summary>
        public static Dictionary<string, byte[]> Snapshot(string work)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in new FileWalker(work).EnumerateFiles(work))
            {
                var relative = PathUtil.Relative(work, file);
                if (relative.Split('/').Any(part => part.Equals("TestResults", StringComparison.OrdinalIgnoreCase))) continue;
                files[relative] = File.ReadAllBytes(file);
            }

            return files;
        }

        /// <summary>Paths added, removed or changed between two snapshots, sorted.</summary>
        public static List<string> Changes(IReadOnlyDictionary<string, byte[]> before, IReadOnlyDictionary<string, byte[]> after) =>
            before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(p => !before.TryGetValue(p, out var a) || !after.TryGetValue(p, out var b) || !a.SequenceEqual(b))
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
    }
}
