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
                        if (IsUnsafeName(Path.GetFileName(current))) return false;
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

        /// <summary>
        /// Whether a path lies below a folder, going by the text alone: for files that a walk of the folder listed, which has
        /// already looked for links. <see cref="IsUnder"/> looks at the disk, for every folder of the path, each time.
        /// </summary>
        public static bool IsBelow(string directory, string fullPath) =>
            directory.Length > 0 && fullPath.Length > directory.Length && fullPath.StartsWith(directory, Comparison)
            && (IsSeparator(directory[directory.Length - 1]) || IsSeparator(fullPath[directory.Length]));

        /// <summary><see cref="IsBelow"/>, or the folder itself.</summary>
        public static bool IsAtOrBelow(string directory, string fullPath) => IsBelow(directory, fullPath) || directory.Equals(fullPath, Comparison);

        /// <summary><see cref="Relative"/> for a path that a walk of <paramref name="directory"/> listed: the text after the folder, with '/' separators.</summary>
        public static string Below(string directory, string fullPath) =>
            IsBelow(directory, fullPath)
                ? ToSlash(fullPath.Substring(directory.Length + (IsSeparator(directory[directory.Length - 1]) ? 0 : 1)))
                : Relative(directory, fullPath);

        static bool IsSeparator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

        /// <summary>A name that Windows reads as something else: a stream ("a.cs:x"), or one whose last dot or space it drops.</summary>
        internal static bool IsUnsafeName(string name) =>
            Compat.IsWindows && name.Length > 0 && (name.IndexOf(':') >= 0 || name[name.Length - 1] is '.' or ' ');
    }
}
