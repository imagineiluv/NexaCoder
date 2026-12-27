using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Takes back edits that made a failing build worse (agent.revertWorseEdits), so a small model does not go on repairing what
    /// it has just broken. The number of errors alone says little: the compiler stops early, so fixing one error often
    /// uncovers others. Edits count as worse only when every earlier error is still there and new ones came.
    /// One for each request.
    /// </summary>
    internal sealed class WorseEdits
    {
        /// <summary>After this many times in one request the model is left to it: it may need the errors in between.</summary>
        const int MaxTimes = 2;

        readonly ToolContext _context;
        readonly int _start;
        CheckReport? _seen;
        List<string>? _errors;
        string _target = "";
        int _changes;
        int _times;
        int _compilingChanges = -1;
        string _compilingTarget = "";

        public WorseEdits(ToolContext context)
        {
            _context = context;
            _start = context.Backups.Count;
            _seen = context.Verification.LastReport;
        }

        /// <summary>Looks at the build that just ended. Returns what to tell the model when edits were taken back, or null.</summary>
        public string? AfterCheck()
        {
            var report = _context.Verification.LastReport;
            if (report is null || ReferenceEquals(report, _seen)) return null;
            _seen = report;
            var errors = report.Outcome == CheckOutcome.Failed && !report.OnlySetupErrors
                ? report.Diagnostics.Where(d => d.IsError && !d.IsSetupProblem)
                    .Select(d => $"{d.Project}|{d.File ?? d.Origin}|{d.Line}|{d.Column}|{d.Code}|{d.Message}")
                    .Distinct(StringComparer.Ordinal).ToList()
                : new List<string>();
            var target = _context.Verification.LastJob?.Target?.FullPath ?? "";
            var backups = _context.Backups;
            var job = _context.Verification.LastJob;

            // Only an explicit successful build proves the whole selected target compiled. A test run
            // might execute cases in just one assembly even when another failed to compile.
            if (errors.Count == 0 && !report.OnlySetupErrors && job?.IsTest != true && report.Outcome == CheckOutcome.Passed)
            {
                _compilingChanges = backups.Count;
                _compilingTarget = target;
            }

            // Within the revert budget, keep a compiling candidate over a later one with source errors on the same target.
            // A restored candidate may still have a business/test failure: it is not a verified fix.
            if (errors.Count > 0 && _compilingChanges > _start && backups.Count > _compilingChanges &&
                target == _compilingTarget && _times < MaxTimes &&
                TakeBack(_context, _compilingChanges) is { } restored)
            {
                _times++;
                _context.Stats.Count(AgentStats.EditReverted);
                _errors = new List<string>();
                _changes = backups.Count;
                _target = target;
                return $"NexaCoder restored the last compiling change ({string.Join(", ", restored.Select(_context.Display))}). " +
                       "The latest edit introduced compiler errors. The restored change is only known to compile; its original failing test and regressions must still pass. " +
                       "Read the restored code before a smaller repair.";
            }

            // Errors from before this request's first edit are not the ones it is fixing.
            bool worse = _errors is { Count: > 0 } && target == _target && _changes > _start && backups.Count > _changes &&
                         errors.Count > _errors.Count && StillThere(_errors, errors);
            if (worse && _times < MaxTimes && TakeBack(_context, _changes) is { } files)
            {
                _times++;
                _context.Stats.Count(AgentStats.EditReverted);
                return $"These edits made the build worse: {_errors!.Count} error(s) before, {errors.Count} now, and none of the earlier ones is gone. " +
                       $"NexaCoder took back every edit since the build before ({string.Join(", ", files.Select(_context.Display))}), so the errors listed here that are new are gone again. " +
                       "Read the file again, find the cause of the first earlier error, and make a smaller or different change.";
            }

            _errors = errors;
            _target = target;
            _changes = backups.Count;
            return null;
        }

        static bool StillThere(List<string> before, List<string> now)
        {
            var left = now.ToList();
            return before.All(left.Remove);
        }

        /// <summary>
        /// Puts back the files changed since there were <paramref name="from"/> changes; null, and nothing done, when someone else
        /// changed one too.
        /// </summary>
        internal static List<string>? TakeBack(ToolContext context, int from)
        {
            var backups = context.Backups;
            var files = backups.Changes.Skip(from).GroupBy(c => c.Target, PathUtil.Comparer).ToList();
            if (files.Any(f => BackupStore.Differs(f.Key, f.Last().AfterHash))) return null;
            try
            {
                foreach (var file in files)
                {
                    if (file.First().Backup is { } copy) File.Copy(copy, file.Key, overwrite: true);
                    else File.Delete(file.Key);
                    backups.Touched(file.Key);
                    context.Tracker.Forget(file.Key);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null; // the changes stay in the list, so /undo still puts everything back
            }

            backups.RemoveAfter(from);
            return files.Select(f => f.Key).ToList();
        }
    }
}
