using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NexaSwarmer.Core
{
    // Resolve actual standalone checkout directories, not strings from configuration.
    // Linked worktrees, remote paths, reparse points and unverifiable identities
    // may still execute alone, but cannot be admitted alongside another job.
    public static class RepositoryLane
    {
        public static string? TryGetStandaloneKey(string repository)
        {
            try
            {
                var path = Path.GetFullPath(repository);
                var drive = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(drive) || drive!.StartsWith(@"\\", StringComparison.Ordinal) ||
                    new DriveInfo(drive).DriveType != DriveType.Fixed) return null;
                var git = Path.Combine(path, ".git");
                if (!Directory.Exists(git) || File.Exists(Path.Combine(git, "commondir"))) return null;
                for (string? p = git; p != null; p = Path.GetDirectoryName(p))
                    if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return null;
                // VOLUME_NAME_GUID makes drive aliases and DOS short names resolve
                // to the actual volume/path; compare this key for nested roots too.
                using var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                if (handle.IsInvalid) return null;
                var canonical = new StringBuilder(32768);
                uint count = GetFinalPathNameByHandle(handle, canonical, (uint)canonical.Capacity, 1);
                if (count == 0 || count >= canonical.Capacity) return null;
                return canonical.ToString();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is ArgumentException || e is NotSupportedException || e is PlatformNotSupportedException) { return null; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
            IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    }
}

