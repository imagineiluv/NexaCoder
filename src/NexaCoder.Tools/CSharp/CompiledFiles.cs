using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Which C# files the projects of a repository compile. A classic project lists its files, and old copies of a class often stay
    /// in a folder that no project lists any more: they look like the code of the program, and an explanation or a change that
    /// starts from them is about something that never runs.
    /// </summary>
    internal sealed class CompiledFiles
    {
        /// <summary>Said after a declaration or a match in such a file.</summary>
        public const string Mark = "not compiled: in no project";

        // By project file, so that a search does not read all projects again. Null: it takes the files of its folder by itself.
        static readonly ConcurrentDictionary<string, (DateTime WriteTime, long Length, HashSet<string>? Files)> Listed = new(PathUtil.Comparer);

        readonly string _root;
        readonly HashSet<string> _files = new(PathUtil.Comparer);
        readonly List<string> _folders = new();
        bool _known;

        CompiledFiles(string root) => _root = root;

        public static CompiledFiles Of(ToolContext context) => Of(context.Root, context.Walker.EnumerateFiles(context.Root));

        /// <param name="all">The files of the repository, of all kinds.</param>
        public static CompiledFiles Of(string root, IEnumerable<string> all)
        {
            var found = new CompiledFiles(PathUtil.Normalize(root));
            bool unread = false;
            foreach (var file in all)
            {
                // The files of a shared project are compiled by those that import it.
                if (file.EndsWith(".projitems", StringComparison.OrdinalIgnoreCase)) found._folders.Add(Path.GetDirectoryName(file)!);
                else if (file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) unread |= !found.Add(file);
            }

            found._known = !unread && found._files.Count > 0;
            return found;
        }

        bool Add(string project)
        {
            try
            {
                var info = new FileInfo(project);
                if (!Listed.TryGetValue(project, out var listed) || listed.WriteTime != info.LastWriteTimeUtc || listed.Length != info.Length)
                {
                    var read = ProjectReader.Read(project, _root);
                    if (read.SourceFiles.Count == 0 && read.Problems.Any(p => p.StartsWith("could not read", StringComparison.Ordinal))) return false;
                    bool byFolder = read.SdkStyle || File.ReadAllText(project).Contains("*.cs");
                    Listed[project] = listed = (info.LastWriteTimeUtc, info.Length, byFolder ? null : new HashSet<string>(read.SourceFiles, PathUtil.Comparer));
                }

                if (listed.Files is null) _folders.Add(Path.GetDirectoryName(project)!);
                else _files.UnionWith(listed.Files);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }

        /// <summary>A C# file of the repository that no project compiles. False where that is not certain: without projects, or for a web site.</summary>
        public bool IsLeftOut(string file) => _known && SyntaxChecker.IsCSharp(file) && PathUtil.IsBelow(_root, file) && !_files.Contains(file) &&
            !_folders.Any(f => PathUtil.IsBelow(f, file)) && !OfWebSite(file);

        /// <summary>The server compiles these when a page is asked for; no project lists them.</summary>
        static bool OfWebSite(string file)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            return new[] { ".aspx", ".ascx", ".asmx", ".ashx", ".svc", ".master", ".asax" }.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)) ||
                PathUtil.ToSlash(file).IndexOf("/App_Code/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>"src/Shop/Old/ (12 files), src/Shop/Backup.cs": the folders with nothing but such files, the biggest first.</summary>
        public string Describe(IEnumerable<string> leftOut, Func<string, string> display, int max = 2)
        {
            var used = new HashSet<string>(PathUtil.Comparer);
            foreach (var file in _files)
            {
                for (var dir = Path.GetDirectoryName(file); dir is not null && used.Add(dir); dir = Path.GetDirectoryName(dir)) { }
            }

            var places = leftOut.GroupBy(f =>
            {
                var dir = Path.GetDirectoryName(f)!;
                if (used.Contains(dir) || !PathUtil.IsBelow(_root, dir)) return f;
                while (Path.GetDirectoryName(dir) is { } up && PathUtil.IsBelow(_root, up) && !used.Contains(up)) dir = up;
                return dir;
            }, PathUtil.Comparer).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
            return string.Join(", ", places.Take(max).Select(g => g.Count() == 1 && g.Key.Equals(g.First(), PathUtil.Comparison) ? display(g.Key) : $"{display(g.Key).TrimEnd('/')}/ ({g.Count()} file{(g.Count() == 1 ? "" : "s")})")) +
                (places.Count > max ? $" and {places.Skip(max).Sum(g => g.Count())} more" : "");
        }
    }
}
