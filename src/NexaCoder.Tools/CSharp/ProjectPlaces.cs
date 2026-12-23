using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The projects and folders a text can name, and which folder is meant. "ShopB" is the outermost folder of that name with a
    /// project in it, not only the one of ShopB.csproj: a solution keeps its classes in ShopB.Core and ShopB.Web as well.
    /// </summary>
    internal sealed class ProjectPlaces
    {
        // "두 프로젝트", "the two C# solutions" - not "두 문자열" or "two strings".
        static readonly Regex Two = new(
            @"(?<![가-힣])두\s*(?:개의?\s*)?(?:(?:c\s*#|닷넷|\.net)\s*)?(?:프로젝트|솔루션|폴더|버전|프로그램|저장소|앱|쪽)|(?<![가-힣])둘(?:을|이|의|은|\s|$)|양쪽|" +
            @"\b(?:both|two)\s+(?:\S+\s+){0,2}(?:projects?|solutions?|folders?|versions?|programs?|apps?|repositor(?:y|ies)|codebases?)\b|\b(?:both of them|the two)\s*(?:[.?!]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly Dictionary<string, string> _projects = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string?> _folders = new(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _projectFolders;
        readonly IReadOnlyList<string> _outside;
        readonly List<string> _files;
        readonly string _root;

        /// <param name="files">The files of the opened folder and of <paramref name="outside"/>.</param>
        public ProjectPlaces(string root, IReadOnlyList<string> outside, List<string> files)
        {
            _root = root;
            _outside = outside;
            _files = files;
            var projects = files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
            _projectFolders = projects.Select(p => Path.GetDirectoryName(p)!).Distinct(PathUtil.Comparer).ToList();

            foreach (var folder in outside.Append(root)) Add(Path.GetFileName(folder), folder);
            foreach (var folder in _projectFolders.SelectMany(Upwards).Distinct(PathUtil.Comparer).OrderBy(f => f.Length)) Add(Path.GetFileName(folder), folder);
            foreach (var p in projects) Add(Path.GetFileNameWithoutExtension(p), Path.GetDirectoryName(p)!);
            foreach (var folder in files.Select(f => Path.GetDirectoryName(f)!).Distinct(PathUtil.Comparer))
            {
                var name = Path.GetFileName(folder);
                _folders[name] = _folders.ContainsKey(name) ? null : folder; // two of that name: not known which is meant
            }
        }

        void Add(string name, string folder)
        {
            if (name.Length > 0 && !_projects.ContainsKey(name)) _projects[name] = folder;
        }

        /// <summary>A folder and those around it, up to the opened folder (or the one outside) and without it.</summary>
        IEnumerable<string> Upwards(string folder)
        {
            var top = _outside.FirstOrDefault(o => PathUtil.IsUnder(o, folder)) ?? _root;
            for (var f = folder; f is not null && f.Length > top.Length && PathUtil.IsUnder(top, f); f = Path.GetDirectoryName(f)) yield return f;
        }

        public string? Find(string place)
        {
            if (_projects.TryGetValue(place, out var project)) return project;
            if (_folders.TryGetValue(place, out var folder)) return folder;
            if (place.IndexOfAny(new[] { '/', '\\' }) < 0 || place.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
            try
            {
                var full = PathUtil.Normalize(Path.Combine(_root, place));
                return _files.Any(f => PathUtil.IsUnder(full, f)) ? full : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return null;
            }
        }

        /// <summary>The project folders a text names; "Shop.Web" does not name "Shop" as well.</summary>
        public List<string> NamedIn(string text)
        {
            var found = new List<string>();
            foreach (var pair in _projects.OrderByDescending(p => p.Key.Length))
            {
                bool named = false;
                text = Regex.Replace(text, @"(?<![A-Za-z0-9_])" + Regex.Escape(pair.Key) + @"(?![A-Za-z0-9_]|\.[A-Za-z0-9_])", m =>
                {
                    named = true;
                    return new string(' ', m.Length);
                }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (named && !found.Contains(pair.Value, PathUtil.Comparer)) found.Add(pair.Value);
            }

            return found;
        }

        /// <summary>
        /// The two projects a request compares, or null when it is not clear which. With one outside the opened folder the other
        /// is the opened folder as a whole: a part of one against all of the other would find much that is not missing.
        /// </summary>
        /// <param name="outside">The folders outside the opened one that this request names.</param>
        /// <param name="added">The folders the user opened too. They are there for every request, so one is meant only when this one says so.</param>
        public (string A, string B)? Pair(string request, IReadOnlyList<string> outside, IReadOnlyList<string> added)
        {
            if (outside.Count == 1) return (_root, outside[0]);
            if (outside.Count == 2) return (outside[0], outside[1]);
            if (outside.Count > 2) return null;

            var there = NamedIn(request).Where(f => added.Any(a => PathUtil.IsUnder(a, f))).ToList();
            if (there.Count == 1) return (_root, there[0]);
            if (there.Count == 2) return Position(request, there[0]) <= Position(request, there[1]) ? (there[0], there[1]) : (there[1], there[0]);
            if (there.Count > 2) return null;
            if (added.Count == 1 && Two.IsMatch(request) && NamedIn(request).All(f => f.Equals(_root, PathUtil.Comparison))) return (_root, added[0]);

            var named = NamedIn(request).Where(f => PathUtil.IsUnder(_root, f) && !f.Equals(_root, PathUtil.Comparison)).ToList();
            if (named.Count == 0 && Two.IsMatch(request)) named = _projectFolders.Select(f => Upwards(f).LastOrDefault()).Where(f => f is not null).Select(f => f!).Distinct(PathUtil.Comparer).ToList();
            named.RemoveAll(f => named.Any(o => o.Length > f.Length && PathUtil.IsUnder(f, o))); // "src" of "src/ShopA"
            if (named.Count > 2) named.RemoveAll(f => Path.GetFileName(f).IndexOf("test", StringComparison.OrdinalIgnoreCase) >= 0);
            if (named.Count != 2) return null;
            named.Sort((x, y) => Position(request, x).CompareTo(Position(request, y)));
            return (named[0], named[1]);
        }

        static int Position(string request, string folder) => request.IndexOf(Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase);

        /// <summary>Of two projects that are compared, the one that <paramref name="place"/> is not.</summary>
        public string? Other(string place, string request, string answer)
        {
            if (Find(place) is not { } here) return null;
            foreach (var text in new[] { request, answer })
            {
                var named = NamedIn(text);
                if (named.Count == 1 && !PathUtil.IsUnder(_root, named[0])) named.Add(_root);
                if (named.Count == 2 && named.Contains(here, PathUtil.Comparer)) return named.First(n => !n.Equals(here, PathUtil.Comparison));
            }

            return null;
        }

        public List<string> FilesOf(string folder) => _files.Where(f => PathUtil.IsUnder(folder, f)).ToList();

        /// <summary>The innermost project folder of a file, or the opened folder.</summary>
        public string Of(string file) => _projectFolders.Where(p => PathUtil.IsUnder(p, file)).OrderByDescending(p => p.Length).FirstOrDefault() ?? _root;

        public string NameOf(string folder) => Path.GetFileName(folder);
    }
}
