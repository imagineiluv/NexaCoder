using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Build;
using NexaCoder.Core.Text;

namespace NexaCoder.Core.Files
{
    /// <summary>A file that differs between a copy and its repository; <paramref name="Path"/> is relative, with '/'.</summary>
    public sealed record CopyChange(string Path, bool Added, bool Deleted, int LinesAdded, int LinesRemoved, string Diff);

    /// <summary>What was changed in a copy.</summary>
    /// <param name="Conflicts">Changed in the copy, and since the copy was made in the repository too.</param>
    /// <param name="LeftOut">Changed by a command or a build in the copy, and no source: not part of the work.</param>
    public sealed record CopyChanges(IReadOnlyList<CopyChange> Files, IReadOnlyList<string> Conflicts, IReadOnlyList<string> LeftOut)
    {
        public int Lines => Files.Sum(f => f.LinesAdded + f.LinesRemoved);
    }

    /// <summary>
    /// A copy of a repository in another folder, to work in without touching the original: the files as they are now, with those
    /// git ignores (packages) and those not committed yet, so it builds as the original does. Disposing deletes it.
    /// </summary>
    public sealed class RepositoryCopy : IDisposable
    {
        // obj holds absolute paths into the original: a build in the copy could delete the original's outputs through them.
        static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { ".git", ".hg", ".svn", ".vs", ".idea", "TestResults" };

        /// <summary>Of .nexacoder: what a request may refer to.</summary>
        static readonly string[] KeptState = { "memory.md", "pasted" };

        readonly string _original;
        readonly Dictionary<string, (long Length, DateTime Time)> _files = new(PathUtil.Comparer);

        RepositoryCopy(string original, string root)
        {
            _original = original;
            Root = root;
        }

        public string Root { get; }

        /// <summary>Copies <paramref name="original"/> to the new folder <paramref name="target"/>. A failure leaves nothing behind.</summary>
        public static RepositoryCopy Create(string original, string target, CancellationToken cancellationToken)
        {
            var copy = new RepositoryCopy(PathUtil.Normalize(original), PathUtil.Normalize(target));
            try
            {
                Directory.CreateDirectory(copy.Root);
                foreach (var file in Files(copy._original))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = Compat.GetRelativePath(copy._original, file.FullName);
                    var to = Path.Combine(copy.Root, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    var seen = (file.Length, file.LastWriteTimeUtc);
                    File.Copy(file.FullName, to); // keeps the time of the last change
                    if (file.IsReadOnly) File.SetAttributes(to, FileAttributes.Normal);
                    copy._files[relative] = seen;
                }

                return copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        /// <summary>The bytes a copy takes; stops counting above <paramref name="limit"/>.</summary>
        public static long Measure(string original, long limit, CancellationToken cancellationToken)
        {
            long size = 0;
            foreach (var file in Files(PathUtil.Normalize(original)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                size += file.Length;
                if (size > limit) break;
            }

            return size;
        }

        static IEnumerable<FileInfo> Files(string root)
        {
            var folders = new Stack<DirectoryInfo>();
            folders.Push(new DirectoryInfo(root));
            while (folders.Count > 0)
            {
                var folder = folders.Pop();
                var files = folder.GetFiles();
                foreach (var file in files)
                {
                    if (!Skipped.Contains(file.Name)) yield return file; // .git is a file in a worktree
                }

                bool project = files.Any(f => VerificationState.IsProjectFile(f.Name));
                foreach (var sub in folder.GetDirectories())
                {
                    // A link leads out of the copy, or back into it.
                    if (Skipped.Contains(sub.Name) || sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    if (project && sub.Name.Equals("obj", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!sub.Name.Equals(StateDirectory.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        folders.Push(sub);
                        continue;
                    }

                    foreach (var kept in KeptState)
                    {
                        var path = Path.Combine(sub.FullName, kept);
                        if (File.Exists(path)) yield return new FileInfo(path);
                        else if (Directory.Exists(path)) folders.Push(new DirectoryInfo(path));
                    }
                }
            }
        }

        /// <summary>The text with the copy's folder where it names the original's, also as a path in JSON.</summary>
        public string Rebase(string text) => Replace(text, _original, Root);

        /// <summary>The other way round: what the agent in the copy wrote, for the original.</summary>
        public string RebaseBack(string text) => Replace(text, Root, _original);

        static string Replace(string text, string from, string to)
        {
            foreach (var form in new Func<string, string>[] { p => p.Replace("\\", "\\\\"), p => p, PathUtil.ToSlash })
            {
                // "C:\repo", not "C:\repo2" and "C:\repo.old".
                text = Regex.Replace(text, Regex.Escape(form(from)) + @"(?![\p{L}\p{N}_\-]|\.[\p{L}\p{N}])", form(to).Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }

            return text;
        }

        /// <summary>
        /// What is different from the original. Of the files the agent did not write itself (<paramref name="written"/>, full paths)
        /// only source and project files count: builds and tests leave others behind.
        /// </summary>
        public CopyChanges Changes(IEnumerable<string> written)
        {
            var own = new HashSet<string>(written.Where(p => PathUtil.IsUnder(Root, p)).Select(p => Compat.GetRelativePath(Root, p)), PathUtil.Comparer);
            var walker = new FileWalker(Root);
            var paths = new SortedSet<string>(own, StringComparer.OrdinalIgnoreCase);
            paths.UnionWith(walker.EnumerateFiles(Root).Select(f => Compat.GetRelativePath(Root, f)));
            paths.UnionWith(_files.Keys.Where(f => !File.Exists(Path.Combine(Root, f)) && !walker.IsIgnored(Path.Combine(Root, f))));

            var changed = new List<CopyChange>();
            var conflicts = new List<string>();
            var leftOut = new List<string>();
            foreach (var path in paths)
            {
                if (path.StartsWith(StateDirectory.Name + Path.DirectorySeparatorChar, PathUtil.Comparison)) continue;
                var here = new FileInfo(Path.Combine(Root, path));
                var there = new FileInfo(Path.Combine(_original, path));
                bool known = _files.TryGetValue(path, out var before);
                if (known ? here.Exists && here.Length == before.Length && here.LastWriteTimeUtc == before.Time : !here.Exists) continue;

                var display = PathUtil.ToSlash(path);
                if (!own.Contains(path) && (!VerificationState.IsBuildInput(path) || (!known && InPackages(display))))
                {
                    leftOut.Add(display);
                    continue;
                }

                bool asBefore = known ? there.Exists && there.Length == before.Length && there.LastWriteTimeUtc == before.Time : !there.Exists;
                if (here.Exists == there.Exists && (!here.Exists || SameContent(here, there))) continue; // written, but not changed
                if (asBefore) changed.Add(Compare(display, there, here));
                else conflicts.Add(display);
            }

            return new CopyChanges(changed, conflicts, leftOut);
        }

        /// <summary>Restored by the build.</summary>
        static bool InPackages(string display) => display.StartsWith("packages/", StringComparison.OrdinalIgnoreCase) || display.IndexOf("/packages/", StringComparison.OrdinalIgnoreCase) >= 0;

        static bool SameContent(FileInfo a, FileInfo b) => a.Length == b.Length && BackupStore.Hash(a.FullName) == BackupStore.Hash(b.FullName);

        static CopyChange Compare(string display, FileInfo before, FileInfo after)
        {
            var old = before.Exists ? File.ReadAllBytes(before.FullName) : Array.Empty<byte>();
            var now = after.Exists ? File.ReadAllBytes(after.FullName) : Array.Empty<byte>();
            if (TextFile.LooksBinary(old) || TextFile.LooksBinary(now)) return new CopyChange(display, !before.Exists, !after.Exists, 1, 1, $"(binary file {display})\n");
            var diff = LineDiff.Unified(TextFile.Decode(old).Text, TextFile.Decode(now).Text, display, context: 3, maxLines: 400);
            return new CopyChange(display, !before.Exists, !after.Exists, diff.Added, diff.Removed, diff.Text);
        }

        public void Dispose()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(200); // a build process may still hold a file; the folder is in the temp directory anyway
                }
            }
        }
    }
}
