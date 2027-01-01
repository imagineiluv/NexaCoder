using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools
{
    /// <summary>Shared code for build and test: plan, ask permission, run, remember the result.</summary>
    internal static class CheckToolRunner
    {
        /// <summary>Argument the agent passes when it runs the check itself after a turn (only changes the label).</summary>
        public const string AutomaticFlag = "automatic";

        /// <summary>The filter that stands for the tests of the code the session changed.</summary>
        const string Related = "related";
        static readonly TimeSpan RelatedLimit = TimeSpan.FromSeconds(60);

        public static async Task<ToolResult> RunAsync(bool test, ToolArgs args, ToolContext context, CancellationToken cancellationToken, SemanticWorkspace? workspace = null, SemanticEditCheck? check = null)
        {
            var action = test ? "test" : "build";
            if (context.Permissions.IsolationBlocks(action))
            {
                var refused = await context.Permissions.RequestAsync(new PermissionRequest(action, context.Root, "Require OS isolation", null), cancellationToken);
                return ToolResult.Error(refused.Reason ?? PermissionEngine.IsolationUnavailableReason);
            }
            var runner = new BuildRunner(context.Root, context.Config.Build, context.Walker);

            // What this request changed; before it changed anything, what the session did.
            var changed = context.Backups.Changes.Where(c => c.Turn == context.Backups.CurrentTurn).Select(c => c.Target).Distinct(PathUtil.Comparer).ToList();
            if (changed.Count == 0) changed = context.Backups.ChangedSince(0).ToList();

            var filter = test ? args.GetString("filter") : null;
            var note = "";
            if (workspace is not null && string.Equals(filter?.Trim(), Related, StringComparison.OrdinalIgnoreCase))
            {
                var classes = await RelatedAsync(workspace, context, cancellationToken);
                filter = classes.Count == 0 ? null : string.Join("|", classes.Select(c => "FullyQualifiedName~" + c));
                note = classes.Count == 0
                    ? "\n[note] No tests were found for the changed code in particular, so all tests ran."
                    : $"\n[note] Ran only the tests related to the changed files: {string.Join(", ", classes.Select(c => c.Substring(c.LastIndexOf('.') + 1)))}.";
            }

            var job = await runner.PlanAsync(test, args.GetString("project"), filter, cancellationToken);
            int version = context.Backups.Version;
            if (job.Problem is null)
            {
                var resource = job.Target is null ? job.Display : context.Display(job.Target.FullPath);
                var permission = await context.Permissions.RequestAsync(
                    new PermissionRequest(test ? "test" : "build", resource, "Run " + job.Display, null), cancellationToken);
                if (!permission.Allowed) return ToolResult.Error(permission.Reason ?? "Not allowed.");
            }

            var report = await runner.RunAsync(job, changed, cancellationToken);
            report = context.Verification.Record(job, report, version);
            var hints = check is null || job.Problem is not null || report.Outcome == CheckOutcome.Unavailable ? null : await HintsAsync(check, report, context, cancellationToken);
            if (check is not null && job.Problem is null && report.Outcome != CheckOutcome.Unavailable && hints is null && !string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase) &&
                await check.DesignerGapsAsync(context, ChangedFile.In(context.Backups, context.Backups.CurrentTurn), cancellationToken) is { } gaps)
            {
                context.Stats.Count(AgentStats.BuildDesigner);
                hints = "\nWARNING: " + gaps;
            }

            if (test && job.Problem is null) hints += Editing.TookOut.Describe(context, report);
            return new ToolResult(report.Text + (job.Problem is null ? note : "") + hints, report.Outcome != CheckOutcome.Passed);
        }

        /// <summary>What to do about the errors of a failed build, where the message of the compiler does not say it.</summary>
        static async Task<string?> HintsAsync(SemanticEditCheck check, CheckReport report, ToolContext context, CancellationToken cancellationToken)
        {
            const int MaxFiles = 2;
            if (string.Equals(context.Config.Agent.SemanticCheck?.Trim(), "off", StringComparison.OrdinalIgnoreCase)) return null;
            var sb = new StringBuilder();
            foreach (var file in report.Diagnostics.Where(d => d.IsError && d.File is not null && d.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && context.IsInsideRoot(d.File)).GroupBy(d => d.File!, PathUtil.Comparer).Take(MaxFiles))
            {
                bool IsNew(string path) => context.Backups.Changes.FirstOrDefault(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, path)) is { Backup: null };
                var hints = await check.HintsAsync(context.Root, context.Walker, file.Key, file.Select(d => (d.Line, d.Code)).ToList(), cancellationToken, IsNew);
                if (hints is not null)
                {
                    context.Stats.Count(AgentStats.BuildHint);
                    sb.Append("\n[hint] ").Append(context.Display(file.Key)).Append(' ').Append(hints);
                }

                if (Editing.Unasked.InLines(context, file.Key, file.Select(d => d.Line).ToList()) is { } unasked) sb.Append("\n[hint] ").Append(context.Display(file.Key)).Append(": ").Append(unasked);
            }

            return sb.Length == 0 ? null : sb.ToString();
        }

        /// <summary>The test classes that use the code the session changed; empty when there are none, too many, or it cannot tell.</summary>
        internal static async Task<IReadOnlyList<string>> RelatedAsync(SemanticWorkspace workspace, ToolContext context, CancellationToken cancellationToken)
        {
            // Of the whole session, not of this request alone: a goal changes files over several requests. A window's XAML counts as the class behind it.
            var sources = context.Backups.ChangedSince(0).Select(f => f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) && File.Exists(f + ".cs") ? f + ".cs" : f)
                .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).Distinct(PathUtil.Comparer).ToList();
            if (sources.Count == 0) return Array.Empty<string>();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RelatedLimit);
            try
            {
                return await RelatedTests.FindAsync(workspace, context.Root, context.Walker, sources, limit.Token);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return Array.Empty<string>(); // then all tests run
            }
        }

        public static string Summarize(string verb, ToolArgs args)
        {
            var project = args.GetString("project");
            var filter = args.GetString("filter");
            var sb = new StringBuilder(verb);
            if (project is { Length: > 0 }) sb.Append(' ').Append(project);
            if (filter is { Length: > 0 }) sb.Append(" [").Append(filter).Append(']');
            if (args.GetBool(AutomaticFlag)) sb.Append(" (automatic check)");
            return sb.ToString();
        }
    }

    public sealed class BuildTool : ITool
    {
        readonly SemanticEditCheck? _check;

        public BuildTool(SemanticEditCheck? check = null) => _check = check;

        public string Name => "build";

        public string Description =>
            "Build the solution (or one project) and list compiler errors with file(line,col) and the source line. " +
            "Run it after changing code and fix every error your change caused, then build again.";

        /// <summary>It writes only build output (bin, obj), not source files, so it is allowed in plan mode.</summary>
        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("project", Schema.String("Solution or project file to build. Default: the repository's solution."), false));

        public string Summarize(ToolArgs args) => CheckToolRunner.Summarize("build", args);

        public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken) =>
            CheckToolRunner.RunAsync(test: false, args, context, cancellationToken, check: _check);
    }

    public sealed class TestTool : ITool
    {
        readonly SemanticWorkspace? _workspace;

        readonly SemanticEditCheck? _check;

        public TestTool(SemanticWorkspace? workspace = null, SemanticEditCheck? check = null) => (_workspace, _check) = (workspace, check);

        public string Name => "test";

        public string Description =>
            "Build and run the unit tests, then list failing tests with their messages and file:line locations. " +
            "Pass filter \"related\" to run only the tests of the code you changed.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("filter", Schema.String("\"related\", or part of the test names to run, such as a test class or \"Class.Test\" (or a dotnet test filter expression). Default: all tests."), false),
            ("project", Schema.String("Test project or solution. Default: the repository's solution."), false));

        public string Summarize(ToolArgs args) => CheckToolRunner.Summarize("test", args);

        public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken) =>
            CheckToolRunner.RunAsync(test: true, args, context, cancellationToken, _workspace, _check);
    }

    public sealed class RunCommandTool : ITool
    {
        const int HeadLines = 40;

        public string Name => "run_command";

        public string Description =>
            "Run a command line with cmd.exe in the repository (git, the program you are working on, dotnet or msbuild with special options...). " +
            "Prefer native build/test, read/grep/glob, file_info (stat), edit/write and copy_file (new data fixture) instead of PowerShell for ordinary work; Auto-approve covers those operations, not raw commands. Raw commands require their own permission. " +
            "Commands cannot read input; interactive programs get end-of-file.";

        public bool IsReadOnly => false;

        public JsonObject Parameters { get; } = Schema.Object(
            ("command", Schema.String("The command line, e.g. \"git diff --stat\"."), true),
            ("workdir", Schema.String("Folder to run in, relative to the repository root. Default: the root."), false),
            ("timeout_seconds", Schema.Integer("Time limit in seconds (default 120)."), false));

        public string Summarize(ToolArgs args) => "run " + args.GetString("command");

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var command = args.RequireString("command").Trim();
            if (command.IndexOf('\n') >= 0) return ToolResult.Error("Give one command line. Chain commands with && if they depend on each other.");

            var workdir = context.ResolvePath(args.GetString("workdir"));
            if (!PathUtil.IsSafePath(workdir)) return ToolResult.Error("Unsafe working directory: links/reparse points and unverifiable paths are blocked.");
            if (!Directory.Exists(workdir)) return ToolResult.Error($"workdir {context.Display(workdir)} is not an existing folder.");
            if (!context.IsInsideRoot(workdir))
            {
                var external = await context.Permissions.RequestAsync(
                    new PermissionRequest("external_directory", PathUtil.ToSlash(workdir), $"Run a command outside the repository: {workdir}", null),
                    cancellationToken);
                if (!external.Allowed) return ToolResult.Error(external.Reason ?? "Not allowed.");
            }

            var where = PathUtil.Comparer.Equals(workdir, context.Root) ? "" : $" (in {context.Display(workdir)})";
            var request = new PermissionRequest(PermissionEngine.CommandAction, command, $"Run: {command}{where}",
                "Runs with your OS account privileges; this is not a sandbox. Only approve commands you trust.") { Scope = workdir };
            var permission = await context.Permissions.RequestAsync(request, cancellationToken);
            if (!permission.Allowed) return ToolResult.Error(permission.Reason ?? "Not allowed.");

            var build = context.Config.Build;
            int maxSeconds = Math.Max(10, build.TimeoutSeconds);
            int seconds = Math.Min(maxSeconds, Math.Max(1, args.GetInt("timeout_seconds") ?? build.CommandTimeoutSeconds));
            if (!PathUtil.IsSafePath(workdir) || !Directory.Exists(workdir))
            {
                context.Permissions.RecordExecution(request);
                return ToolResult.Error("Working directory changed after authorization.");
            }
            var result = await ProcessRunner.RunShellAsync(command, workdir, TimeSpan.FromSeconds(seconds), cancellationToken);
            context.Permissions.RecordExecution(request, result.ExitCode, result.TimedOut);

            var sb = new StringBuilder();
            sb.Append(result.TimedOut
                ? $"Timed out after {seconds}s; process-tree termination was attempted, not verified. Pass a larger timeout_seconds (up to {maxSeconds}) if it needs longer."
                : $"Exit code {result.ExitCode}").Append(' ')
              .Append('(').Append(result.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)).Append("s).\n");
            AppendOutput(sb, result.Lines, Math.Max(2000, context.Limits.ToolOutputMaxChars - 500));
            if (result.ExitCode != 0 && !result.TimedOut && BuildNote(command, result.Lines, context) is { } note)
            {
                context.Stats.Count(AgentStats.CommandBuild);
                sb.Append("\n\n").Append(note);
            }

            return new ToolResult(sb.ToString().TrimEnd(), result.TimedOut || result.ExitCode != 0);
        }

        static readonly Regex Builds = new(@"\bdotnet(?:\.exe)?""?\s+(?<what>build|msbuild|test|run)\b|\bmsbuild(?:\.exe)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex NoXaml = new(@"\bCS5001\b|\bInitializeComponent\b", RegexOptions.CultureInvariant);

        /// <summary>
        /// An 8B model built a classic WPF project with "dotnet build". That does not compile the XAML, so it reports errors in code that is right, and the model
        /// changed App.xaml.cs until the real build failed too.
        /// </summary>
        static string? BuildNote(string command, IReadOnlyList<string> output, ToolContext context)
        {
            if (Builds.Match(command) is not { Success: true } match || context.Config.Build.BuildCommand is { Length: > 0 }) return null;
            var path = BuildTarget.Find(context.Root, null, context.Config.Build.Target, context.Walker, out _);
            var projects = path is null
                ? context.Walker.EnumerateFiles(context.Root).Take(20000).Where(BuildTarget.IsProjectFile).Select(ProjectFile.Inspect).ToList()
                : BuildTarget.Load(path).Projects;
            if (projects.Count == 0 || projects.All(p => p.IsSdkStyle)) return null;

            bool test = match.Groups["what"].Value.Equals("test", StringComparison.OrdinalIgnoreCase);
            var why = match.Groups["what"].Success && projects.FirstOrDefault(p => p.IsClassicWpf) is { } wpf && output.Any(l => NoXaml.IsMatch(l))
                ? $" The errors about InitializeComponent and Main come from this command, not from the code: dotnet does not compile the XAML of {context.Display(wpf.FullPath)}. Do not change the code for them."
                : "";
            return $"[note] This repository has classic projects.{why} Call the {(test ? "test" : "build")} tool instead of a command: it finds the right MSBuild and the solution by itself.";
        }

        /// <summary>Keeps the start and, above all, the end of long output (errors and summaries come last).</summary>
        static void AppendOutput(StringBuilder sb, IReadOnlyList<string> lines, int maxChars)
        {
            var nonEmpty = lines.Count > 0 && lines.Any(l => l.Trim().Length > 0);
            if (!nonEmpty)
            {
                sb.Append("(no output)");
                return;
            }

            int total = lines.Sum(l => l.Length + 1);
            if (total <= maxChars)
            {
                foreach (var line in lines) sb.Append(line).Append('\n');
                return;
            }

            int headChars = maxChars / 4;
            int head = 0, used = 0;
            while (head < lines.Count && head < HeadLines && used + lines[head].Length + 1 <= headChars) used += lines[head++].Length + 1;

            int tail = lines.Count, tailUsed = 0;
            while (tail > head && tailUsed + lines[tail - 1].Length + 1 <= maxChars - used) tailUsed += lines[--tail].Length + 1;

            for (int i = 0; i < head; i++) sb.Append(lines[i]).Append('\n');
            sb.Append($"... [{tail - head} lines omitted] ...\n");
            for (int i = tail; i < lines.Count; i++) sb.Append(lines[i]).Append('\n');
        }
    }
}
