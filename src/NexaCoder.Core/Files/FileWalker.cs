using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Files
{
    /// <summary>Rules of one .gitignore file, matched against paths relative to its directory.</summary>
    public sealed class IgnoreRules
    {
        readonly List<(Regex Regex, bool Negate, bool DirectoryOnly)> _rules = new();

        IgnoreRules(string baseDirectory) => BaseDirectory = baseDirectory;

        public string BaseDirectory { get; }

        public int Count => _rules.Count;

        public static IgnoreRules Parse(string baseDirectory, IEnumerable<string> lines)
        {
            var rules = new IgnoreRules(baseDirectory);
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                if (line.Length == 0 || line[0] == '#') continue;

                bool negate = line[0] == '!';
                if (negate) line = line.Substring(1);
                if (line.StartsWith("\\#", StringComparison.Ordinal) || line.StartsWith("\\!", StringComparison.Ordinal)) line = line.Substring(1);

                bool directoryOnly = line.EndsWith('/');
                line = line.TrimEnd('/');
                if (line.Length == 0) continue;

                bool anchored = line.Contains('/');
                line = line.TrimStart('/');
                var body = Glob.Translate(line);
                var pattern = anchored ? "^" + body + "$" : "^(?:.*/)?" + body + "$";
                rules._rules.Add((new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), negate, directoryOnly));
            }

            return rules;
        }

        /// <summary>null: no rule matched. true: ignored. false: explicitly re-included.</summary>
        public bool? Match(string relativePath, bool isDirectory)
        {
            bool? result = null;
            foreach (var (regex, negate, directoryOnly) in _rules)
            {
                if (directoryOnly && !isDirectory) continue;
                if (regex.IsMatch(relativePath)) result = !negate;
            }

            return result;
        }
    }

    /// <summary>Enumerates repository files, honoring nested .gitignore files and skipping build/VCS folders.</summary>
    public sealed class FileWalker
    {
        public static readonly HashSet<string> AlwaysSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".hg", ".svn", ".vs", ".idea", "node_modules", "bin", "obj", ".nexacoder",
        };

        readonly string _root;
        readonly ConcurrentDictionary<string, IgnoreRules?> _rulesCache = new(PathUtil.Comparer);
        readonly ConcurrentDictionary<string, bool> _unreadable = new(PathUtil.Comparer);

        public FileWalker(string root) => _root = PathUtil.Normalize(root);

        public IEnumerable<string> EnumerateFiles(string startDirectory) => Walk(startDirectory, skipped: false);

        /// <summary>
        /// The files <see cref="EnumerateFiles"/> leaves out: those in bin and obj, and those .gitignore excludes. The insides of
        /// tools (.git, .vs, node_modules and so on) are in neither.
        /// </summary>
        public IEnumerable<string> EnumerateSkipped(string startDirectory) => Walk(startDirectory, skipped: true);

        static bool IsBuildOutput(string name) => name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase);

        IEnumerable<string> Walk(string startDirectory, bool skipped)
        {
            var start = PathUtil.Normalize(startDirectory);
            if (!PathUtil.IsSafePath(start)) yield break;
            var stack = new Stack<(string Directory, IgnoreRules[] Rules, bool Skipped)>();
            stack.Push((start, AncestorRules(start), false));

            while (stack.Count > 0)
            {
                var (dir, inherited, inSkipped) = stack.Pop();
                if (!PathUtil.IsSafePath(dir)) continue;
                var own = LoadRules(dir);
                var rules = own is null ? inherited : inherited.Append(own).ToArray();

                string[] subdirectories;
                string[] files;
                try
                {
                    subdirectories = Directory.GetDirectories(dir);
                    files = Directory.GetFiles(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // No rights, or a path that is too long for this program.
                    if (!skipped) _unreadable[dir] = true;
                    continue;
                }

                if (!skipped) _unreadable.TryRemove(dir, out _);
                Array.Sort(subdirectories, StringComparer.Ordinal);
                Array.Sort(files, StringComparer.Ordinal);

                foreach (var file in files)
                {
                    if (PathUtil.IsSafePath(file) && (inSkipped || IsIgnored(rules, file, isDirectory: false)) == skipped) yield return file;
                }

                for (int i = subdirectories.Length - 1; i >= 0; i--)
                {
                    var sub = subdirectories[i];
                    var name = Path.GetFileName(sub);
                    bool leftOut = AlwaysSkippedDirectories.Contains(name);
                    if (leftOut && !(skipped && IsBuildOutput(name))) continue;
                    if (IsReparsePoint(sub)) continue;
                    leftOut = leftOut || inSkipped || IsIgnored(rules, sub, isDirectory: true);
                    if (leftOut && !skipped) continue;
                    stack.Push((sub, rules, leftOut));
                }
            }
        }

        /// <summary>Folders below this one that could not be listed the last time: their files are missing from every search.</summary>
        public IReadOnlyList<string> UnreadableUnder(string directory) => _unreadable.Keys.Where(d => PathUtil.IsUnder(directory, d)).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>True when a file inside the repository is excluded by .gitignore or a skipped folder.</summary>
        public bool IsIgnored(string fullPath)
        {
            var path = PathUtil.Normalize(fullPath);
            if (!PathUtil.IsUnder(_root, path) || path.Equals(_root, PathUtil.Comparison)) return false;
            var relative = PathUtil.Relative(_root, path).Split('/');
            if (relative.Take(relative.Length - 1).Any(AlwaysSkippedDirectories.Contains)) return true;
            var parent = Path.GetDirectoryName(path)!;
            var rules = AncestorRules(parent);
            var own = LoadRules(parent);
            if (own is not null) rules = rules.Append(own).ToArray();
            return IsIgnored(rules, path, Directory.Exists(path));
        }

        IgnoreRules[] AncestorRules(string directory)
        {
            if (!PathUtil.IsUnder(_root, directory) || directory.Equals(_root, PathUtil.Comparison)) return Array.Empty<IgnoreRules>();
            var chain = new List<IgnoreRules>();
            var relative = PathUtil.Relative(_root, directory).Split('/');
            var current = _root;
            for (int i = 0; i < relative.Length; i++)
            {
                var rules = LoadRules(current);
                if (rules is not null) chain.Add(rules);
                current = Path.Combine(current, relative[i]);
            }

            return chain.ToArray();
        }

        IgnoreRules? LoadRules(string directory) => _rulesCache.GetOrAdd(directory, d =>
        {
            var path = Path.Combine(d, ".gitignore");
            if (!PathUtil.IsSafePath(path) || !File.Exists(path)) return null;
            try
            {
                var rules = IgnoreRules.Parse(d, File.ReadAllLines(path));
                return rules.Count == 0 ? null : rules;
            }
            catch (IOException)
            {
                return null;
            }
        });

        static bool IsIgnored(IgnoreRules[] rules, string fullPath, bool isDirectory)
        {
            bool ignored = false;
            foreach (var r in rules)
            {
                var relative = PathUtil.Relative(r.BaseDirectory, fullPath);
                if (r.Match(relative, isDirectory) is bool m) ignored = m;
            }

            return ignored;
        }

        static bool IsReparsePoint(string directory)
        {
            try
            {
                return new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint);
            }
            catch (IOException)
            {
                return true;
            }
        }
    }
}
