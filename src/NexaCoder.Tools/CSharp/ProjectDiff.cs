using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What two folders with C# code have in common: the types only one of them has, and the members and code in which a type of
    /// both differs. Comments, layout and namespaces do not count. A list like this is what a model gets wrong when it has to
    /// make it from searches.
    /// </summary>
    public sealed class ProjectDiff
    {
        const int MaxMembers = 12;
        const int MaxOtherFiles = 30;

        /// <summary>Project files are named after their project, so they always differ.</summary>
        static readonly HashSet<string> NotCompared = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".csproj", ".sln", ".slnx", ".user", ".suo" };

        sealed record Member(string Id, string Signature, ulong Code);

        sealed record TypePart(string Key, string Signature, int Line, ulong Code, IReadOnlyList<Member> Members);

        sealed class TypeInfo
        {
            public string Key = "";
            public readonly List<(string File, TypePart Part)> Parts = new();

            public string Place => Parts[0].File + ":" + Parts[0].Part.Line + (Parts.Count > 1 ? $" and {Parts.Count - 1} more" : "");
        }

        sealed record Side(string Folder, int Files, Dictionary<string, TypeInfo> Types, List<string> Others, int TooLarge, List<string> Ignored, int Hidden);

        readonly ToolContext _context;
        readonly ConcurrentDictionary<string, (DateTime WriteTime, long Length, List<TypePart> Types)> _files = new(PathUtil.Comparer);

        public ProjectDiff(ToolContext context) => _context = context;

        /// <param name="name">Only types whose name contains this; null for all.</param>
        /// <param name="maxChars">Long lists are cut to about this; the numbers in the headings are always those of the whole.</param>
        /// <param name="hint">How to see more, for the end of a cut list.</param>
        public string Describe(string a, string b, string? name, int maxChars, string hint, CancellationToken cancellationToken)
        {
            Side left = Read(a, b, cancellationToken), right = Read(b, a, cancellationToken);
            bool Wanted(string key) => name is null || key.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
            var onlyA = left.Types.Values.Where(t => Wanted(t.Key) && !right.Types.ContainsKey(t.Key)).OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToList();
            var onlyB = right.Types.Values.Where(t => Wanted(t.Key) && !left.Types.ContainsKey(t.Key)).OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToList();
            var same = new List<string>();
            var different = new List<string>();
            var names = new List<string>();
            foreach (var x in left.Types.Values.Where(t => Wanted(t.Key) && right.Types.ContainsKey(t.Key)).OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Differences(x, right.Types[x.Key], name is null ? MaxMembers : 100) is { } lines)
                {
                    different.Add(lines);
                    names.Add(x.Key);
                }
                else
                {
                    same.Add(x.Key);
                }
            }

            var sections = new List<(string Title, List<string> Lines, List<string> Names)>
            {
                ($"Types only in A: {onlyA.Count}", onlyA.Select(t => $"- {t.Key}  {t.Place}").ToList(), onlyA.Select(t => t.Key).ToList()),
                ($"Types only in B: {onlyB.Count}", onlyB.Select(t => $"- {t.Key}  {t.Place}").ToList(), onlyB.Select(t => t.Key).ToList()),
                ($"Types in both that differ: {different.Count}", different, names),
                ($"Types in both with the same code: {same.Count}", same.Count == 0 ? same : new List<string> { string.Join(", ", same) }, same),
            };
            if (name is null)
            {
                foreach (var (title, files) in OtherFiles(left, right)) sections.Add(($"{title}: {files.Count}", files.Count == 0 ? files : new List<string> { string.Join(", ", files.Take(MaxOtherFiles)) + (files.Count > MaxOtherFiles ? ", ..." : "") }, files));
            }

            var sb = new StringBuilder();
            sb.Append("A = ").Append(Describe(left)).Append("\nB = ").Append(Describe(right));
            sb.Append("\nThe paths below are inside A or B: put the folder in front to read a file.");
            var room = Share(sections.Select(s => s.Lines.Sum(l => l.Length + 1)).ToList(), Math.Max(500, maxChars - sb.Length));
            for (int i = 0; i < sections.Count; i++)
            {
                var (title, lines, short_) = sections[i];
                if (short_.Count == 0 && i > 3) continue;
                sb.Append("\n\n").Append(title);
                if (lines.Count > 0) sb.Append('\n').Append(Fit(lines, short_, room[i], hint));
            }

            return sb.ToString();
        }

        string Describe(Side side) => $"{_context.Display(side.Folder) switch { "" or "." => PathUtil.ToSlash(side.Folder) + " (the opened folder)", var d => d }}: {side.Files} C# files, {side.Types.Count} types" +
                                      (side.TooLarge > 0 ? $" ({side.TooLarge} files over {ToolHelpers.FormatSize(_context.Limits.MaxFileBytes)} not compared)" : "") +
                                      (side.Hidden > 0 ? $" ({side.Hidden} C# files that may not be read are not compared: a type of them can look missing here)" : "") +
                                      (side.Ignored.Count > 0 ? $" ({side.Ignored.Count} C# files that .gitignore excludes are not compared: {string.Join(", ", side.Ignored.Take(3))}{(side.Ignored.Count > 3 ? ", ..." : "")})" : "");

        /// <summary>The lines, or only the names when the lines do not fit, or as many names as fit.</summary>
        static string Fit(List<string> lines, List<string> names, int room, string hint)
        {
            if (lines.Sum(l => l.Length + 1) <= room) return string.Join("\n", lines);
            var sb = new StringBuilder();
            int shown = 0;
            foreach (var n in names)
            {
                if (sb.Length + n.Length + 2 > room && shown > 0) break;
                sb.Append(shown++ == 0 ? "" : ", ").Append(n);
            }

            return sb + (shown < names.Count ? $", ... and {names.Count - shown} more" : "") + (hint.Length > 0 ? $" ({hint})" : "");
        }

        /// <summary>Gives each part what it needs, and those that need more an equal share of the rest.</summary>
        static int[] Share(List<int> needs, int room)
        {
            var result = new int[needs.Count];
            int left = needs.Count;
            foreach (var i in Enumerable.Range(0, needs.Count).OrderBy(i => needs[i]))
            {
                result[i] = Math.Min(needs[i], room / left--);
                room -= result[i];
            }

            return result;
        }

        /// <summary>How a type of both differs, or null when its code is the same.</summary>
        static string? Differences(TypeInfo a, TypeInfo b, int max)
        {
            if (a.Parts.Select(p => p.Part.Code).OrderBy(c => c).SequenceEqual(b.Parts.Select(p => p.Part.Code).OrderBy(c => c))) return null;
            var sb = new StringBuilder($"- {a.Key}  A: {a.Place}  B: {b.Place}");
            string Head(TypeInfo t) => t.Parts.Select(p => p.Part.Signature).OrderByDescending(s => s.Length).First();
            if (Head(a) != Head(b)) sb.Append($"\n    declared in A as: {Head(a)}\n    declared in B as: {Head(b)}");

            ILookup<string, Member> Members(TypeInfo t) => t.Parts.SelectMany(p => p.Part.Members).ToLookup(m => m.Id);
            ILookup<string, Member> ma = Members(a), mb = Members(b);
            bool listed = false;
            void List(string title, IEnumerable<string> items)
            {
                var all = items.ToList();
                if (all.Count == 0) return;
                listed = true;
                sb.Append("\n    ").Append(title).Append(": ").Append(string.Join("; ", all.Take(max))).Append(all.Count > max ? $"; and {all.Count - max} more" : "");
            }

            List("only in A", ma.Where(m => !mb.Contains(m.Key)).Select(m => m.First().Signature));
            List("only in B", mb.Where(m => !ma.Contains(m.Key)).Select(m => m.First().Signature));
            List("different code", ma.Where(m => mb.Contains(m.Key) && !m.Select(x => x.Code).OrderBy(c => c).SequenceEqual(mb[m.Key].Select(x => x.Code).OrderBy(c => c))).Select(m => m.Key));
            if (!listed && Head(a) == Head(b)) sb.Append("\n    different: attributes, values or the order of members");
            return sb.ToString();
        }

        /// <summary>Settings, resources and other files at the same place in both folders.</summary>
        static IEnumerable<(string Title, List<string> Files)> OtherFiles(Side a, Side b)
        {
            var inB = new HashSet<string>(b.Others, PathUtil.Comparer);
            var inA = new HashSet<string>(a.Others, PathUtil.Comparer);
            yield return ("Other files only in A", a.Others.Where(f => !inB.Contains(f)).ToList());
            yield return ("Other files only in B", b.Others.Where(f => !inA.Contains(f)).ToList());
            yield return ("Other files in both that differ", a.Others.Where(f => inB.Contains(f) && !SameBytes(Path.Combine(a.Folder, f), Path.Combine(b.Folder, f))).ToList());
        }

        static bool SameBytes(string a, string b)
        {
            try
            {
                return new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <param name="other">The other side; a folder inside this one is not compared with itself.</param>
        Side Read(string folder, string other, CancellationToken cancellationToken)
        {
            bool within = PathUtil.IsUnder(other, folder);
            var files = _context.Walker.EnumerateFiles(folder).Take(ToolHelpers.MaxSources)
                .Where(f => !ProjectScanner.IsGenerated(f) && (within || !PathUtil.IsAtOrBelow(other, f))).ToList();
            var sources = files.Where(SyntaxChecker.IsCSharp).ToList();
            int hidden = sources.RemoveAll(f => !ToolHelpers.MayShow(_context, f));
            int tooLarge = 0;
            Parallel.ForEach(sources, new ParallelOptions { CancellationToken = cancellationToken }, file =>
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > _context.Limits.MaxFileBytes)
                    {
                        Interlocked.Increment(ref tooLarge);
                        return;
                    }

                    if (_files.TryGetValue(file, out var known) && known.WriteTime == info.LastWriteTimeUtc && known.Length == info.Length) return;
                    _files[file] = (info.LastWriteTimeUtc, info.Length, Types(TextFile.Read(file).Text));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Interlocked.Increment(ref tooLarge);
                }
            });

            var types = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
            foreach (var file in sources)
            {
                if (!_files.TryGetValue(file, out var data)) continue;
                foreach (var part in data.Types)
                {
                    if (!types.TryGetValue(part.Key, out var type)) types[part.Key] = type = new TypeInfo { Key = part.Key };
                    type.Parts.Add((PathUtil.Relative(folder, file), part));
                }
            }

            var others = files.Where(f => !NotCompared.Contains(Path.GetExtension(f)) && _context.Permissions.Evaluate("read", _context.Display(f)) != Core.Permissions.PermissionEffect.Deny)
                .Select(f => PathUtil.Relative(folder, f)).ToList();
            var ignored = _context.Walker.EnumerateSkipped(folder).Take(ToolHelpers.MaxSkippedFiles).Where(f => SyntaxChecker.IsCSharp(f) && !ProjectScanner.IsGenerated(f) && ToolHelpers.MayShow(_context, f))
                .Select(f => PathUtil.Relative(folder, f)).ToList();
            return new Side(folder, sources.Count, types, others, tooLarge, ignored, hidden);
        }

        static List<TypePart> Types(string text)
        {
            var symbols = CSharpStructure.Collect(CSharpStructure.Parse(text));
            var types = symbols.Where(s => s.IsType && s.Kind != "extension").ToList();
            var fullNames = new HashSet<string>(types.Select(t => t.QualifiedName), StringComparer.Ordinal);
            return types.Select(t =>
            {
                // "Outer.Inner", without the namespace: that is mostly the name of the project.
                var key = t.Name;
                for (var outer = t.Container; fullNames.Contains(outer); outer = outer.Substring(0, Math.Max(0, outer.LastIndexOf('.')))) key = outer.Substring(outer.LastIndexOf('.') + 1) + "." + key;
                var members = symbols.Where(s => !s.IsType && s.Kind != "namespace" && s.Container == t.QualifiedName && s.Node.Ancestors().Contains(t.Node))
                    .Select(s => new Member(Id(s), s.Signature, Code(s.Node))).ToList();
                return new TypePart(key, t.Signature, t.StartLine, Code(t.Node), members);
            }).ToList();
        }

        /// <summary>"Submit(Order order)" of a method, the name of anything else.</summary>
        static string Id(CodeSymbol s)
        {
            if (s.Kind is not ("method" or "ctor" or "operator" or "indexer")) return s.Name;
            var m = Regex.Match(s.Signature, Regex.Escape(s.Name) + @"\s*(?:<[^()]*>)?\s*[(\[].*[)\]]", RegexOptions.CultureInvariant);
            return m.Success ? m.Value : s.Name;
        }

        /// <summary>A number for the code without comments and layout (FNV-1a over its tokens).</summary>
        static ulong Code(SyntaxNode node)
        {
            ulong hash = 14695981039346656037;
            foreach (var token in node.DescendantTokens())
            {
                foreach (var c in token.Text) hash = unchecked((hash ^ c) * 1099511628211);
                hash = unchecked((hash ^ ' ') * 1099511628211);
            }

            return hash;
        }
    }
}
