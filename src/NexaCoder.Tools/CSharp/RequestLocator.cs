using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Looks up the types, members and files a request names and says where they are, so a small model starts at the right
    /// place instead of spending its first steps on searching. Places and signatures only, never code.
    /// </summary>
    public sealed class RequestLocator
    {
        const int MaxTokens = 800;
        const int MaxNames = 12;
        const int MaxPerName = 3;

        const string Header = "Names in the request that follows, found in this repository (places only; read the code before you change it):";

        static readonly Regex FileName = new(@"(?<![A-Za-z0-9_@/\\.\-])(?:[A-Za-z0-9_.\-]+[/\\])*[A-Za-z0-9_.\-]*[A-Za-z0-9_]\.(?<ext>[A-Za-z][A-Za-z0-9]{0,9})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);
        static readonly Regex Identifier = new(@"(?<![A-Za-z0-9_@/\\.\-])(?<tick>\x60)?(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)", RegexOptions.CultureInvariant);

        // "OrderService", "TryGetValue", "_total" - not "Add", which may just start a sentence.
        static readonly Regex Compound = new(@"^_\w|[a-z0-9][A-Z]|^[A-Z]{2,}[a-z]", RegexOptions.CultureInvariant);

        static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            "cs", "csproj", "sln", "xaml", "config", "json", "xml", "resx", "props", "targets", "md", "txt", "sql", "yaml", "yml", "cshtml", "razor", "ps1", "cmd", "bat", "js", "ts", "css", "html",
        };

        readonly ToolContext _context;
        readonly SymbolIndex _index;
        string? _lastMap;

        public RequestLocator(ToolContext context, SymbolIndex index)
        {
            _context = context;
            _index = index;
        }

        /// <summary>Longer than this and the request goes without the note (the index is then partly filled for the next one).</summary>
        public TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The note for the model, or null when the request names nothing that exists here.</summary>
        public async Task<string?> LocateAsync(string request, CancellationToken cancellationToken)
        {
            var (files, names) = Extract(request);
            int mapChars = _context.Config.Agent.RequestMapChars ?? ModelProfile.For(_context.Config).RequestMapChars;
            if (files.Count == 0 && names.Count == 0 && mapChars <= 0) return null;
            if (_context.Permissions.Evaluate("read", ".") != PermissionEffect.Allow) return null;

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await Task.Run(() => Locate(request, files, names, mapChars, limit.Token), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                return null; // a help only
            }
        }

        string? Locate(string request, List<string> files, List<(string Name, bool Sure)> names, int mapChars, CancellationToken cancellationToken)
        {
            var named = new HashSet<string>(PathUtil.Comparer);
            var all = _context.Walker.EnumerateFiles(_context.Root).Take(50_000).ToList();
            var lines = new List<string>();
            foreach (var name in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wanted = "/" + name.Replace('\\', '/').TrimStart('.', '/');
                var found = all.Where(f => ("/" + _context.Display(f)).EndsWith(wanted, StringComparison.OrdinalIgnoreCase)).Take(MaxPerName + 1).ToList();
                foreach (var f in found.Take(MaxPerName)) lines.Add("- " + _context.Display(f));
                named.UnionWith(found.Take(MaxPerName));
                if (found.Count > MaxPerName) lines.Add($"- ... and more files named {name}");
            }

            var sources = all.Where(SyntaxChecker.IsCSharp).ToList();
            if (names.Count > 0 || mapChars > 0) _index.Refresh(sources, _context.Limits.MaxFileBytes, cancellationToken);
            if (names.Count > 0)
            {
                foreach (var (name, sure) in names)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // A plain word counts only when it is exactly the name of a type.
                    var hits = _index.Search(sources, name, sure ? null : "type", 50).Where(h => h.Score >= (sure ? 90 : 100)).ToList();
                    if (hits.Any(h => h.Entry.IsType)) hits.RemoveAll(h => !h.Entry.IsType); // the class, not its constructors
                    foreach (var h in hits.Take(MaxPerName))
                    {
                        var e = h.Entry;
                        named.Add(h.File);
                        var signature = e.Signature.Length > 160 ? e.Signature.Substring(0, 160) + "..." : e.Signature;
                        lines.Add($"- {_context.Display(h.File)}:{e.Line}-{e.EndLine}  {signature}" + (e.Container.Length > 0 && !e.IsType ? $"   (in {e.Container})" : ""));
                    }

                    if (hits.Count > MaxPerName) lines.Add($"- ... and {hits.Count - MaxPerName} more named {name}; find_symbol lists them");
                }
            }

            var map = RequestMap.Build(_index, sources.Where(f => !ProjectScanner.IsGenerated(f)).ToList(), request, named, _context.Tracker.HasRead, _context.Display, mapChars, cancellationToken);
            if (map == _lastMap) map = null; // it is in the conversation already
            else _lastMap = map ?? _lastMap;
            if (map is not null) _context.Stats.Count(AgentStats.RequestMap);
            if (lines.Count == 0) return map;
            var sb = new StringBuilder(Header);
            int used = TokenEstimator.Estimate(Header);
            foreach (var line in lines.Distinct(StringComparer.Ordinal))
            {
                used += TokenEstimator.Estimate(line) + 1;
                if (used > MaxTokens) break;
                sb.Append('\n').Append(line);
            }

            return map is null ? sb.ToString() : sb.Append("\n\n").Append(map).ToString();
        }

        /// <summary>File names, and names that look like C#; "sure" for those that are not just a capitalized word.</summary>
        internal static (List<string> Files, List<(string Name, bool Sure)> Names) Extract(string request)
        {
            var files = new List<string>();
            var rest = FileName.Replace(request, m =>
            {
                if (!SourceExtensions.Contains(m.Groups["ext"].Value)) return m.Value;
                if (!files.Contains(m.Value, StringComparer.OrdinalIgnoreCase)) files.Add(m.Value);
                return " ";
            });

            var names = new List<(string Name, bool Sure)>();
            foreach (Match m in Identifier.Matches(rest))
            {
                var name = m.Groups["name"].Value;
                var last = name.Substring(name.LastIndexOf('.') + 1);
                bool dotted = last.Length < name.Length && char.IsUpper(name[0]) && !name.StartsWith("System.", StringComparison.Ordinal);
                bool sure = dotted || m.Groups["tick"].Success || Compound.IsMatch(name);
                if (last.Length < 3 || (!sure && !char.IsUpper(name[0]))) continue;
                if (!names.Any(n => n.Name == name)) names.Add((name, sure));
            }

            // "OrderService.Submit" says where Submit is; drop what the longer name already covers.
            names.RemoveAll(n => names.Any(o => o.Name.Length > n.Name.Length && o.Name.StartsWith(n.Name + ".", StringComparison.Ordinal)));
            return (files.Take(MaxNames).ToList(), names.OrderByDescending(n => n.Sure).Take(MaxNames).ToList());
        }
    }
}
