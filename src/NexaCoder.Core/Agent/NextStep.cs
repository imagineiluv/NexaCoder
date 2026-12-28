using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Build;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// One line under a tool result that says what usually comes next: build after the edits, where to read after a failed
    /// build or test. Small models do the single steps well and lose the way between them (agent.nextStepHints). One for each
    /// request.
    /// </summary>
    public sealed class NextStep
    {
        const int LinesBefore = 10;
        const int LinesShown = 30;

        readonly ToolContext _context;
        CheckReport? _seen;
        bool _saidBuild;
        bool _saidTest;

        public NextStep(ToolContext context)
        {
            _context = context;
            _seen = context.Verification.LastReport;
        }

        public static bool IsOn(NexaConfig config) => (config.Agent.NextStepHints ?? "").Trim().ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => ModelProfile.For(config) == ModelProfile.Small,
        };

        /// <summary>The hint for a tool's result, or null when there is nothing to say that the result does not say.</summary>
        public string? After(string tool, string? path, ToolResult result)
        {
            if (tool is "build" or "test") return AfterCheck();
            if (tool is not ("edit" or "write" or "replace_symbol") || result.IsError || path is null || !VerificationState.IsBuildInput(path)) return null;

            // A warning already says what to do. Once until the next build: the edits of one change belong together.
            if (_saidBuild || result.Output.Contains("\nWARNING: ")) return null;
            _saidBuild = true;
            return "[next] Make the other edits this change needs. When all are made, call build.";
        }

        /// <summary>The hint for the build or test run that just ended, or null when it passed or did not run.</summary>
        public string? AfterCheck()
        {
            var report = _context.Verification.LastReport;
            if (report is null || ReferenceEquals(report, _seen)) return null;
            _seen = report;
            _saidBuild = false;
            var changed = _context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn).Select(c => c.Target).ToList();
            if (report.Outcome == CheckOutcome.Passed && _context.Verification.LastJob is { IsTest: false } && !_saidTest && changed.Any(VerificationState.IsBuildInput))
            {
                _saidTest = true;
                return "[next] If the change can break something, call test with filter \"related\". Otherwise give your answer.";
            }

            return Failure();
        }

        /// <summary>The hint for the last build or test run when it failed, said before or not; else null.</summary>
        public string? Failure()
        {
            if (_context.Verification.LastReport is not { Outcome: CheckOutcome.Failed, OnlySetupErrors: false } report) return null;
            var changed = _context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn).Select(c => c.Target).ToList();

            // The order in which the report lists them: the files this request changed first.
            var error = report.Diagnostics
                .Where(d => d.IsError && d.File is not null && d.Line > 0 && CanReadTraceFile(_context, d.File))
                .OrderBy(d => changed.Contains(d.File!, PathUtil.Comparer) ? 0 : 1).FirstOrDefault();
            if (error is { Code: "CS0101" } && DeclaredTwice(error) is { } twice) return twice;
            if (error is not null) return $"[next] Start with one error: {Read(error.File!, error.Line)}, fix it, then build again.";

            var failures = report.Tests?.Failures ?? Enumerable.Empty<TestCaseResult>();
            var shared = SharedFailureFrames(_context, failures);
            if (shared.Count > 0)
            {
                var top = shared[0];
                return "[next] Shared stack evidence (observed in distinct failed tests, not proof of the cause): " +
                       string.Join("; ", shared.Select(f => $"{_context.Display(f.Path)}:{f.Line} ({f.Count} failed tests)")) +
                       $". First {Read(top.Path, top.Line)}; compare each failing test's expected behavior, then fix the cause and rerun. Do not change tests just to make them pass.";
            }
            foreach (var failure in failures.Take(5))
            {
                var raw = BuildRunner.Frames(failure.StackTrace, _context.Root).Take(12).ToList();
                var frames = raw.Where(f => CanReadTraceFile(_context, f.Path)).ToList();
                if (frames.Count == 0) continue;
                if (raw.Count == frames.Count && frames.Count > 1 && WrongCall(failure, frames[0], frames[frames.Count - 1]) is { } wrong) return wrong;
                var frame = frames[0];

                // The model wrote the expected value too, minutes ago: when it miscounted, no change of the code helps.
                if (raw.Count == frames.Count && PathUtil.Comparer.Equals(frame.Path, frames[frames.Count - 1].Path) && IsNew(failure, frame.Path))
                {
                    return $"[next] The test {ShortName(failure)} is new, so it can be wrong itself: {Read(frame.Path, frame.Line)}, and work out from its input, value by value, what the request asks for. " +
                           "If the test expects something else, correct the test. Otherwise fix the code it calls.";
                }

                return $"[next] Take one failing test: {Read(frame.Path, frame.Line)}, then read the code it calls and fix that code. Change the test only if the request changes what it expects.";
            }

            return null;
        }

        // A hint may use only readable in-repository paths. Stack locations are evidence, not authorization.
        internal static bool CanReadTraceFile(ToolContext context, string path) => PathUtil.IsUnder(context.Root, path) &&
            context.Permissions.Evaluate("read", context.Display(path)) == PermissionEffect.Allow && PathUtil.IsSafePath(path);

        /// <summary>Bounded shared production-path evidence, counting each named test once at each exact location.</summary>
        internal static List<(string Path, int Line, int Count)> SharedFailureFrames(ToolContext context, IEnumerable<TestCaseResult> failures)
        {
            return failures.Take(5).SelectMany(f => BuildRunner.Frames(f.StackTrace, context.Root).Take(12)
                    .Where(p => CanReadTraceFile(context, p.Path) && !BugReproduction.IsTestFile(context.Display(p.Path)))
                    .Select(p => (p.Path, p.Line, f.Name)))
                .GroupBy(f => f.Path, PathUtil.Comparer)
                .SelectMany(g => g.GroupBy(f => f.Line).Select(l => (Path: g.Key, Line: l.Key, Count: l.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count())))
                .Where(f => f.Count > 1).OrderByDescending(f => f.Count).ThenBy(f => context.Display(f.Path), StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Line).Take(3).ToList();
        }

        /// <summary>The compiler says that a type is defined already, but not where.</summary>
        string? DeclaredTwice(BuildDiagnostic error)
        {
            var file = PathUtil.Normalize(error.File!);
            if (!File.Exists(file)) return null;
            var lines = TextFile.SplitLines(TextFile.Read(file).Text);
            if (error.Line > lines.Count || MovedTypes.NameOn(lines[error.Line - 1]) is not { } name || MovedTypes.Elsewhere(name, file, _context) is not { } other) return null;
            var (here, there) = (_context.Display(file), _context.Display(other.Path));
            return $"[next] {name} is declared in {here} and in {there}, line {other.Line}. If it was moved to {here}, {MovedTypes.HowToDelete(name, there)}. If they are two different types, rename the new one. Then build again.";
        }

        /// <summary>
        /// A test of this request that calls code from before it in a way that code refuses on purpose (inventory.Add("Pen", 0)):
        /// the test is wrong, not the code. Null when that is not sure.
        /// </summary>
        string? WrongCall(TestCaseResult failure, (string Path, int Line) thrower, (string Path, int Line) test)
        {
            var exception = Regex.Match(failure.Message ?? "", @"\b(?:\w+\.)*(\w+Exception)\b").Groups[1].Value;
            if (exception.Length == 0 || !File.Exists(thrower.Path) || !IsNew(failure, test.Path)) return null;

            // The place of a throw in a stack trace is at times the statement after it.
            var lines = TextFile.SplitLines(TextFile.Read(thrower.Path).Text);
            var testLines = TextFile.SplitLines(TextFile.Read(test.Path).Text);
            int at = new[] { thrower.Line, thrower.Line - 1 }.FirstOrDefault(n => n > 0 && n <= lines.Count &&
                lines[n - 1].IndexOf("throw", StringComparison.OrdinalIgnoreCase) >= 0 && lines[n - 1].Contains(exception));
            if (at == 0 || test.Line > testLines.Count || !Before(thrower.Path).Contains(lines[at - 1].Trim())) return null;
            return $"[next] The test {ShortName(failure)} is new, and {_context.Display(thrower.Path)} refused its call on purpose, with code from before this request: line {at}, `{lines[at - 1].Trim()}`. " +
                   $"Unless the request asks to allow that call, the code is right and the test is wrong: change line {test.Line} of {_context.Display(test.Path)}, `{testLines[test.Line - 1].Trim()}`.";
        }

        static string ShortName(TestCaseResult test) => test.Name.Split('(')[0].Split('.').Last();

        /// <summary>Whether this request wrote the test: its name is in the file now and was not before.</summary>
        bool IsNew(TestCaseResult test, string path)
        {
            var name = ShortName(test);
            return name.Length > 0 && File.Exists(path) && TextFile.Read(path).Text.Contains(name) && !Before(path).Contains(name);
        }

        /// <summary>The text of a file from before this request; empty when the request created it.</summary>
        string Before(string path)
        {
            var first = _context.Backups.Changes.FirstOrDefault(c => c.Turn == _context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, path));
            return first is null ? TextFile.Read(path).Text : first.Backup is null || !File.Exists(first.Backup) ? "" : TextFile.Read(first.Backup).Text;
        }

        string Read(string file, int line)
        {
            int offset = line > LinesBefore ? line - LinesBefore : 1;
            return $"read {_context.Display(Path.GetFullPath(file))} with offset {offset} and limit {LinesShown}";
        }
    }
}
