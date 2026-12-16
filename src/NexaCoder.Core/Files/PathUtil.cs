using System;
using System.IO;

namespace NexaCoder.Core.Files
{
    public static class PathUtil
    {
        public static readonly StringComparison Comparison =
            Compat.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public static readonly StringComparer Comparer =
            Compat.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        /// <summary>Full path without a trailing separator (except for a drive or filesystem root).</summary>
        public static string Normalize(string path)
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? "";
            if (full.Length > root.Length) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }

        public static bool IsUnder(string root, string fullPath) =>
            fullPath.Equals(root, Comparison)
            || fullPath.StartsWith(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar, Comparison);

        public static string ToSlash(string path) => path.Replace('\\', '/');

        public static string Relative(string root, string fullPath) => ToSlash(Compat.GetRelativePath(root, fullPath));
    }
}
