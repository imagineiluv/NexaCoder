using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// What the tests showed while a small model repairs something, or while any model adds tests without touching the code: the
    /// tests that failed before are kept as they are and have to pass, tests that passed may not break, and new tests have to run.
    /// Only what a run contradicts is a problem. What cannot be told (no test project, a custom command, results without names)
    /// never stops a request: it is simply not called tested.
    /// </summary>
    internal sealed class RepairEvidence
    {
        const int MaxCases = 20;
        const int MaxPassed = 5000;
        const int MaxAttempts = 4;
        const int MaxSameFileEdits = 2;
        const int MaxShown = 3;
        const string Prefix = "[tests] ";

        static readonly Regex TestsRequested = new(
            @"(?:단위\s*)?테스트.{0,100}(?:추가|작성|만들|만드|짜|써|넣)(?!\S{0,3}지\s*(?:말|마|않))|\b(?:add|write|create)\b.{0,80}\btests?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex NoProductionChanges = new(
            @"(?:제품|프로덕션|소스|구현)\s*코드.{0,20}(?:고치|수정하|변경하|손대|건드리)지\s*(?:마|말|않)|\b(?:do not|don'?t|never|without)\s+(?:chang\w*|edit\w*|modif\w*|touch\w*)\s+(?:the\s+)?(?:production|implementation|source|application)\s+code\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex NoTests = new(
            @"테스트.{0,15}(?:실행|돌리|작성|추가)지?\s*(?:마|말|않)|\b(?:do not|don'?t|never|without)\s+(?:run\w*|add\w*|writ\w*)\s+(?:any\s+)?tests?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ChangesTests = new(
            @"테스트.{0,30}(?:수정|고쳐|고치|변경)|\b(?:fix|repair|correct|modify)\s+(?:the\s+)?(?:unit\s+)?tests?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex NamesFile = new(@"\b[A-Za-z0-9_.-]+\.cs(?![A-Za-z0-9_]|\.[A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex AsksToTest = new(@"테스트.{0,20}(?:실행|검증|확인)|(?:run|execute)\s+(?:the\s+)?tests?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        readonly bool _testsOnly;
        readonly bool _addsTests;
        readonly bool _explicitCheck;
        readonly int _maxAttempts;

        /// <summary>The tests that failed in this request, in files it did not change, and those files as they are.</summary>
        readonly List<TestCaseResult> _failures = new();
        readonly Dictionary<string, string> _protectedTests = new(PathUtil.Comparer);
        readonly Dictionary<string, TestCaseResult> _passed = new(StringComparer.Ordinal);

        readonly Dictionary<string, HashSet<string>> _states = new(PathUtil.Comparer);
        readonly Dictionary<string, int> _editsSinceCheck = new(PathUtil.Comparer);
        readonly HashSet<string> _rejectedCalls = new(StringComparer.Ordinal);
        readonly HashSet<string> _dirtyCalls = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> _verifiedHashes = new(PathUtil.Comparer);
        readonly HashSet<string> _said = new(StringComparer.Ordinal);
        CheckReport? _seen;
        TestRunSummary? _fullRun; // the last run of all tests
        int _fullRunVersion = -1;
        int _checkedVersion;
        int _attempts;
        int _verifiedBackup = -1;
        int _verifiedVersion = -1;
        int _restored;
        bool _automaticOff;
        bool _changed;
        bool _cycle;
        bool _hadFailure;

        RepairEvidence(ToolContext context, string input, bool testsOnly)
        {
            _context = context;
            _testsOnly = testsOnly;
            _addsTests = TestsRequested.IsMatch(input);
            _explicitCheck = NamesFile.IsMatch(input) && AsksToTest.IsMatch(input);
            _maxAttempts = Math.Min(MaxAttempts, Math.Max(1, context.Config.Build.MaxFixAttempts + 1));
            _automaticOff = string.Equals(context.Config.Build.Verify, "off", StringComparison.OrdinalIgnoreCase);
            // agent.pipeline may have changed and tested the code before: what it saw counts here too.
            _changed = context.Backups.Changes.Any(c => c.Turn == context.Backups.CurrentTurn && VerificationState.IsBuildInput(c.Target));
            _seen = _changed ? null : context.Verification.LastReport;
            _checkedVersion = context.Backups.Version;
        }

        public static RepairEvidence? For(string input, ToolContext context, bool building)
        {
            if (!building) return null;
            if (TestsOnly(input)) return new RepairEvidence(context, input, testsOnly: true);
            if (ModelProfile.For(context.Config) != ModelProfile.Small || NoTests.IsMatch(input) || ChangesTests.IsMatch(input) ||
                string.Equals(context.Config.Build.Verify, "off", StringComparison.OrdinalIgnoreCase)) return null;
            return FixPipeline.Fits(input) && RuleClassifier.TellsToChange(input) ? new RepairEvidence(context, input, testsOnly: false) : null;
        }

        /// <summary>"Add tests, do not change the production code."</summary>
        public static bool TestsOnly(string input) => NoProductionChanges.IsMatch(input) && TestsRequested.IsMatch(input);

        /// <summary>Why this call may not run, or null.</summary>
        public string? Refusal(ITool? tool, string? path, string signature)
        {
            if (tool is null || tool.IsReadOnly || tool.Name is "build" or "test") return null;
            if (!EditVote.EditTools.Contains(tool.Name))
                return _testsOnly ? $"The request says not to change the production code, and {tool.Name} could. Change the tests with edit or write." : null;
            if (string.IsNullOrEmpty(path)) return null;
            string full;
            try
            {
                full = _context.ResolvePath(path!);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                return null; // the tool says what is wrong with it
            }

            if (_testsOnly && full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !BugReproduction.IsTestFile(_context.Display(full)))
                return "The request says not to change the production code: change tests only. Use its public API to bring an object into the state a test needs.";
            if (_protectedTests.ContainsKey(full) && !_addsTests && !HasErrors(full))
                return "A test in this file failed before your change: it shows the bug and has to stay as it is. Fix the code it tests. If the test itself is wrong, say so in your answer.";
            if (_rejectedCalls.Contains(signature) && VerifiedCurrent())
                return "This change broke tests that passed, and was taken back. The code as it is now passes: change it only for another part of the request.";
            if (_attempts >= _maxAttempts && _cycle && _context.Backups.Version != _checkedVersion)
                return "The code went back to a state it already had. Run the tests now and read what fails before you change it again.";
            return null;
        }

        /// <summary>The change made the test file fail to compile (another signature): then it has to be changed as well.</summary>
        bool HasErrors(string file) => _context.Verification.LastReport is { } report && _context.Verification.LastReportIsCurrent(_context.Backups) &&
            report.Diagnostics.Any(d => d.IsError && d.File is not null && PathUtil.Comparer.Equals(PathUtil.Normalize(d.File), file));

        public void AfterEdit(int beforeCount, string signature)
        {
            var backups = _context.Backups;
            foreach (var change in backups.Changes.Skip(beforeCount).Where(c => c.Turn == backups.CurrentTurn && VerificationState.IsBuildInput(c.Target)))
            {
                if (change.AfterHash is null || change.AfterHash == BackupStore.Unreadable || BackupStore.Differs(change.Target, change.AfterHash)) continue;
                _changed = true;
                if (_protectedTests.ContainsKey(change.Target)) _protectedTests[change.Target] = change.AfterHash; // it was allowed
                if (!_states.TryGetValue(change.Target, out var states))
                {
                    _states[change.Target] = states = new HashSet<string>(StringComparer.Ordinal);
                    if (change.Backup is { } copy && BackupStore.Hash(copy) is { } original) states.Add(original);
                }

                _cycle |= !states.Add(change.AfterHash);
                _editsSinceCheck.TryGetValue(change.Target, out int n);
                _editsSinceCheck[change.Target] = n + 1;
                _dirtyCalls.Add(signature);
            }
        }

        bool Wanted => _hadFailure || _testsOnly || _explicitCheck || _cycle;

        /// <summary>Whether to run the tests now, after an edit, instead of waiting for the model to do it.</summary>
        public bool ShouldCheck => !_automaticOff && _attempts < _maxAttempts && _changed && _context.Backups.Version != _checkedVersion &&
            (Wanted || _editsSinceCheck.Values.Any(n => n >= MaxSameFileEdits));

        /// <summary>Whether to run them before the request ends: all of them have not run on the code as it is.</summary>
        public bool ShouldFinishCheck => !_automaticOff && _attempts < _maxAttempts && _changed && Wanted &&
            (_fullRunVersion != _context.Backups.Version || !_context.Verification.LastReportIsCurrent(_context.Backups));

        public void StartedCheck() => _attempts++;
        public void CheckUnavailable() => _automaticOff = true;

        /// <summary>All tests passed on the code as it is now, among them those that failed before.</summary>
        public bool VerifiedCurrent() => _verifiedVersion >= 0 && _verifiedVersion == _context.Backups.Version && _context.Verification.LastReportIsCurrent(_context.Backups);

        /// <summary>Takes in the last build or test run. Returns what the model has to know about it, or null.</summary>
        /// <param name="automatic">The model did not see the result of this run.</param>
        public string? ObserveCheck(bool automatic = false)
        {
            var state = _context.Verification;
            var report = state.LastReport;
            if (report is null || ReferenceEquals(report, _seen)) return null;
            _seen = report;
            if (!state.LastReportIsCurrent(_context.Backups) || report.OnlySetupErrors) return null;
            _checkedVersion = _context.Backups.Version;
            _editsSinceCheck.Clear();
            if (state.LastJob is not { IsTest: true } job) return null;

            bool all = job.IsDefaultTarget && job.Filter is null;
            var tests = report.Tests is { } run && (!run.RunFailed || run.CaseFailuresOnly) ? run : null;
            if (all)
            {
                _fullRunVersion = _context.Backups.Version;
                _fullRun = tests;
            }

            if (report.Outcome == CheckOutcome.Failed)
            {
                _hadFailure = true;
                if (tests is not null) Remember(tests);
                if (tests is not null && MayRestore(tests) && Restore() is { } file)
                {
                    _restored++;
                    foreach (var call in _dirtyCalls) _rejectedCalls.Add(call);
                    _dirtyCalls.Clear();
                    _cycle = true;
                    _fullRunVersion = -1;
                    _context.Stats.Count(AgentStats.RepairRestored);
                    return Prefix + $"Your last change broke tests that passed, so {_context.Display(file)} is back to the state in which all tests passed. Do not make that change again; if something else is still to do, do that.";
                }

                _dirtyCalls.Clear();
                return automatic ? Prefix + "The tests ran after your change and fail:\n" + Compact(report) : null;
            }

            _dirtyCalls.Clear();
            if (!all || tests is not { Passed: > 0, Failed: 0 }) return null;
            foreach (var c in tests.Cases.Where(c => c.IsPassed)) KeepPassed(c);
            if (NotRun(tests).Count > 0) return null; // said at the end
            _verifiedBackup = _context.Backups.Count;
            _verifiedVersion = _context.Backups.Version;
            _verifiedHashes.Clear();
            foreach (var file in _context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn).Select(c => c.Target).Distinct(PathUtil.Comparer))
            {
                if (PathUtil.IsUnder(_context.Root, file) && BackupStore.Hash(file) is { } hash && hash != BackupStore.Unreadable) _verifiedHashes[file] = hash;
            }

            _cycle = false;
            _context.Stats.Count(AgentStats.RepairVerified);
            return !_changed ? null : Prefix + (_failures.Count > 0
                ? "All tests pass now, also the ones that failed before. Keep this state: change the code only for a part of the request that is not done yet."
                : automatic ? "All tests pass on the code as it is now." : null);
        }

        /// <summary>
        /// What still speaks against ending the request, or null. <paramref name="newTests"/> says which new test did not run.
        /// What may have been there before is said once only.
        /// </summary>
        public string? FinishProblem(Func<string?>? newTests = null)
        {
            if ((_testsOnly || _addsTests) && newTests?.Invoke() is { } missing) return Prefix + missing;
            if (_fullRun is { } tests && _fullRunVersion == _context.Backups.Version && _context.Verification.LastReportIsCurrent(_context.Backups))
            {
                if (NotRun(tests) is { Count: > 0 } gone)
                    return Prefix + $"These tests failed before and did not run now: {Names(gone)}. They show the bug: do not remove, rename or skip them. Put them back and fix the code.";
                var broken = tests.Failures.Where(f => _passed.ContainsKey(Key(f))).ToList();
                if (broken.Count > 0) return Prefix + $"These tests passed before and fail now: {Names(broken)}. Fix what your change broke.\n" + Compact(_context.Verification.LastReport!);
                if (_changed && tests.Failed > 0 && _said.Add("failing"))
                    return Prefix + "Tests still fail:\n" + Compact(_context.Verification.LastReport!) + "\nFix the cause. If a failure has nothing to do with the request, leave it and say so in your answer.";
            }

            var altered = _protectedTests.Where(p => BackupStore.Hash(p.Key) != p.Value).Select(p => p.Key).ToList();
            if (altered.Count > 0 && _said.Add("altered"))
                return Prefix + $"A test that failed before was changed in {string.Join(", ", altered.Take(MaxShown).Select(_context.Display))}. If that made it pass instead of the fix, put it back; if it had to change, say so in your answer.";
            return null;
        }

        /// <summary>The tests that failed before and have no result in a run of all tests: removed, renamed or skipped.</summary>
        List<TestCaseResult> NotRun(TestRunSummary tests) => _failures.Where(f => !tests.Cases.Any(c => c.SameCase(f) && !Skipped(c))).ToList();

        static bool Skipped(TestCaseResult c) => string.Equals(c.Outcome, "NotExecuted", StringComparison.OrdinalIgnoreCase);

        static string Key(TestCaseResult c) => c.MethodName + "\n" + c.Name + "\n" + c.DataRow;

        void KeepPassed(TestCaseResult c)
        {
            if (_passed.Count < MaxPassed) _passed[Key(c)] = c;
        }

        void Remember(TestRunSummary tests)
        {
            foreach (var c in tests.Cases.Where(c => c.IsPassed)) KeepPassed(c);
            // The model may correct a test it wrote itself, and one it changed for the request.
            var written = new HashSet<string>(_context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn && BugReproduction.IsTestFile(_context.Display(c.Target)))
                .Select(c => c.Target), PathUtil.Comparer);
            foreach (var failure in tests.Failures)
            {
                if (_failures.Count >= MaxCases || _failures.Any(f => f.SameCase(failure)) || _passed.ContainsKey(Key(failure))) continue;
                var path = BuildRunner.Frames(failure.StackTrace, _context.Root).Reverse().Select(f => f.Path)
                    .FirstOrDefault(f => BugReproduction.IsTestFile(_context.Display(f)) && File.Exists(f));
                if (path is null ? written.Count > 0 : written.Contains(path)) continue;
                _failures.Add(failure);
                if (path is not null && BackupStore.Hash(path) is { } hash && hash != BackupStore.Unreadable) _protectedTests[path] = hash;
            }
        }

        /// <summary>Only when the edits since then broke a test that passed. A compiler error may be half of a larger change.</summary>
        bool MayRestore(TestRunSummary tests)
        {
            if (_testsOnly || _verifiedBackup < 0 || _restored >= 2 || _context.Backups.Count <= _verifiedBackup) return false;
            return _context.Backups.Changes.Skip(_verifiedBackup).All(c => c.Turn == _context.Backups.CurrentTurn && c.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                       !BugReproduction.IsTestFile(_context.Display(c.Target))) &&
                   tests.Failures.Any(f => _passed.ContainsKey(Key(f)));
        }

        /// <summary>
        /// Puts the one file changed since all tests passed back to how it was then; null when that is not certain: more files, or
        /// someone else changed it in the meantime.
        /// </summary>
        string? Restore()
        {
            var backups = _context.Backups;
            var files = backups.Changes.Skip(_verifiedBackup).GroupBy(c => c.Target, PathUtil.Comparer).ToList();
            if (files.Count != 1) return null;
            string path = files[0].Key;
            if (files[0].First().Backup is not { } copy || files[0].Last().AfterHash is not { } expected || expected == BackupStore.Unreadable ||
                !_verifiedHashes.TryGetValue(path, out var verified) || !PathUtil.IsUnder(_context.Root, path) || !PathUtil.IsSafePath(copy) ||
                !_context.Permissions.CanProceedWithoutPrompt("edit", _context.Display(path))) return null;
            try
            {
                if (new FileInfo(copy).Length > _context.Limits.MaxFileBytes) return null;
                var original = File.ReadAllBytes(copy);
                if (BackupStore.HashBytes(original) != verified) return null;
                using (var opened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (opened.Length > _context.Limits.MaxFileBytes || !PathUtil.IsUnder(_context.Root, path)) return null;
                    using var now = new MemoryStream();
                    opened.CopyTo(now);
                    if (BackupStore.HashBytes(now.ToArray()) != expected) return null;
                    opened.Position = 0;
                    opened.Write(original, 0, original.Length);
                    opened.SetLength(original.Length);
                }

                backups.Touched(path);
                _context.Tracker.Forget(path);
                backups.RemoveAfter(_verifiedBackup);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        static string Names(IReadOnlyCollection<TestCaseResult> cases) =>
            string.Join(", ", cases.Take(MaxShown).Select(c => c.MethodName)) + (cases.Count > MaxShown ? $" and {cases.Count - MaxShown} more" : "");

        static string Compact(CheckReport report)
        {
            var lines = report.Diagnostics.Where(d => d.IsError)
                .GroupBy(d => (d.File, d.Line, d.Code, d.Message)).Select(g => g.First()).Take(MaxShown)
                .Select(d => $"{d.Code} {Path.GetFileName(d.File)}:{d.Line} {OneLine(d.Message)}").ToList();
            if (lines.Count == 0 && report.Tests is { } tests) lines.AddRange(tests.Failures.Take(MaxShown).Select(f => $"{f.MethodName}: {OneLine(f.Message ?? "")}"));
            return lines.Count == 0 ? OneLine(report.Text) : string.Join("\n", lines);
        }

        static string OneLine(string text)
        {
            var line = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length <= 180 ? line : line.Substring(0, 180) + "...";
        }
    }
}
