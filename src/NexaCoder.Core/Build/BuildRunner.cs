using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Build
{
    public enum CheckOutcome
    {
        Passed,
        Failed,

        /// <summary>Nothing could be checked: no target, no build tool, a timeout, or the build setup is broken.</summary>
        Unavailable,
    }

    /// <summary>A planned build or test run: what to start, and how to describe it.</summary>
    public sealed class CheckJob
    {
        public bool IsTest { get; set; }

        /// <summary>Set when nothing can run; the reason for the model and the user.</summary>
        public string? Problem { get; set; }

        /// <summary>The problem will not go away by itself during the session (no project, no build tool).</summary>
        public bool ProblemIsPermanent { get; set; }

        public BuildTarget? Target { get; set; }

        /// <summary>True when the job checks the repository's default target (not one project the model picked).</summary>
        public bool IsDefaultTarget { get; set; }

        /// <summary>"dotnet", "msbuild" or "custom".</summary>
        public string Tool { get; set; } = "";

        public string FileName { get; set; } = "";
        public string Arguments { get; set; } = "";
        public string WorkingDirectory { get; set; } = "";

        /// <summary>Short form for the user and the model, e.g. "dotnet build App.sln".</summary>
        public string Display { get; set; } = "";

        public string? Filter { get; set; }

        /// <summary>A custom command cannot prove it selected every test merely because its filter argument is absent.</summary>
        public bool IsFullTestScope => IsTest && IsDefaultTarget && Filter is null && Tool != "custom";
        public string? VsTestPath { get; set; }
        public string? ResultsDirectory { get; set; }
    }

    public sealed class CheckReport
    {
        public CheckReport(CheckOutcome outcome, string text)
        {
            Outcome = outcome;
            Text = text;
        }

        public CheckOutcome Outcome { get; }

        /// <summary>The report for the model: what ran, the result, and errors or failing tests with locations.</summary>
        public string Text { get; }

        public IReadOnlyList<BuildDiagnostic> Diagnostics { get; set; } = Array.Empty<BuildDiagnostic>();
        public TestRunSummary? Tests { get; set; }

        /// <summary>Fingerprint of the observed working-tree inputs, null when the run could not be attributed to stable inputs.</summary>
        public string? InputFingerprint { get; set; }

        /// <summary>The build failed only with NuGet, .NET SDK or MSBuild errors (no source code errors).</summary>
        public bool OnlySetupErrors { get; set; }

        public bool ProblemIsPermanent { get; set; }

        /// <summary>The code was built and the filter matched no test: the call was wrong, not the code.</summary>
        public bool NoTestMatched { get; set; }
    }

    /// <summary>
    /// Builds and tests the repository the way a developer would on this machine: dotnet build/test for SDK-style
    /// projects, MSBuild.exe and vstest.console.exe from Visual Studio otherwise, or the commands in the config.
    /// Reports are short and point at file:line, so small local models can act on them.
    /// </summary>
    public sealed class BuildRunner
    {
        const int MaxErrorsShown = 10;
        const int MaxSnippets = 10;
        const int MaxFailuresShown = 10;

        // "at A.B() in C:\r\a.cs:line 42"; the .NET Framework translates "in" and "line" ("파일 C:\r\a.cs:줄 42").
        static readonly Regex StackLocation = new(@"\s\S+\s(?<path>(?:[A-Za-z]:[\\/]|/)[^:]+):\S+?\s*(?<line>\d+)\s*$", RegexOptions.Compiled);

        // "... Line number '12' and line position '15'.", in the language of Windows.
        static readonly Regex XamlPosition = new(@"XamlParseException\b.*?'(?<line>\d+)'\D{1,60}'\d+'", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);

        /// <summary>A shorter message is said again.</summary>
        const int RepeatedMessage = 120;

        /// <summary>The places of a stack trace that are in repository files, the innermost first.</summary>
        public static IEnumerable<(string Path, int Line)> Frames(string? stackTrace, string root)
        {
            foreach (var line in (stackTrace ?? "").Split('\n'))
            {
                var m = StackLocation.Match(line);
                if (!m.Success || !int.TryParse(m.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number <= 0) continue;
                string path;
                try { path = Path.GetFullPath(m.Groups["path"].Value); }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { continue; }
                if (PathUtil.IsUnder(root, path)) yield return (path, number);
            }
        }
        static readonly char[] FilterOperators = { '=', '~', '!', '|', '&', '(', ')' };

        readonly string _root;
        readonly BuildOptions _options;
        readonly FileWalker _walker;

        public BuildRunner(string root, BuildOptions options, FileWalker walker)
        {
            _root = root;
            _options = options;
            _walker = walker;
        }

        TimeSpan Timeout => TimeSpan.FromSeconds(Math.Max(10, _options.TimeoutSeconds));

        string Configuration => _options.Configuration is { Length: > 0 } c ? c : "Debug";

        public async Task<CheckJob> PlanAsync(bool test, string? project, string? filter, CancellationToken cancellationToken)
        {
            var job = new CheckJob { IsTest = test, WorkingDirectory = _root, Filter = NormalizeFilter(filter) };
            bool explicitProject = project is { Length: > 0 } && project.Trim().Length > 0;

            var custom = test ? _options.TestCommand : _options.BuildCommand;
            if (custom is { Length: > 0 } && custom.Trim().Length > 0)
            {
                job.Tool = "custom";
                job.IsDefaultTarget = !explicitProject;
                job.ResultsDirectory = test ? NewResultsDirectory() : null;
                var command = custom.Trim().Replace("{configuration}", Configuration);
                if (job.ResultsDirectory is not null) command = command.Replace("{results}", job.ResultsDirectory);
                command = command.Replace("{filter}", job.Filter ?? "");
                job.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                job.Arguments = "/d /s /c \"" + command + "\"";
                job.Display = command;
                return job;
            }

            var targetPath = BuildTarget.Find(_root, project, _options.Target, _walker, out var problem);
            if (targetPath is null)
            {
                job.Problem = problem;
                job.ProblemIsPermanent = !explicitProject;
                return job;
            }

            var target = BuildTarget.Load(targetPath);
            job.Target = target;
            if (!explicitProject)
            {
                job.IsDefaultTarget = true;
            }
            else
            {
                var defaultPath = BuildTarget.Find(_root, null, _options.Target, _walker, out _);
                job.IsDefaultTarget = defaultPath is not null && PathUtil.Comparer.Equals(defaultPath, targetPath);
            }

            var tool = (_options.Tool ?? "auto").Trim().ToLowerInvariant();
            string? dotnet = null, msbuild = null;
            if (tool is "dotnet" or "auto") dotnet = await Toolchain.FindDotnetSdkAsync(cancellationToken).ConfigureAwait(false);
            if (tool == "msbuild" || (tool == "auto" && (dotnet is null || !target.AllSdkStyle)))
            {
                msbuild = await Toolchain.FindMsBuildAsync(_options.MsBuildPath, cancellationToken).ConfigureAwait(false);
            }

            bool useDotnet = tool switch
            {
                "dotnet" => true,
                "msbuild" => false,
                _ => dotnet is not null && (target.AllSdkStyle || msbuild is null),
            };

            var targetDisplay = PathUtil.Relative(_root, target.FullPath);
            if (useDotnet)
            {
                if (dotnet is null)
                {
                    job.Problem = "No .NET SDK found (dotnet --list-sdks lists nothing). Install the .NET SDK, or set build.tool to \"msbuild\".";
                    job.ProblemIsPermanent = true;
                    return job;
                }

                job.Tool = "dotnet";
                job.FileName = dotnet;
                var args = new StringBuilder(test ? "test " : "build ");
                args.Append(ProcessRunner.QuoteArgument(target.FullPath)).Append(" -nologo -v q -p:GenerateFullPaths=true");
                if (!test) args.Append(" -clp:NoSummary");
                if (_options.Configuration is { Length: > 0 }) args.Append(" -c ").Append(ProcessRunner.QuoteArgument(_options.Configuration));
                if (test)
                {
                    job.ResultsDirectory = NewResultsDirectory();
                    args.Append(" --results-directory ").Append(ProcessRunner.QuoteArgument(job.ResultsDirectory)).Append(" --logger trx");
                    if (job.Filter is not null) args.Append(" --filter ").Append(ProcessRunner.QuoteArgument(job.Filter));
                }

                job.Arguments = args.ToString();
                job.Display = $"dotnet {(test ? "test" : "build")} {targetDisplay}" + (job.Filter is not null ? $" --filter \"{job.Filter}\"" : "");
                return job;
            }

            if (msbuild is null)
            {
                job.Problem = tool == "msbuild" && _options.MsBuildPath is { Length: > 0 }
                    ? $"build.msbuildPath does not exist: {_options.MsBuildPath}"
                    : "No build tool found: neither a .NET SDK (dotnet) nor MSBuild.exe from Visual Studio or Build Tools. " +
                      "Install one of them, set build.msbuildPath, or set build.buildCommand in nexacoder.json.";
                job.ProblemIsPermanent = true;
                return job;
            }

            job.Tool = "msbuild";
            job.FileName = msbuild;
            job.Arguments = MsBuildArguments(target.FullPath);
            job.Display = $"MSBuild {targetDisplay}";
            if (test)
            {
                job.VsTestPath = await Toolchain.FindVsTestAsync(_options.VsTestPath, cancellationToken).ConfigureAwait(false);
                if (job.VsTestPath is null)
                {
                    job.Problem = "vstest.console.exe was not found (it comes with Visual Studio's testing tools). " +
                                  "Set build.vsTestPath, or set build.testCommand in nexacoder.json.";
                    job.ProblemIsPermanent = true;
                    return job;
                }

                job.ResultsDirectory = NewResultsDirectory();
                job.Display = $"MSBuild {targetDisplay} + vstest.console" + (job.Filter is not null ? $" /TestCaseFilter:\"{job.Filter}\"" : "");
            }

            return job;
        }

        string MsBuildArguments(string target)
        {
            var args = new StringBuilder(ProcessRunner.QuoteArgument(target));
            args.Append(" -restore -p:RestorePackagesConfig=true -nologo -v:q -clp:NoSummary -m -p:GenerateFullPaths=true");
            if (_options.Configuration is { Length: > 0 }) args.Append(' ').Append(ProcessRunner.QuoteArgument("-p:Configuration=" + _options.Configuration));
            return args.ToString();
        }

        /// <summary>Runs a planned job. Call PlanAsync first and check its Problem.</summary>
        public async Task<CheckReport> RunAsync(CheckJob job, IReadOnlyCollection<string> changedFiles, CancellationToken cancellationToken)
        {
            if (job.Problem is not null) return new CheckReport(CheckOutcome.Unavailable, job.Problem) { ProblemIsPermanent = job.ProblemIsPermanent };
            try
            {
                using var observation = new VerificationInputs(job.WorkingDirectory);
                var report = !job.IsTest ? await BuildAsync(job, changedFiles, cancellationToken).ConfigureAwait(false)
                    : job.Tool == "msbuild" ? await MsBuildTestAsync(job, changedFiles, cancellationToken).ConfigureAwait(false)
                    : await DotnetTestAsync(job, changedFiles, cancellationToken).ConfigureAwait(false);
                report.InputFingerprint = observation.StableFingerprint();
                if (report.InputFingerprint is null)
                    return new CheckReport(CheckOutcome.Unavailable, "Verification unavailable: inputs changed during the run or could not be fingerprinted. Rerun on stable inputs.\n" + report.Text)
                    { Tests = report.Tests, Diagnostics = report.Diagnostics, OnlySetupErrors = report.OnlySetupErrors };
                return report;
            }
            finally
            {
                if (job.ResultsDirectory is not null) TryDelete(job.ResultsDirectory);
            }
        }

        async Task<CheckReport> BuildAsync(CheckJob job, IReadOnlyCollection<string> changedFiles, CancellationToken cancellationToken)
        {
            var run = await ProcessRunner.RunAsync(job.FileName, job.Arguments, job.WorkingDirectory, Timeout, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut) return TimedOut("Build", job, run);
            var diagnostics = BuildOutputParser.Parse(run.Lines, job.WorkingDirectory);
            return BuildReport(job, run, diagnostics, changedFiles);
        }

        CheckReport BuildReport(CheckJob job, ProcessResult run, IReadOnlyList<BuildDiagnostic> diagnostics, IReadOnlyCollection<string> changedFiles, string what = "Build")
        {
            var errors = diagnostics.Where(d => d.IsError).ToList();
            var warnings = diagnostics.Where(d => !d.IsError).ToList();
            bool failed = run.ExitCode != 0 || errors.Count > 0;
            var sb = new StringBuilder();
            sb.Append(failed ? $"{what} FAILED" : $"{what} succeeded").Append(": ").Append(job.Display)
              .Append($" ({Seconds(run.Duration)}). {Count(errors.Count, "error")}, {Count(warnings.Count, "warning")}.\n");

            if (failed && errors.Count == 0)
            {
                sb.Append($"Exit code {run.ExitCode}, but no error lines were found. Last lines of the output:\n");
                AppendTail(sb, run.Lines, 30);
                return new CheckReport(CheckOutcome.Failed, sb.ToString().TrimEnd()) { Diagnostics = diagnostics };
            }

            if (errors.Count > 1) sb.Append("Fix from the top: the first error often causes others.\n");
            AppendDiagnostics(sb, errors, MaxErrorsShown, withSnippets: true, changedFiles);
            bool onlySetup = errors.Count > 0 && errors.All(e => e.IsSetupProblem);
            if (onlySetup)
            {
                sb.Append("These errors come from the build setup (NuGet packages, the .NET SDK or MSBuild), not from source code. " +
                          "Do not change project files to work around them unless the task is about that; tell the user.\n");
            }

            if (!failed)
            {
                var relevant = warnings.Where(w => w.File is not null && changedFiles.Contains(w.File, PathUtil.Comparer)).ToList();
                if (relevant.Count > 0)
                {
                    sb.Append("Warnings in files you changed:\n");
                    AppendDiagnostics(sb, relevant, 10, withSnippets: false);
                }
            }

            return new CheckReport(failed ? CheckOutcome.Failed : CheckOutcome.Passed, sb.ToString().TrimEnd())
            {
                Diagnostics = diagnostics,
                OnlySetupErrors = onlySetup,
            };
        }

        async Task<CheckReport> DotnetTestAsync(CheckJob job, IReadOnlyCollection<string> changedFiles, CancellationToken cancellationToken)
        {
            var run = await ProcessRunner.RunAsync(job.FileName, job.Arguments, job.WorkingDirectory, Timeout, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut) return TimedOut("Tests", job, run);
            return TestReport(job, run, BuildOutputParser.Parse(run.Lines, job.WorkingDirectory), changedFiles);
        }

        async Task<CheckReport> MsBuildTestAsync(CheckJob job, IReadOnlyCollection<string> changedFiles, CancellationToken cancellationToken)
        {
            var build = await ProcessRunner.RunAsync(job.FileName, job.Arguments, job.WorkingDirectory, Timeout, cancellationToken).ConfigureAwait(false);
            if (build.TimedOut) return TimedOut("Build", job, build);
            var diagnostics = BuildOutputParser.Parse(build.Lines, job.WorkingDirectory);
            if (build.ExitCode != 0 || diagnostics.Any(d => d.IsError))
            {
                var failed = BuildReport(job, build, diagnostics, changedFiles, "Build");
                return new CheckReport(CheckOutcome.Failed, "Tests did not run because the build failed.\n" + failed.Text)
                {
                    Diagnostics = diagnostics,
                    OnlySetupErrors = failed.OnlySetupErrors,
                };
            }

            var testProjects = job.Target!.TestProjects.ToList();
            if (testProjects.Count == 0) return NoTestProjects(job);

            var assemblies = new List<string>();
            var missing = new List<string>();
            foreach (var p in testProjects)
            {
                foreach (var dll in p.OutputAssemblies(Configuration))
                {
                    if (File.Exists(dll)) assemblies.Add(dll);
                    else missing.Add(PathUtil.Relative(_root, dll));
                }
            }

            if (assemblies.Count == 0)
            {
                return new CheckReport(CheckOutcome.Unavailable,
                    $"The build succeeded, but the test assemblies were not found where expected: {string.Join(", ", missing)}. " +
                    "Set build.testCommand in nexacoder.json for this repository.");
            }

            var args = new StringBuilder();
            foreach (var dll in assemblies) args.Append(ProcessRunner.QuoteArgument(dll)).Append(' ');
            args.Append("/Logger:trx ").Append(ProcessRunner.QuoteArgument("/ResultsDirectory:" + job.ResultsDirectory));
            if (job.Filter is not null) args.Append(' ').Append(ProcessRunner.QuoteArgument("/TestCaseFilter:" + job.Filter));
            var remaining = Timeout - build.Duration;
            if (remaining < TimeSpan.FromSeconds(30)) remaining = TimeSpan.FromSeconds(30);
            var run = await ProcessRunner.RunAsync(job.VsTestPath!, args.ToString(), job.WorkingDirectory, remaining, cancellationToken).ConfigureAwait(false);
            if (run.TimedOut) return TimedOut("Tests", job, run);
            var report = TestReport(job, run, Array.Empty<BuildDiagnostic>(), changedFiles, TimeSpan.FromTicks(build.Duration.Ticks + run.Duration.Ticks));
            if (missing.Count == 0) return report;
            return new CheckReport(report.Outcome == CheckOutcome.Failed ? CheckOutcome.Failed : CheckOutcome.Unavailable, report.Text + $"\nIncomplete: assembly not found: {string.Join(", ", missing)}") { Tests = report.Tests };
        }

        CheckReport TestReport(CheckJob job, ProcessResult run, IReadOnlyList<BuildDiagnostic> diagnostics, IReadOnlyCollection<string> changedFiles, TimeSpan? duration = null)
        {
            var summary = job.ResultsDirectory is null ? null : TrxReader.TryRead(job.ResultsDirectory, out _);
            var elapsed = Seconds(duration ?? run.Duration);
            if (summary is null)
            {
                // No result file: the build failed, no test project exists, or the test host crashed early.
                if (diagnostics.Any(d => d.IsError))
                {
                    var build = BuildReport(job, run, diagnostics, changedFiles, "Build");
                    return new CheckReport(CheckOutcome.Failed, "Tests did not run because the build failed.\n" + build.Text)
                    {
                        Diagnostics = diagnostics,
                        OnlySetupErrors = build.OnlySetupErrors,
                    };
                }

                if (run.ExitCode == 0)
                {
                    if (job.Tool != "custom" && job.Target is not null && !job.Target.TestProjects.Any()) return NoTestProjects(job);
                    return new CheckReport(CheckOutcome.Unavailable, $"Test evidence unavailable: {job.Display} ({elapsed}). Exit code 0, but no readable TRX result file.");
                }

                var sb = new StringBuilder($"Tests FAILED: {job.Display} ({elapsed}). Exit code {run.ExitCode}. Last lines of the output:\n");
                AppendTail(sb, run.Lines, 40);
                return new CheckReport(CheckOutcome.Failed, sb.ToString().TrimEnd());
            }

            var text = new StringBuilder();
            if (summary.Total == 0)
            {
                bool failedRun = summary.RunFailed || run.ExitCode != 0;
                text.Append($"No tests ran: {job.Display} ({elapsed}).");
                if (job.Filter is not null)
                {
                    text.Append($" No test matched the filter \"{job.Filter}\". It is matched against full test names (Namespace.Class.Method); use part of a class or method name.");
                }

                foreach (var m in summary.RunMessages) text.Append('\n').Append(Shorten(m, 400));
                var outcome = failedRun ? CheckOutcome.Failed : CheckOutcome.Unavailable;
                return new CheckReport(outcome, text.ToString()) { Tests = summary, NoTestMatched = job.Filter is not null && !failedRun };
            }

            bool failed = summary.Failed > 0 || summary.RunFailed || run.ExitCode != 0 || diagnostics.Any(d => d.IsError);
            // For an unfiltered known target, verify that each discovered test project/TFM actually
            // produced case evidence. Unknown/custom output layouts are incomplete, not green.
            var missingSources = job.IsFullTestScope && job.Target is not null
                ? MissingTestSources(job, summary) : new List<string>();
            bool incomplete = summary.Passed == 0 || summary.Skipped > 0 || missingSources.Count > 0;
            var label = failed ? "Tests FAILED: " : incomplete ? "Test evidence incomplete: " :
                !job.IsFullTestScope ? "Scoped tests passed: " : "Tests passed: ";
            text.Append(label).Append(job.Display).Append($" ({elapsed}). ")
                .Append($"{summary.Failed} failed, {summary.Passed} passed, {summary.Skipped} skipped.\n");
            if (missingSources.Count > 0)
                text.Append("No case evidence from expected test assembly: ").Append(string.Join(", ", missingSources.Take(10))).Append('\n');

            // A window that does not open fails every test that opens it, each with the same long message.
            var said = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var f in summary.Failures.Take(MaxFailuresShown))
            {
                text.Append("\nFAILED ").Append(f.Name).Append('\n');
                if (f.Message is { Length: > RepeatedMessage } && said.TryGetValue(f.Message, out var first)) text.Append("  The same message as ").Append(first).Append(".\n");
                else if (f.Message is { Length: > 0 })
                {
                    AppendIndented(text, Shorten(f.Message.Trim(), 1000), 12);
                    if (XamlLine(f) is { } xaml) text.Append("  The line it means: ").Append(xaml).Append('\n');
                    said[f.Message] = f.Name;
                }

                foreach (var frame in StackFrames(f.StackTrace)) text.Append("  ").Append(frame).Append('\n');
            }

            if (summary.Failures.Count > MaxFailuresShown) text.Append($"\n... and {summary.Failures.Count - MaxFailuresShown} more failing tests.\n");
            if (summary.Failed == 0 && summary.RunFailed)
            {
                text.Append("The test run reported a problem:\n");
                foreach (var m in summary.RunMessages) text.Append("  ").Append(Shorten(m, 400)).Append('\n');
            }

            return new CheckReport(failed ? CheckOutcome.Failed : incomplete ? CheckOutcome.Unavailable : CheckOutcome.Passed, text.ToString().TrimEnd()) { Tests = summary };
        }

        List<string> MissingTestSources(CheckJob job, TestRunSummary summary)
        {
            var sources = new HashSet<string>(PathUtil.Comparer);
            foreach (var c in summary.Cases)
            {
                if (string.IsNullOrWhiteSpace(c.Source)) continue;
                try { sources.Add(PathUtil.Normalize(Path.Combine(job.WorkingDirectory, c.Source!))); }
                catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { /* unknown test source */ }
            }

            return job.Target!.TestProjects.SelectMany(p => p.OutputAssemblies(Configuration)).Distinct(PathUtil.Comparer)
                .Where(path => !sources.Contains(PathUtil.Normalize(path)))
                .Select(path => PathUtil.Relative(_root, path)).ToList();
        }

        CheckReport NoTestProjects(CheckJob job) =>
            new(CheckOutcome.Unavailable, $"No test projects in {PathUtil.Relative(_root, job.Target!.FullPath)}; nothing to test. The build succeeded.");

        CheckReport TimedOut(string what, CheckJob job, ProcessResult run)
        {
            var sb = new StringBuilder($"{what} timed out after {Seconds(run.Duration)} (build.timeoutSeconds): {job.Display}. Last lines of the output:\n");
            AppendTail(sb, run.Lines, 20);
            return new CheckReport(CheckOutcome.Unavailable, sb.ToString().TrimEnd());
        }

        /// <summary>Accepts a bare name ("OrderTests.Submit") as well as a vstest filter expression.</summary>
        public static string? NormalizeFilter(string? filter)
        {
            if (filter is null) return null;
            var f = filter.Trim().Trim('"');
            if (f.Length == 0) return null;
            return f.IndexOfAny(FilterOperators) >= 0 ? f : "FullyQualifiedName~" + f;
        }

        /// <summary>
        /// Lists diagnostics by file and line, those in <paramref name="changedFiles"/> first. The same message in several
        /// places (one missing using, one renamed member) is listed once, with the other places after it.
        /// </summary>
        void AppendDiagnostics(StringBuilder sb, List<BuildDiagnostic> items, int max, bool withSnippets, IReadOnlyCollection<string>? changedFiles = null)
        {
            // Group by file (in order of first appearance), then by line.
            var order = new Dictionary<string, int>(PathUtil.Comparer);
            foreach (var d in items.OrderBy(d => changedFiles is not null && d.File is not null && changedFiles.Contains(d.File, PathUtil.Comparer) ? 0 : 1))
            {
                var key = d.File ?? "";
                if (!order.ContainsKey(key)) order[key] = order.Count;
            }

            var sorted = items.Select((d, i) => (d, i))
                .OrderBy(x => order[x.d.File ?? ""]).ThenBy(x => x.d.Line).ThenBy(x => x.i)
                .Select(x => x.d)
                .GroupBy(d => (d.Severity, d.Code, d.Message))
                .Select(g => g.ToList()).ToList();

            var cache = new Dictionary<string, IReadOnlyList<string>?>(PathUtil.Comparer);
            int snippets = 0;
            foreach (var same in sorted.Take(max))
            {
                var d = same[0];
                sb.Append(Format(d));
                if (same.Count > 1)
                {
                    sb.Append($" (and {Count(same.Count - 1, "more place")}: ")
                      .Append(string.Join(", ", same.Skip(1).Take(4).Select(Location))).Append(same.Count > 5 ? ", ..." : "").Append(')');
                }

                sb.Append('\n');
                if (!withSnippets || snippets >= MaxSnippets || d.File is null || d.Line <= 0 || !PathUtil.IsUnder(_root, d.File)) continue;
                if (!cache.TryGetValue(d.File, out var lines))
                {
                    try
                    {
                        lines = File.Exists(d.File) ? TextFile.SplitLines(TextFile.Read(d.File).Text) : null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        lines = null;
                    }

                    cache[d.File] = lines;
                }

                if (lines is null || d.Line > lines.Count) continue;
                snippets++;
                sb.Append(string.Format(CultureInfo.InvariantCulture, "{0,7} | ", d.Line)).Append(Shorten(lines[d.Line - 1].TrimEnd(), 200)).Append('\n');
            }

            if (sorted.Count > max) sb.Append($"... and {sorted.Skip(max).Sum(g => g.Count)} more.\n");
        }

        string Location(BuildDiagnostic d)
        {
            var location = d.File is null
                ? d.Origin ?? ""
                : (PathUtil.IsUnder(_root, d.File) ? PathUtil.Relative(_root, d.File) : PathUtil.ToSlash(d.File))
                  + (d.Line > 0 ? d.Column > 0 ? $"({d.Line},{d.Column})" : $"({d.Line})" : "");
            return location.Length == 0 && d.Project is not null ? PathUtil.Relative(_root, d.Project) : location;
        }

        string Format(BuildDiagnostic d)
        {
            var location = Location(d);
            var code = d.Code.Length > 0 ? " " + d.Code : "";
            return (location.Length > 0 ? location + ": " : "") + d.Severity + code + ": " + d.Message;
        }

        /// <summary>Stack frames in repository files, with repository-relative paths; otherwise the first frames.</summary>
        /// <summary>
        /// The line of the XAML file that a XamlParseException is about: the message has the numbers only, and which file it is stands in the stack trace.
        /// </summary>
        string? XamlLine(TestCaseResult failure)
        {
            if (failure.Message is null || XamlPosition.Match(failure.Message) is not { Success: true } position || !int.TryParse(position.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) return null;
            var path = Frames(failure.StackTrace, _root).Select(f => f.Path).FirstOrDefault(p => p.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase));
            if (path is null) return null;
            try
            {
                var lines = TextFile.SplitLines(TextFile.Read(path).Text);
                return number < 1 || number > lines.Count ? null : $"{PathUtil.Relative(_root, path)}({number}): {Shorten(lines[number - 1].Trim(), 200)}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        IEnumerable<string> StackFrames(string? stackTrace)
        {
            if (stackTrace is null || stackTrace.Trim().Length == 0) yield break;
            var lines = stackTrace.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            int shown = 0;
            foreach (var line in lines)
            {
                var m = StackLocation.Match(line);
                if (!m.Success) continue;
                var path = m.Groups["path"].Value;
                if (!Path.IsPathRooted(path) || !PathUtil.IsUnder(_root, Path.GetFullPath(path))) continue;
                yield return line.Substring(0, m.Index) + " in " + PathUtil.Relative(_root, Path.GetFullPath(path)) + ":line " + m.Groups["line"].Value;
                if (++shown == 5) yield break;
            }

            if (shown > 0) yield break;
            foreach (var line in lines.Take(3)) yield return Shorten(line, 300);
        }

        string NewResultsDirectory()
        {
            var dir = Path.Combine(StateDirectory.Ensure(_root), "test-results", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        static void TryDelete(string directory)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A test host may still hold a file; the folder is ignored by git anyway.
            }
        }

        static void AppendTail(StringBuilder sb, IReadOnlyList<string> lines, int count)
        {
            var tail = lines.Where(l => l.Trim().Length > 0).ToList();
            foreach (var line in tail.Skip(Math.Max(0, tail.Count - count))) sb.Append("  ").Append(Shorten(line, 300)).Append('\n');
            if (tail.Count == 0) sb.Append("  (no output)\n");
        }

        static void AppendIndented(StringBuilder sb, string text, int maxLines)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            foreach (var line in lines.Take(maxLines)) sb.Append("  ").Append(line.TrimEnd()).Append('\n');
            if (lines.Length > maxLines) sb.Append("  ...\n");
        }

        static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "...";

        static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

        static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
    }
}
