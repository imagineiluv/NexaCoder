using System.IO;
using System.Linq;
using NexaCoder.Core.Build;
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

            if (report.Outcome != CheckOutcome.Failed || report.OnlySetupErrors) return null;

            // The order in which the report lists them: the files this request changed first.
            var error = report.Diagnostics
                .Where(d => d.IsError && d.File is not null && d.Line > 0 && PathUtil.IsUnder(_context.Root, d.File))
                .OrderBy(d => changed.Contains(d.File!, PathUtil.Comparer) ? 0 : 1).FirstOrDefault();
            if (error is not null) return $"[next] Start with one error: {Read(error.File!, error.Line)}, fix it, then build again.";

            foreach (var failure in report.Tests?.Failures ?? Enumerable.Empty<TestCaseResult>())
            {
                var frame = BuildRunner.Frames(failure.StackTrace, _context.Root).FirstOrDefault();
                if (frame.Path is null) continue;
                return $"[next] Take one failing test: {Read(frame.Path, frame.Line)}, then read the code it calls and fix that code. Change the test only if the request changes what it expects.";
            }

            return null;
        }

        string Read(string file, int line)
        {
            int offset = line > LinesBefore ? line - LinesBefore : 1;
            return $"read {_context.Display(Path.GetFullPath(file))} with offset {offset} and limit {LinesShown}";
        }
    }
}
