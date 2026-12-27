using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The folders outside the opened one that a request is about: written as a path ("C:\work\ShopB"), or the name of a project
    /// that lies next to the opened one ("compare ShopA with ShopB"). Searches do not look there by themselves.
    /// </summary>
    internal static class RequestFolders
    {
        const int MaxFolders = 4;
        const int MaxWords = 40;

        // Where a full path or "..\" starts. Not in the middle of a word, of a relative path or of a URL.
        static readonly Regex PathStart = new(@"(?<![A-Za-z0-9_./\\])(?:[A-Za-z]:[\\/](?![\\/])|(?:\.\.[\\/])+)", RegexOptions.CultureInvariant);
        static readonly Regex Url = new(@"[A-Za-z][A-Za-z0-9+.\-]+://\S+", RegexOptions.CultureInvariant);
        static readonly char[] PathEnd = { '\r', '\n', '"', '\'', '`', '<', '>', '|', '*', '?' };
        static readonly Regex Word = new(@"[A-Za-z0-9_][A-Za-z0-9_.\-]*[A-Za-z0-9_]", RegexOptions.CultureInvariant);

        /// <param name="files">The files of the opened folder, asked for only when a name fits a project next to it: a name that is in there is not meant.</param>
        public static List<(string Folder, bool ByName)> Find(string request, string root, Func<IReadOnlyList<string>> files, CancellationToken cancellationToken)
        {
            var found = new List<(string Folder, bool ByName)>();
            void Add(string folder, bool byName)
            {
                if (!PathUtil.IsUnder(root, folder) && found.Count < MaxFolders && !found.Any(f => f.Folder.Equals(folder, PathUtil.Comparison))) found.Add((folder, byName));
            }

            // The words of a path or URL are not names of projects, whether it exists or not.
            request = Url.Replace(request, m => new string(' ', m.Length));
            var rest = request.ToCharArray();
            foreach (Match m in PathStart.Matches(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                int end = request.IndexOfAny(PathEnd, m.Index);
                var text = request.Substring(m.Index, (end < 0 ? request.Length : end) - m.Index);
                var path = Existing(text, root);
                int length = path?.Length ?? text.TakeWhile(c => !char.IsWhiteSpace(c)).Count();
                for (int i = 0; i < length; i++) rest[m.Index + i] = ' ';
                if (path is null) continue;
                var full = PathUtil.Normalize(Path.Combine(root, path));
                var folder = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
                if (folder is not null && Path.GetPathRoot(folder) != folder) Add(folder, byName: false);
            }

            var parent = Path.GetDirectoryName(root);
            if (parent is null) return found;
            var words = Word.Matches(new string(rest)).Cast<Match>().Select(m => m.Value).Where(w => w.Length > 2).Distinct(PathUtil.Comparer).Take(MaxWords).ToList();
            var beside = new List<(string Word, string Folder)>();
            foreach (var word in words.Where(w => !w.Equals(Path.GetFileName(root), PathUtil.Comparison)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var place in new[] { parent, Path.GetDirectoryName(parent) })
                {
                    if (place is null) continue;
                    var folder = PathUtil.Normalize(Path.Combine(place, word));
                    if (!Directory.Exists(folder) || PathUtil.IsUnder(folder, root) || !HasProject(folder)) continue;
                    beside.Add((word, ActualName(folder)));
                    break;
                }
            }

            if (beside.Count == 0) return found;
            var inside = new HashSet<string>(files().SelectMany(f => PathUtil.Relative(root, f).Split('/')).SelectMany(p => new[] { p, Path.GetFileNameWithoutExtension(p) }), PathUtil.Comparer);
            foreach (var (word, folder) in beside.Where(b => !inside.Contains(b.Word))) Add(folder, byName: true);
            return found;
        }

        /// <summary>Finds them and keeps them for the searches of this session (<see cref="ToolContext.Others"/>).</summary>
        public static List<(string Folder, bool ByName)> Remember(string request, ToolContext context, Func<IReadOnlyList<string>> files, CancellationToken cancellationToken)
        {
            var found = Find(request, context.Root, files, cancellationToken)
                .Where(f => context.Permissions.Evaluate("external_directory", PathUtil.ToSlash(f.Folder)) != PermissionEffect.Deny).ToList();
            context.Others.Set(found.Select(f => f.Folder));
            return found;
        }

        static readonly Regex ProjectPath = new(@"""(?<path>[^""\r\n<>|*?]+\.csproj)""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        const int MaxReferenced = 20;

        /// <summary>
        /// The folders of projects outside the opened folder that its solutions and projects refer to ("..\Common\Common.csproj"),
        /// and those that these refer to: a class of the program can be there.
        /// </summary>
        public static List<string> Referenced(ToolContext context, CancellationToken cancellationToken)
        {
            var found = new List<string>();
            var left = new Queue<string>(context.Walker.EnumerateFiles(context.Root).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".sln" or ".csproj").Take(500));
            var seen = new HashSet<string>(left, PathUtil.Comparer);
            while (left.Count > 0 && found.Count < MaxReferenced)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = left.Dequeue();
                try
                {
                    foreach (Match m in ProjectPath.Matches(File.ReadAllText(file)))
                    {
                        var path = PathUtil.Normalize(Path.Combine(Path.GetDirectoryName(file)!, m.Groups["path"].Value.Replace('/', Path.DirectorySeparatorChar)));
                        if (PathUtil.IsUnder(context.Root, path) || !seen.Add(path) || !File.Exists(path)) continue;
                        var folder = Path.GetDirectoryName(path)!;
                        if (PathUtil.IsUnder(folder, context.Root)) continue; // it is around the opened folder
                        left.Enqueue(path);
                        if (!found.Any(f => PathUtil.IsUnder(f, folder))) found.Add(folder);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // A path with a variable such as $(SolutionDir), or a file that cannot be read.
                }
            }

            return found;
        }

        /// <summary>Whether a folder outside the opened one can be read without asking the user.</summary>
        public static bool MayRead(ToolContext context, string folder) =>
            PathUtil.IsSafePath(folder) && new[] { "external_directory", "read" }.All(action =>
                context.Permissions.CanProceedWithoutPrompt(action, PathUtil.ToSlash(folder))
                || (action == "external_directory" && context.IsHandedOver(folder)
                    && context.Permissions.Evaluate(action, PathUtil.ToSlash(folder)) != PermissionEffect.Deny
                    && !context.Permissions.RequiresExplicitApproval(action, PathUtil.ToSlash(folder))));

        /// <summary>
        /// The longest start of <paramref name="text"/> that is a folder or file. A path has no clear end in a sentence: names can
        /// have spaces, and a Korean particle follows without one ("C:\work\ShopB와 비교"). Never cut inside a word or before a
        /// separator: "C:\work\Shop" is not what "C:\work\ShopBeta" or "C:\work\Shop\Gone" says.
        /// </summary>
        static string? Existing(string text, string root)
        {
            for (int end = Math.Min(text.Length, 250); end > 2; end--)
            {
                if (end < text.Length && (IsWordCharacter(text[end]) || text[end] is '\\' or '/')) continue;
                var path = text.Substring(0, end);
                if (path.EndsWith(" ", StringComparison.Ordinal)) continue;
                try
                {
                    var full = Path.Combine(root, path);
                    if (Directory.Exists(full) || File.Exists(full)) return path;
                }
                catch (ArgumentException)
                {
                    // Not a path.
                }
            }

            return null;
        }

        static bool IsWordCharacter(char c) => c < 128 && (char.IsLetterOrDigit(c) || c is '_' or '-');

        /// <summary>A solution or project in the folder or right below it: "docs" and "tools" next to a repository are not meant.</summary>
        static bool HasProject(string folder)
        {
            try
            {
                return IsProject(folder) || Directory.EnumerateDirectories(folder).Take(100).Any(IsProject);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        static bool IsProject(string folder)
        {
            try
            {
                return Directory.EnumerateFiles(folder, "*.csproj").Any() || Directory.EnumerateFiles(folder, "*.sln").Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>The folder as it is written on the disk, when the request writes "shopb".</summary>
        static string ActualName(string folder) =>
            Directory.EnumerateDirectories(Path.GetDirectoryName(folder)!, Path.GetFileName(folder)).FirstOrDefault() ?? folder;
    }
}
