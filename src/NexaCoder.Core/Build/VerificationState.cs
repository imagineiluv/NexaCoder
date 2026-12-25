using System;
using System.IO;
using System.Linq;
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
        static readonly string[] BuildInputExtensions =
        {
            ".cs", ".vb", ".fs", ".fsi", ".csx", ".xaml", ".resx", ".razor", ".cshtml", ".settings",
            ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".props", ".targets", ".sln", ".slnx", ".config", ".json",
            ".c", ".cpp", ".h", ".hpp",
        };

        static readonly string[] ProjectExtensions = { ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".props", ".targets", ".sln", ".slnx" };

        /// <summary>Change version when the default target was last built (by the agent or automatically).</summary>
        public int BuiltVersion { get; private set; }

        /// <summary>Change version when the default target's tests last ran.</summary>
        public int TestedVersion { get; private set; }

        /// <summary>Change version when tests last ran, all of them or some.</summary>
        public int TestRunVersion { get; private set; }

        /// <summary>Change version when the last build or test ran, whatever its target was.</summary>
        public int LastVersion { get; private set; }

        public CheckReport? LastReport { get; private set; }
        public CheckJob? LastJob { get; private set; }

        /// <summary>About the failure in the last report (agent.testVotes); null when nothing was found out.</summary>
        public TestVerdict? Verdict { get; set; }

        int _buildPassed = -1;
        int _testsPassed = -1;
        int _failed = -1;
        bool _testsFailed;

        /// <summary>
        /// "test" or "build": what passed on the code as it is now. Null when nothing did, or when a check failed on this code.
        /// </summary>
        public string? Verified(Files.BackupStore backups)
        {
            bool Current(int version) => version >= 0 && !backups.ChangedSince(version).Any(IsBuildInput);
            return Current(_failed) ? null : Current(_testsPassed) ? "test" : Current(_buildPassed) ? "build" : null;
        }

        /// <summary>The last test run failed, and the code was changed after it: whether they pass now is not known.</summary>
        public bool TestsOpen(Files.BackupStore backups) => _testsFailed && backups.ChangedSince(TestRunVersion).Any(IsBuildInput);

        /// <summary>The report of the last test run when it failed on the code as it is now; else null.</summary>
        public CheckReport? TestsFail(Files.BackupStore backups) => LastJob is { IsTest: true } ? Fails(backups) : null;

        /// <summary>The report of the last build or test run when it failed on the code as it is now; else null.</summary>
        public CheckReport? Fails(Files.BackupStore backups) =>
            LastReport is { Outcome: CheckOutcome.Failed, OnlySetupErrors: false, NoTestMatched: false } report && !backups.ChangedSince(_failed).Any(IsBuildInput) ? report : null;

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

        public void Record(CheckJob job, CheckReport report, int version)
        {
            // It says nothing about the code. An 8B model had fixed a bug and seen the tests pass; then it asked for tests of a class that has none, that counted as tests
            // that fail, and it looked for the mistake in its right change until the time was up.
            if (report.NoTestMatched)
            {
                if (LastReport is null) (LastJob, LastReport, LastVersion) = (job, report, version);
                Recorded?.Invoke(job, report);
                return;
            }

            LastJob = job;
            LastReport = report;
            LastVersion = version;
            Verdict = null;
            Recorded?.Invoke(job, report);
            if (report.Outcome == CheckOutcome.Failed) _failed = version;
            if (job.IsTest)
            {
                TestRunVersion = version;
                _testsFailed = report.Outcome == CheckOutcome.Failed && !report.OnlySetupErrors;
            }

            if (!job.IsDefaultTarget) return;
            if (report.Outcome == CheckOutcome.Passed && job.IsTest) _testsPassed = version;
            else if (report.Outcome == CheckOutcome.Passed) _buildPassed = version;
            BuiltVersion = version;
            if (job.IsTest) TestedVersion = version;
        }

        /// <summary>Files whose change can break the build (source, project and resource files; not docs).</summary>
        public static bool IsBuildInput(string path)
        {
            var ext = Path.GetExtension(path);
            if (!BuildInputExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return false;
            if (!ext.Equals(".json", StringComparison.OrdinalIgnoreCase)) return true;

            // The only JSON file the build itself reads (it picks the .NET SDK).
            return Path.GetFileName(path).Equals("global.json", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsProjectFile(string path) => ProjectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }
}
