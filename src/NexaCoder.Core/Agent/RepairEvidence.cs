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
    /// Bounded, observed evidence for a small-model repair. This does not infer correctness from
    /// an edit or from the model's answer. Full test evidence must include the exact original
    /// failing cases and at least one independent passing case. Only owned, post-check source
    /// edits that demonstrably regress that evidence may be reverted.
    /// </summary>
    internal sealed class RepairEvidence
    {
        const int MaxCases = 8;
        const int MaxAttempts = 4;
        const int MaxSameFileEdits = 2;
        static readonly Regex TestsRequested = new(
            @"(?:단위\s*)?테스트.{0,100}(?:추가|작성|만들|만드|짜|써|넣)(?!\S{0,3}지\s*(?:말|마|않))|\b(?:add|write|create)\b.{0,80}\btests?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex NoProductionChanges = new(
            @"(?:제품|프로덕션|소스|구현)\s*코드.{0,20}(?:고치|수정하|변경하|손대|건드리)지\s*(?:마|말|않)|\b(?:do not|don'?t|never|without)\s+(?:chang\w*|edit\w*|modif\w*|touch\w*)\s+(?:the\s+)?(?:production|implementation|source|application)\s+code\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex NoTests = new(
            @"테스트.{0,15}(?:실행|돌리|작성|추가)지?\s*(?:마|말|않)|\b(?:do not|don'?t|never|without)\s+(?:run\w*|add\w*|writ\w*)\s+(?:any\s+)?tests?\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        readonly bool _testsOnly;
        readonly bool _explicitCheck;
        readonly int _maxAttempts;
        readonly Dictionary<string, string> _protectedTests = new(PathUtil.Comparer);
        readonly List<TestCaseResult> _originalFailures = new();
        readonly Dictionary<string, HashSet<string>> _states = new(PathUtil.Comparer);
        readonly Dictionary<string, int> _editsSinceCheck = new(PathUtil.Comparer);
        readonly HashSet<string> _rejectedCalls = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> _verifiedHashes = new(PathUtil.Comparer);
        readonly HashSet<string> _dirtyCalls = new(StringComparer.Ordinal);
        CheckReport? _seen;
        int _checkedVersion;
        int _attempts;
        int _verifiedBackup = -1;
        List<TestCaseResult> _verifiedCases = new();
        bool _automaticOff;
        bool _baselineAmbiguous;
        bool _changed;
        bool _cycle;
        bool _hadFailure;
        int _reversions;
        int _verifiedVersion = -1;

        RepairEvidence(ToolContext context, bool testsOnly, bool explicitCheck)
        {
            _context = context;
            _testsOnly = testsOnly;
            _explicitCheck = explicitCheck;
            _maxAttempts = Math.Min(MaxAttempts, Math.Max(1, context.Config.Build.MaxFixAttempts + 1));
            _automaticOff = string.Equals(context.Config.Build.Verify, "off", StringComparison.OrdinalIgnoreCase);
            // An existing pipeline may have made edits before the normal loop is entered.
            // Its current full result can be adopted; a scoped/build/unavailable result cannot.
            _changed = context.Backups.Changes.Any(c => c.Turn == context.Backups.CurrentTurn && VerificationState.IsBuildInput(c.Target));
            _seen = _changed ? null : context.Verification.LastReport;
            _checkedVersion = context.Backups.Version;
        }

        public static RepairEvidence? For(string input, ToolContext context, bool building)
        {
            bool testsOnly = NoProductionChanges.IsMatch(input) && TestsRequested.IsMatch(input);
            if (!building || !testsOnly && (ModelProfile.For(context.Config) != ModelProfile.Small ||
                string.Equals(context.Config.Build.Verify, "off", StringComparison.OrdinalIgnoreCase) || NoTests.IsMatch(input))) return null;
            bool editsTests = Regex.IsMatch(input, @"테스트.{0,30}(?:수정|고쳐|고치|변경)|\b(?:fix|repair|correct|modify)\s+(?:the\s+)?(?:unit\s+)?tests?\b", RegexOptions.IgnoreCase);
            bool repair = !editsTests && FixPipeline.Fits(input) && RuleClassifier.TellsToChange(input);
            bool explicitCheck = Regex.IsMatch(input, @"\b[A-Za-z0-9_.-]+\.cs(?![A-Za-z0-9_]|\.[A-Za-z0-9_])", RegexOptions.IgnoreCase) &&
                Regex.IsMatch(input, @"테스트.{0,20}(?:실행|검증|확인)|(?:run|execute)\s+(?:the\s+)?tests?", RegexOptions.IgnoreCase);
            return testsOnly || repair ? new RepairEvidence(context, testsOnly, explicitCheck) : null;
        }

        // A narrow typed repair has its own explicit overflow/authority checks. Do not
        // require the general recipe classifier to recognize every language's overflow term.
        internal static RepairEvidence? ForTypedOverflow(string input, ToolContext context, bool building)
        {
            if (!building || ModelProfile.For(context.Config) != ModelProfile.Small ||
                string.Equals(context.Config.Build.Verify, "off", StringComparison.OrdinalIgnoreCase) ||
                NoTests.IsMatch(input) || NoProductionChanges.IsMatch(input) || !RuleClassifier.TellsToChange(input) ||
                !Regex.IsMatch(RuleClassifier.WithoutNegated(input), @"\boverflow\b|오버플로", RegexOptions.IgnoreCase) ||
                !Regex.IsMatch(RuleClassifier.WithoutNegated(input), @"\b(?:fix|repair|correct)\b|고쳐|수정|해결", RegexOptions.IgnoreCase))
                return null;
            return new RepairEvidence(context, testsOnly: false, explicitCheck: true);
        }

        public static bool TestsOnly(string input) => NoProductionChanges.IsMatch(input) && TestsRequested.IsMatch(input);

        static readonly HashSet<string> SafeReads = new(StringComparer.Ordinal) {
            "read", "glob", "grep", "outline", "find_symbol", "find_references", "changes", "compare_projects", "todo_write", "build", "test" };

        public bool HasScope => _testsOnly || _protectedTests.Count > 0;

        public string? Refusal(string tool, string? path, string signature)
        {
            bool scoped = HasScope;
            if (!EditVote.EditTools.Contains(tool))
                return scoped && !SafeReads.Contains(tool)
                    ? "This scoped request preserves production code or the independent failing tests. Use read/test and narrowly scoped file edits, not an arbitrary command or multi-file mutation." : null;
            if (string.IsNullOrEmpty(path)) return scoped ? "A concrete scoped path is required before editing." : null;
            string full;
            try { full = _context.ResolvePath(path!); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return scoped ? "Invalid scoped edit path." : null; }
            if (scoped && !PathUtil.IsUnder(_context.Root, full)) return "Unsafe or out-of-repository edit path." ;
            if (_testsOnly && (!full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !BugReproduction.IsTestFile(_context.Display(full))))
                return "This request explicitly limits changes to tests. Keep production code unchanged; use its real public API to set test state.";
            if (_protectedTests.ContainsKey(full))
                return "This is a pre-existing failing test, retained as independent evidence. Fix production code; do not edit its expected result to make it pass.";
            if (_rejectedCalls.Contains(signature) && VerifiedCurrent())
                return "That exact edit already regressed the verified candidate and was reverted. It would repeat a known failed state. Preserve the verified candidate; only change it for a distinct requirement with new evidence.";
            if (_attempts >= _maxAttempts && _cycle && _context.Backups.Version != _checkedVersion)
                return "Repeated unverified source states exhausted the automatic check budget. Run a real test now before editing again.";
            return null;
        }

        public void AfterEdit(int beforeCount, string signature)
        {
            var backups = _context.Backups;
            foreach (var change in backups.Changes.Skip(beforeCount).Where(c => c.Turn == backups.CurrentTurn && VerificationState.IsBuildInput(c.Target)))
            {
                if (change.AfterHash is null || change.AfterHash == BackupStore.Unreadable || BackupStore.Differs(change.Target, change.AfterHash)) continue;
                _changed = true;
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

        public bool ShouldCheck => !_automaticOff && _attempts < _maxAttempts && _changed &&
            _context.Backups.Version != _checkedVersion &&
            (_hadFailure || _testsOnly || _explicitCheck || _cycle || _editsSinceCheck.Values.Any(n => n >= MaxSameFileEdits));

        public bool ShouldFinishCheck => !_automaticOff && _attempts < _maxAttempts && _changed &&
            (_testsOnly || _hadFailure || _explicitCheck || _cycle) && !VerifiedCurrent() &&
            (_context.Backups.Version != _checkedVersion || _context.Verification.LastJob is not { IsFullTestScope: true } ||
             !_context.Verification.LastReportIsCurrent(_context.Backups));

        public void StartedCheck() => _attempts++;
        public void CheckUnavailable() => _automaticOff = true;

        public bool VerifiedCurrent() => _verifiedBackup >= 0 && _verifiedVersion == _context.Backups.Version && _context.Verification.Verified(_context.Backups) == "test" &&
            _protectedTests.All(p => BackupStore.Hash(p.Key) == p.Value);

        public string? ObserveCheck(Func<string?>? newTestsProof = null)
        {
            var v = _context.Verification;
            var report = v.LastReport;
            if (report is null || ReferenceEquals(report, _seen)) return null;
            _seen = report;
            if (!v.LastReportIsCurrent(_context.Backups) || report.Outcome == CheckOutcome.Unavailable || report.OnlySetupErrors)
                return "[repair evidence] Check unavailable or stale; no test success is established.";
            _checkedVersion = _context.Backups.Version;
            _editsSinceCheck.Clear();
            if (v.LastJob?.IsTest != true && report.Outcome == CheckOutcome.Passed) return null;
            if (report.Outcome == CheckOutcome.Failed)
            {
                _hadFailure = true;
                if (!_testsOnly && _verifiedBackup < 0 && report.Tests is { RunFailed: false } tests)
                    RecordFailures(tests);
                // A verified state is useful only if the later change actually regressed it.
                if (CanRestore(report) && TryRestore() is { Count: > 0 } reverted)
                {
                    _reversions++;
                    foreach (var call in _dirtyCalls) _rejectedCalls.Add(call);
                    _dirtyCalls.Clear();
                    _cycle = true;
                    _context.Stats.Count("repair.revertedVerifiedRegression");
                    // Restoration changed the input version: require fresh independent evidence.
                    return "[repair evidence] Restored the previous verified candidate after a source-only regression (" +
                        string.Join(", ", reverted.Select(_context.Display)) + "). Rerun the full tests on that restored state; do not repeat the rejected edit.";
                }
                _dirtyCalls.Clear();
                return CompactFailure(report);
            }

            _dirtyCalls.Clear();
            if (v.LastJob is not { IsFullTestScope: true } || report.Tests is not { Passed: > 0, Failed: 0, Skipped: 0, RunFailed: false } passed ||
                v.Verified(_context.Backups) != "test" || !CompleteCases(passed))
                return "[repair evidence] This check does not prove the full test suite. Run the default test target without a filter; do not call this verified.";
            if (_testsOnly && (newTestsProof is null ? "No test inventory is available." : newTestsProof()) is { } missing)
                return "[repair evidence] New test execution is not verified: " + missing;
            if (_hadFailure && !_testsOnly)
            {
                if (_baselineAmbiguous || _originalFailures.Count == 0 || _originalFailures.Any(f => !passed.ProvesPassed(f)) ||
                    _protectedTests.Count == 0 || _protectedTests.Any(p => BackupStore.Hash(p.Key) != p.Value))
                    return "[repair evidence] The full run did not prove the exact unchanged original failing cases; repair is not verified.";
                if (!passed.Cases.Any(c => c.IsPassed && !string.IsNullOrWhiteSpace(c.Source) && !_originalFailures.Any(f => f.SameCase(c))))
                    return "[repair evidence] No distinct independent passing test case was observed; repair is not verified.";
            }
            _verifiedBackup = _context.Backups.Count;
            _verifiedVersion = _context.Backups.Version;
            _verifiedHashes.Clear();
            foreach (var file in _context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn).Select(c => c.Target).Distinct(PathUtil.Comparer))
                if (PathUtil.IsUnder(_context.Root, file) && BackupStore.Hash(file) is { } hash && hash != BackupStore.Unreadable)
                    _verifiedHashes[file] = hash;
            _verifiedCases = passed.Cases.Where(c => c.IsPassed && !string.IsNullOrWhiteSpace(c.Source)).Take(1000).ToList();
            _cycle = false;
            _context.Stats.Count("repair.evidencePassed");
            return _hadFailure && !_testsOnly
                ? "[repair evidence] Exact unchanged failing case(s) now passed in the full regression, with independent passing cases. Preserve this verified candidate; other, untested requirements still need evidence."
                : "[repair evidence] Full tests passed on this version. Do not repeat a change merely because your earlier reasoning repeated.";
        }

        // Strict evidence for one automatic candidate, stronger than a general model-led repair.
        internal IReadOnlyList<TestCaseResult>? CandidateBaseline(Func<string, string, string, bool> sourceProof, out string reason)
        {
            reason = "current full failing report unavailable";
            var v = _context.Verification;
            if (v.LastJob is not { IsFullTestScope: true } job || v.LastReport is not { Outcome: CheckOutcome.Failed, InputFingerprint: not null, OnlySetupErrors: false,
                Tests: { Passed: > 0, Failed: > 0, Skipped: 0 } tests } || !v.LastReportIsCurrent(_context.Backups) ||
                tests.ParsedIncompleteRun || (tests.RunFailed && !tests.CaseFailuresOnly)) return null;
            reason = "failure source missing or read permission unavailable";
            // Do not hash or inspect a failing source the user has not authorized us to read.
            foreach (var failure in tests.Failures)
            {
                var oracle = BuildRunner.Frames(failure.StackTrace, _context.Root).Reverse().Select(f => f.Path)
                    .FirstOrDefault(f => PathUtil.IsUnder(_context.Root, f) && BugReproduction.IsTestFile(_context.Display(f)) && File.Exists(f));
                if (oracle is null || !_context.Permissions.CanProceedWithoutPrompt("read", _context.Display(oracle))) return null;
            }
            reason = "original failing identities or assembly receipts are incomplete";
            ObserveCheck();
            // Legacy RunFailed is also true on ordinary failed test cases; only the separate
            // complete parsed receipt permits recording them in this deterministic baseline.
            if (tests.CaseFailuresOnly) RecordFailures(tests);
            if (_baselineAmbiguous || _originalFailures.Count != tests.Failed || _protectedTests.Count == 0 ||
                tests.Cases.Count != tests.Total || tests.Cases.Count(c => c.IsPassed) != tests.Passed ||
                tests.Cases.GroupBy(c => c.Source ?? "", PathUtil.Comparer).Any(g => !HasAssemblyReceipt(g.First(), tests))) return null;
            reason = "failed-test source/PDB identity is unavailable";
            foreach (var failure in _originalFailures)
            {
                var path = BuildRunner.Frames(failure.StackTrace, _context.Root).Reverse().Select(f => f.Path)
                    .FirstOrDefault(f => _protectedTests.ContainsKey(f));
                if (path is null || !_context.Permissions.CanProceedWithoutPrompt("read", _context.Display(path)) ||
                    !Regex.IsMatch(failure.MethodName, @"^[A-Za-z0-9_.]+$") || string.IsNullOrWhiteSpace(failure.Source)) return null;
                var assembly = PathUtil.Normalize(Path.Combine(job.WorkingDirectory, failure.Source!));
                var pdb = Path.ChangeExtension(assembly, ".pdb");
                if (!PathUtil.IsUnder(_context.Root, pdb) || !tests.DebugSymbolHashes.TryGetValue(pdb, out var hash) ||
                    BackupStore.Hash(pdb) != hash || !sourceProof(assembly, path, failure.MethodName)) return null;
            }
            reason = "";
            return _originalFailures.ToList();
        }

        internal bool ExactCandidateCasesPassed(IReadOnlyList<TestCaseResult> expected, string filter)
        {
            var v = _context.Verification;
            if (v.LastJob is not { IsTest: true } job || job.Filter != filter ||
                v.LastReport is not { Outcome: CheckOutcome.Passed, InputFingerprint: not null, Tests: { Passed: > 0, Failed: 0, Skipped: 0, RunFailed: false, ParsedIncompleteRun: false } tests } ||
                !v.LastReportIsCurrent(_context.Backups) || !CompleteCases(tests)) return false;
            return expected.All(f => tests.ProvesPassed(f)) && _protectedTests.All(p => BackupStore.Hash(p.Key) == p.Value);
        }

        // Restore only the exact single owned candidate; never overwrite intervening external edits.
        internal static bool RestoreCandidate(ToolContext context, string path, string originalHash, int from)
        {
            var backups = context.Backups;
            var changes = backups.Changes.Skip(from).ToList();
            if (changes.Count != 1 || !PathUtil.Comparer.Equals(changes[0].Target, path) ||
                changes[0].Turn != backups.CurrentTurn || context.MutationScope?.Allows(context, path) != true ||
                changes[0].Backup is not { } copy || changes[0].AfterHash is not { } expected || expected == BackupStore.Unreadable ||
                !PathUtil.IsSafePath(copy) || !context.Permissions.CanProceedWithoutPrompt("edit", context.Display(path))) return false;
            try
            {
                if (new FileInfo(copy).Length > context.Limits.MaxFileBytes) return false;
                var original = File.ReadAllBytes(copy);
                if (BackupStore.HashBytes(original) != originalHash) return false;
                using (var opened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (opened.Length > context.Limits.MaxFileBytes || !PathUtil.IsUnder(context.Root, path)) return false;
                    using var observed = new MemoryStream();
                    opened.CopyTo(observed);
                    if (BackupStore.HashBytes(observed.ToArray()) != expected || !PathUtil.IsUnder(context.Root, path) ||
                        !context.Permissions.CanProceedWithoutPrompt("edit", context.Display(path))) return false;
                    opened.Position = 0;
                    opened.Write(original, 0, original.Length);
                    opened.SetLength(original.Length);
                }
                if (!PathUtil.IsUnder(context.Root, path) || BackupStore.Hash(path) != originalHash) return false;
                backups.Touched(path);
                context.Tracker.Forget(path);
                backups.RemoveAfter(from);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        public string? FinishProblem(Func<string?>? newTestsProof = null)
        {
            if (!(_testsOnly || _hadFailure || _explicitCheck || _cycle)) return null;
            if (_testsOnly && (newTestsProof is null ? "No test inventory is available." : newTestsProof()) is { } missing)
                return "[repair evidence] New test execution is not verified: " + missing;
            if (!VerifiedCurrent())
                return "[repair evidence] Current repair is not verified by the full regression including the original failing cases. Do not report test success; obtain the missing evidence or report the limit.";
            return null;
        }

        void RecordFailures(TestRunSummary tests)
        {
            if (tests.Total != tests.Cases.Count || tests.Failed != tests.Failures.Count ||
                tests.Failed != tests.Cases.Count(c => !c.IsPassed && !c.Outcome.Equals("NotExecuted", StringComparison.OrdinalIgnoreCase)))
                _baselineAmbiguous = true;
            foreach (var failure in tests.Failures)
            {
                // Test files already written in this turn may be corrected: do not treat them as the independent oracle.
                var path = BuildRunner.Frames(failure.StackTrace, _context.Root).Reverse().Select(f => f.Path)
                    .FirstOrDefault(f => PathUtil.IsUnder(_context.Root, f) && BugReproduction.IsTestFile(_context.Display(f)) && File.Exists(f));
                if (path is null || _context.Backups.Changes.Any(c => c.Turn == _context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, path)))
                { _baselineAmbiguous = true; continue; }
                var hash = BackupStore.Hash(path);
                if (hash is null || hash == BackupStore.Unreadable || !HasAssemblyReceipt(failure, tests) || tests.Cases.Count(c => c.SameCase(failure)) != 1)
                { _baselineAmbiguous = true; continue; }
                if (_originalFailures.Any(f => f.SameCase(failure))) continue;
                if (_originalFailures.Count == MaxCases) { _baselineAmbiguous = true; continue; }
                _originalFailures.Add(failure);
                _protectedTests[path] = hash;
            }
        }

        bool CompleteCases(TestRunSummary tests) => tests.Total == tests.Cases.Count &&
            tests.Passed == tests.Cases.Count(c => c.IsPassed) && tests.Failed == tests.Failures.Count &&
            tests.Cases.All(c => c.IsPassed && !string.IsNullOrWhiteSpace(c.Source)) &&
            tests.Cases.GroupBy(c => c.Source!, PathUtil.Comparer).All(g => HasAssemblyReceipt(g.First(), tests)) &&
            tests.Cases.GroupBy(c => (c.MethodName, c.Name, Source: Compat.IsWindows ? c.Source!.ToUpperInvariant() : c.Source!, c.DataRow)).All(g => g.Count() == 1);

        bool HasAssemblyReceipt(TestCaseResult item, TestRunSummary tests)
        {
            if (string.IsNullOrWhiteSpace(item.Source) || _context.Verification.LastJob is not { Target: not null } job) return false;
            try
            {
                string path = PathUtil.Normalize(Path.Combine(job.WorkingDirectory, item.Source!));
                return PathUtil.IsUnder(_context.Root, path) && tests.AssemblyHashes.TryGetValue(path, out var hash) &&
                    hash != BackupStore.Unreadable && BackupStore.Hash(path) == hash;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return false; }
        }

        // Be intentionally conservative: only one existing source file, not deletion or creation.
        // Revalidate the verified original and exact edited bytes under the same writer handle.
        List<string>? TryRestore()
        {
            var backups = _context.Backups;
            var files = backups.Changes.Skip(_verifiedBackup).GroupBy(c => c.Target, PathUtil.Comparer).ToList();
            if (files.Count != 1) return null;
            var file = files[0];
            string path = file.Key;
            var copy = file.First().Backup;
            string? expected = file.Last().AfterHash;
            if (_context.MutationScope is { } scope && !scope.Allows(_context, path)) return null;
            if (copy is null || expected is null || expected == BackupStore.Unreadable ||
                !_verifiedHashes.TryGetValue(path, out var verified) ||
                !PathUtil.IsUnder(_context.Root, path) || !PathUtil.IsSafePath(copy) ||
                !_context.Permissions.CanProceedWithoutPrompt("edit", _context.Display(path))) return null;
            try
            {
                if (new FileInfo(copy).Length > _context.Limits.MaxFileBytes) return null;
                var original = File.ReadAllBytes(copy);
                if (BackupStore.HashBytes(original) != verified) return null;
                using (var opened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (opened.Length > _context.Limits.MaxFileBytes || !PathUtil.IsUnder(_context.Root, path)) return null;
                    using var observed = new MemoryStream();
                    opened.CopyTo(observed);
                    if (BackupStore.HashBytes(observed.ToArray()) != expected || !PathUtil.IsUnder(_context.Root, path) ||
                        !_context.Permissions.CanProceedWithoutPrompt("edit", _context.Display(path))) return null;
                    opened.Position = 0;
                    opened.Write(original, 0, original.Length);
                    opened.SetLength(original.Length);
                }
                if (!PathUtil.IsUnder(_context.Root, path) || BackupStore.Hash(path) != verified) return null;
                backups.Touched(path);
                _context.Tracker.Forget(path);
                backups.RemoveAfter(_verifiedBackup);
                return new List<string> { path };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        bool CanRestore(CheckReport report)
        {
            if (_testsOnly || _verifiedBackup < 0 || _reversions >= 2 || _context.Backups.Count <= _verifiedBackup) return false;
            var edits = _context.Backups.Changes.Skip(_verifiedBackup).ToList();
            if (edits.Any(c => c.Turn != _context.Backups.CurrentTurn || !c.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                               BugReproduction.IsTestFile(_context.Display(c.Target)))) return false;
            // A compiler error or a previously passed exact case failing again proves a regression.
            return report.Diagnostics.Any(d => d.IsError) ||
                report.Tests is { RunFailed: false } tests && tests.Failures.Any(f => _verifiedCases.Any(p => p.SameCase(f)));
        }

        static string CompactFailure(CheckReport report)
        {
            var lines = report.Diagnostics.Where(d => d.IsError)
                .GroupBy(d => (d.File, d.Line, d.Code, d.Message)).Select(g => g.First()).Take(3)
                .Select(d => $"{d.Code} {Path.GetFileName(d.File)}:{d.Line} {OneLine(d.Message)}").ToList();
            if (lines.Count == 0 && report.Tests is { } tests)
                lines.AddRange(tests.Failures.Take(3).Select(f => $"{f.MethodName}: {OneLine(f.Message ?? "")}"));
            return "[repair evidence] Test/check failed. Fix the actual cause and run again before another speculative edit.\n" +
                (lines.Count == 0 ? OneLine(report.Text) : string.Join("\n", lines));
        }
        static string OneLine(string s)
        {
            var line = string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length <= 180 ? line : line.Substring(0, 180) + "...";
        }
    }
}
