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

        public static bool IsUnder(string root, string fullPath)
        {
            try
            {
                root = Normalize(root);
                fullPath = Normalize(fullPath);
                return (fullPath.Equals(root, Comparison)
                    || fullPath.StartsWith(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar, Comparison))
                    && IsSafePath(fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        /// <summary>Fail closed on links/reparse points in any existing path component; a not-yet-created leaf is permitted.</summary>
        public static bool IsSafePath(string path)
        {
            try
            {
                var current = Normalize(path);
                var root = Path.GetPathRoot(current) ?? "";
                if (Compat.IsWindows && (root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal))) return false;
                while (!string.IsNullOrEmpty(current))
                {
                    if (!current.Equals(root, Comparison) && Compat.IsWindows)
                    {
                        var name = Path.GetFileName(current);
                        if (name.Contains(":") || name.EndsWith(".") || name.EndsWith(" ")) return false;
                    }
                    try
                    {
                        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    var parent = Path.GetDirectoryName(current);
                    if (parent is null || parent.Equals(current, Comparison)) break;
                    current = parent;
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        public static string ToSlash(string path) => path.Replace('\\', '/');

        public static string Relative(string root, string fullPath) => ToSlash(Compat.GetRelativePath(root, fullPath));
    }
}
