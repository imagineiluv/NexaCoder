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

        public CheckReport? LastReport { get; private set; }
        public CheckJob? LastJob { get; private set; }

        public void Record(CheckJob job, CheckReport report, int version)
        {
            LastJob = job;
            LastReport = report;
            if (!job.IsDefaultTarget) return;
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
