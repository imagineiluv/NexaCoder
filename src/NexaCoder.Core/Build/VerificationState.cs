using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Build
{
    /// <summary>What was found out about a new test that fails: it is wrong, in this line, and not the code it calls.</summary>
    public sealed record TestVerdict(string Path, int Line, string Text);

    /// <summary>
    /// Remembers when the repository was last built or tested (as a BackupStore version), so the agent can tell
    /// whether code changed since, and keeps the last report for the automatic check after a turn.
    /// </summary>
    public sealed class VerificationState
    {
        static readonly string[] CopySourceExtensions =
        {
            ".cs", ".vb", ".fs", ".fsi", ".csx", ".xaml", ".resx", ".razor", ".cshtml", ".settings",
            ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".props", ".targets", ".sln", ".slnx", ".config", ".json",
            ".c", ".cpp", ".h", ".hpp",
        };

        static readonly string[] AdditionalVerificationExtensions =
        {
            ".yaml", ".yml", ".xml", ".runsettings", ".editorconfig", ".sql", ".csv",
        };

        static readonly string[] ProjectExtensions = { ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".props", ".targets", ".sln", ".slnx" };

        /// <summary>Change version when the default target was last built (by the agent or automatically).</summary>
        public int BuiltVersion { get; private set; }

        /// <summary>Change version when the default target's tests last ran.</summary>
        public int TestedVersion { get; private set; }

        /// <summary>Change version when tests last ran, all of them or some.</summary>
        public int TestRunVersion { get; private set; }

        /// <summary>Change version when the last build or test ran, whatever its target was.</summary>
        public int LastVersion { get; private set; } = -1;

        public CheckReport? LastReport { get; private set; }
        public CheckJob? LastJob { get; private set; }

        /// <summary>About the failure in the last report (agent.testVotes); null when nothing was found out.</summary>
        public TestVerdict? Verdict { get; set; }

        int _buildPassed = -1;
        int _testsPassed = -1;
        int _failed = -1;
        string? _buildFingerprint, _testFingerprint, _failedFingerprint, _buildAttemptFingerprint, _testAttemptFingerprint;
        string? _root;
        int _testFailureVersion = -1;
        string? _testFailureFingerprint;
        // Distinguish a new full-suite receipt from one already present at the beginning
        // of a request, including when the requested file is not a normal build input.
        internal long FullSuiteReceiptCount { get; private set; }
        int _fullSuiteReceiptVersion = -1;
        int _recipeBuildVersion = -1, _recipeTestVersion = -1;

        internal bool FullSuiteVerifiedAfter(long start, BackupStore backups, IEnumerable<string> explicitTargets) =>
            FullSuiteReceiptCount > start && _fullSuiteReceiptVersion == _testsPassed &&
            !backups.ChangedSince(_fullSuiteReceiptVersion).Intersect(explicitTargets, PathUtil.Comparer).Any() &&
            Verified(backups) == "test";

        // A recipe consumes only a structured, stable, current default-target receipt
        // already obtained by the ordinary build/test tools. It never starts a process.
        internal (string Fingerprint, int Version)? CurrentRecipeReceipt(bool test, string root, BackupStore backups)
        {
            if (_root is null || !PathUtil.Comparer.Equals(PathUtil.Normalize(_root), PathUtil.Normalize(root))) return null;
            int version = test ? _testsPassed : _buildPassed;
            string? fingerprint = test ? _testFingerprint : _buildFingerprint;
            if (version < 0 || fingerprint is null || (test ? _recipeTestVersion : _recipeBuildVersion) != version ||
                backups.ChangedSince(version).Any(IsBuildInput) || !Matches(fingerprint) || Verified(backups) is null)
                return null;
            return (fingerprint, version);
        }

        bool Matches(string? fingerprint) => _root is null ? fingerprint is null : fingerprint is not null && fingerprint == VerificationInputs.Capture(_root);

        public bool LastReportIsCurrent(BackupStore backups) => LastVersion >= 0 &&
            !backups.ChangedSince(LastVersion).Any(IsBuildInput) && Matches(LastReport?.InputFingerprint);

        public bool NeedsCheck(bool test, BackupStore backups)
        {
            var version = test ? TestedVersion : BuiltVersion;
            if (backups.ChangedSince(version).Any(IsBuildInput)) return true;
            var fingerprint = test ? _testAttemptFingerprint : _buildAttemptFingerprint;
            return fingerprint is not null && !Matches(fingerprint);
        }

        /// <summary>
        /// "test" or "build": what passed on the code as it is now. Null when nothing did, or when a check failed on this code.
        /// </summary>
        public string? Verified(Files.BackupStore backups)
        {
            string? current = _root is null ? null : VerificationInputs.Capture(_root);
            bool Current(int version, string? fingerprint) => version >= 0 && !backups.ChangedSince(version).Any(IsBuildInput)
                && (_root is null || current is not null && fingerprint == current);
            return Current(_failed, _failedFingerprint) ? null : Current(_testsPassed, _testFingerprint) ? "test" : Current(_buildPassed, _buildFingerprint) ? "build" : null;
        }

        /// <summary>The last test run failed, and the code was changed after it: whether they pass now is not known.</summary>
        public bool TestsOpen(Files.BackupStore backups) => _testFailureVersion >= 0 &&
            (backups.ChangedSince(_testFailureVersion).Any(IsBuildInput) ||
             _testFailureFingerprint is not null && !Matches(_testFailureFingerprint));

        /// <summary>The report of the last test run when it failed on the code as it is now; else null.</summary>
        public CheckReport? TestsFail(Files.BackupStore backups) => LastJob is { IsTest: true } ? Fails(backups) : null;

        /// <summary>The report of the last build or test run when it failed on the code as it is now; else null.</summary>
        public CheckReport? Fails(Files.BackupStore backups) =>
            LastReport is { Outcome: CheckOutcome.Failed, OnlySetupErrors: false, NoTestMatched: false } report && LastReportIsCurrent(backups) ? report : null;

        /// <summary>Where the last build or test run failed in this file, on the code as it is now, and with what; null when it did not.</summary>
        public (int Line, string What)? FailsIn(string fullPath, string root, Files.BackupStore backups)
        {
            if (Fails(backups) is not { } report) return null;
            var error = report.Diagnostics.FirstOrDefault(d => d.IsError && d.Line > 0 && d.File is not null && PathUtil.Comparer.Equals(PathUtil.Normalize(d.File), fullPath));
            if (error is not null) return (error.Line, OneLine($"{error.Code}: {error.Message}"));
            foreach (var failure in report.Tests?.Failures ?? Enumerable.Empty<TestCaseResult>())
            {
                foreach (var (path, line) in BuildRunner.Frames(failure.StackTrace, root))
                {
                    if (PathUtil.Comparer.Equals(path, fullPath)) return (line, OneLine(failure.Message ?? failure.Name));
                }
            }

            return null;
        }

        static string OneLine(string text)
        {
            const int Max = 200;
            text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length > Max ? text.Substring(0, Max) + "..." : text;
        }

        internal event Action<CheckJob, CheckReport>? Recorded;

        public CheckReport Record(CheckJob job, CheckReport report, int version)
        {
            if (job.WorkingDirectory is { Length: > 0 }) _root = job.WorkingDirectory;
            bool usable = _root is null || Matches(report.InputFingerprint);

            // A filter that matches nothing is not a source failure or a verification attempt. Keep
            // any previous useful check and its scope/fingerprint, but return an unavailable receipt.
            if (report.NoTestMatched)
            {
                if (report.Outcome != CheckOutcome.Unavailable)
                    report = new CheckReport(CheckOutcome.Unavailable, report.Text)
                    {
                        Tests = report.Tests,
                        Diagnostics = report.Diagnostics,
                        InputFingerprint = report.InputFingerprint,
                        NoTestMatched = true,
                        OnlySetupErrors = report.OnlySetupErrors,
                        ProblemIsPermanent = report.ProblemIsPermanent,
                    };
                if (LastReport is null) (LastJob, LastReport, LastVersion) = (job, report, version);
                Recorded?.Invoke(job, report);
                return report;
            }

            if (!usable && report.Outcome != CheckOutcome.Unavailable)
                report = new CheckReport(CheckOutcome.Unavailable, "Verification evidence no longer matches the current inputs. Rerun the check.\n" + report.Text)
                {
                    Tests = report.Tests,
                    Diagnostics = report.Diagnostics,
                    OnlySetupErrors = report.OnlySetupErrors,
                    ProblemIsPermanent = report.ProblemIsPermanent,
                };
            LastJob = job;
            LastReport = report;
            LastVersion = version;
            Verdict = null;
            if (report.Outcome == CheckOutcome.Failed && usable)
            {
                _failed = version;
                _failedFingerprint = report.InputFingerprint;
            }
            if (job.IsTest)
            {
                TestRunVersion = version;
                // A scoped green or unavailable run cannot dismiss a previously observed failure.
                if (report.Outcome == CheckOutcome.Failed && !report.OnlySetupErrors && usable)
                {
                    _testFailureVersion = version;
                    _testFailureFingerprint = report.InputFingerprint;
                }
            }
            // An attempt and a successful check are different facts. A scoped test never replaces a full test attempt.
            if (job.IsDefaultTarget && (!job.IsTest || job.Filter is null))
            {
                if (job.IsTest)
                {
                    TestedVersion = version;
                    _testAttemptFingerprint = report.InputFingerprint;
                    _testsPassed = -1;
                    _recipeTestVersion = -1;
                    if (job.IsFullTestScope && report.Outcome == CheckOutcome.Passed && report.Tests is { Passed: > 0, Failed: 0, Skipped: 0, RunFailed: false } && usable)
                    {
                        _testsPassed = version;
                        _testFingerprint = report.InputFingerprint;
                        if (report.InputFingerprint is not null)
                        {
                            FullSuiteReceiptCount++;
                            _fullSuiteReceiptVersion = version;
                            if (job.Tool is "dotnet" or "msbuild") _recipeTestVersion = version;
                        }
                        _failed = -1;
                        _testFailureVersion = -1;
                        _testFailureFingerprint = null;
                    }
                }
                else
                {
                    BuiltVersion = version;
                    _buildAttemptFingerprint = report.InputFingerprint;
                    _buildPassed = -1;
                    _recipeBuildVersion = -1;
                    if (report.Outcome == CheckOutcome.Passed && usable)
                    {
                        _buildPassed = version;
                        _buildFingerprint = report.InputFingerprint;
                        if (report.InputFingerprint is not null && (job.Tool is "dotnet" or "msbuild")) _recipeBuildVersion = version;
                    }
                }
            }
            Recorded?.Invoke(job, report);
            return report;
        }

        /// <summary>Files whose change can break the build (source, project and resource files; not docs).</summary>
        public static bool IsBuildInput(string path)
        {
            var ext = Path.GetExtension(path);
            return IsCopySource(path) || AdditionalVerificationExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
        }

        // Generated reports may affect verification without being source to copy back.
        internal static bool IsCopySource(string path) => CopySourceExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        public static bool IsProjectFile(string path) => ProjectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }
    /// <summary>Observed working-tree evidence, not a release snapshot. Fails closed for unreadable or linked input paths.</summary>
    internal sealed class VerificationInputs : IDisposable
    {
        readonly string _root;
        readonly FileSystemWatcher? _watcher;
        int _changed;
        public string? Before { get; }

        public VerificationInputs(string root)
        {
            _root = root;
            try
            {
                _watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
                // Windows can report a directory timestamp change for earlier writes to its children.
                // Child file writes and directory create/delete/rename have their own notifications.
                _watcher.Changed += (_, e) => { if (!Directory.Exists(e.FullPath)) Notice(e.FullPath); };
                _watcher.Created += (_, e) => Notice(e.FullPath);
                _watcher.Deleted += (_, e) => Notice(e.FullPath);
                _watcher.Renamed += (_, e) => { Notice(e.OldFullPath); Notice(e.FullPath); };
                _watcher.Error += (_, _) => Interlocked.Exchange(ref _changed, 1);
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                Interlocked.Exchange(ref _changed, 1);
            }
            Before = Capture(root);
        }

        void Notice(string path)
        {
            if (!Excluded(_root, path) && (VerificationState.IsBuildInput(path) || !Path.HasExtension(path)))
                Interlocked.Exchange(ref _changed, 1);
        }

        public string? StableFingerprint()
        {
            var after = Capture(_root);
            return Before is not null && Before == after && Volatile.Read(ref _changed) == 0 ? after : null;
        }

        static bool Excluded(string root, string path) => PathUtil.Relative(root, path).Split('/')
            .Any(part => FileWalker.AlwaysSkippedDirectories.Contains(part) || part.Equals("packages", StringComparison.OrdinalIgnoreCase));

        public static string? Capture(string root)
        {
            try
            {
                var pending = new Stack<string>();
                pending.Push(root);
                var inputs = new List<string>();
                while (pending.Count > 0)
                {
                    var dir = pending.Pop();
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return null;
                    foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                    {
                        if (Excluded(root, entry)) continue;
                        var attributes = File.GetAttributes(entry);
                        bool directory = (attributes & FileAttributes.Directory) != 0;
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            if (directory || VerificationState.IsBuildInput(entry)) return null;
                            continue;
                        }
                        if (directory) pending.Push(entry);
                        else if (VerificationState.IsBuildInput(entry)) inputs.Add(entry);
                    }
                }

                using var manifest = new MemoryStream();
                using var writer = new BinaryWriter(manifest, Encoding.UTF8, leaveOpen: true);
                using var sha = SHA256.Create();
                foreach (var file in inputs.OrderBy(f => PathUtil.Relative(root, f), StringComparer.Ordinal))
                {
                    writer.Write(PathUtil.Relative(root, file));
                    using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    writer.Write(sha.ComputeHash(stream));
                }
                writer.Flush();
                manifest.Position = 0;
                return Convert.ToBase64String(sha.ComputeHash(manifest));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
            {
                return null;
            }
        }

        public void Dispose() => _watcher?.Dispose();
    }
}
