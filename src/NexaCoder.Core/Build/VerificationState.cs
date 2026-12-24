using System;
using System.IO;
using System.Linq;

namespace NexaCoder.Core.Build
{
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

        public CheckReport? LastReport { get; private set; }
        public CheckJob? LastJob { get; private set; }

        int _buildPassed = -1;
        int _testsPassed = -1;
        int _failed = -1;

        /// <summary>
        /// "test" or "build": what passed on the code as it is now. Null when nothing did, or when a check failed on this code.
        /// </summary>
        public string? Verified(Files.BackupStore backups)
        {
            bool Current(int version) => version >= 0 && !backups.ChangedSince(version).Any(IsBuildInput);
            return Current(_failed) ? null : Current(_testsPassed) ? "test" : Current(_buildPassed) ? "build" : null;
        }

        /// <summary>The report of the last test run when it failed on the code as it is now; else null.</summary>
        public CheckReport? TestsFail(Files.BackupStore backups) =>
            LastJob is { IsTest: true } && LastReport is { Outcome: CheckOutcome.Failed, OnlySetupErrors: false } report && !backups.ChangedSince(_failed).Any(IsBuildInput) ? report : null;

        internal event Action<CheckJob, CheckReport>? Recorded;

        public void Record(CheckJob job, CheckReport report, int version)
        {
            LastJob = job;
            LastReport = report;
            Recorded?.Invoke(job, report);
            if (report.Outcome == CheckOutcome.Failed) _failed = version;
            if (job.IsTest) TestRunVersion = version;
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
