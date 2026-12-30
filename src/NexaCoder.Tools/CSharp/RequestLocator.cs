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
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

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
        const int MaxWithLimits = 2;

        const string Header = CodingAgent.NamesFound + " (places only; read the code before you change it):";

        static readonly Regex FileName = new(@"(?<![A-Za-z0-9_@/\\.\-])(?:[A-Za-z0-9_.\-]+[/\\])*[A-Za-z0-9_.\-]*[A-Za-z0-9_]\.(?<ext>[A-Za-z][A-Za-z0-9]{0,9})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);
        static readonly Regex Identifier = new(@"(?<![A-Za-z0-9_@/\\.\-])(?<tick>\x60)?(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)", RegexOptions.CultureInvariant);

        // "OrderService", "TryGetValue", "_total" - not "Add", which may just start a sentence.
        static readonly Regex Compound = new(@"^_\w|[a-z0-9][A-Z]|^[A-Z]{2,}[a-z]|[A-Za-z0-9]_[A-Za-z]", RegexOptions.CultureInvariant);

        static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            "cs", "csproj", "sln", "xaml", "config", "json", "xml", "resx", "props", "targets", "md", "txt", "sql", "yaml", "yml", "cshtml", "razor", "ps1", "cmd", "bat", "js", "ts", "css", "html",
        };

        internal static bool IsSourceFile(string name) => SourceExtensions.Contains(Path.GetExtension(name).TrimStart('.'));

        readonly ToolContext _context;
        readonly SymbolIndex _index;
        readonly SemanticWorkspace _workspace;
        readonly ProjectDiff _diff;
        string? _lastMap;
        string? _lastComparison;

        public RequestLocator(ToolContext context, SymbolIndex index, SemanticWorkspace? workspace = null)
        {
            _context = context;
            _index = index;
            _workspace = workspace ?? new SemanticWorkspace();
            _diff = new ProjectDiff(context);
        }

        /// <summary>Longer than this and the request goes without the note (the index is then partly filled for the next one).</summary>
        public TimeSpan TimeLimit { get; set; } = HintTime.Seconds(10);

        /// <summary>The calls come from the compiler, whose first use takes a few seconds; the note goes without them after this.</summary>
        public TimeSpan CallsTimeLimit { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>The note for the model, or null when the request names nothing that exists here.</summary>
        public async Task<string?> LocateAsync(string request, CancellationToken cancellationToken)
        {
            var (files, names) = Extract(request);
            int mapChars = _context.Config.Agent.RequestMapChars ?? ModelProfile.For(_context.Config).RequestMapChars;
            if (_context.Permissions.Evaluate("read", ".") != PermissionEffect.Allow) return null;

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            string? outside = null;
            List<string>? semanticInputs = null;
            try
            {
                var note = await Task.Run(() =>
                {
                    var all = new Lazy<List<string>>(() => _context.Walker.EnumerateFiles(_context.Root).Take(50_000).Where(CanRead).ToList());
                    var folders = RequestFolders.Remember(request, _context, () => all.Value, limit.Token);
                    outside = Outside(folders, names, search: false, limit.Token);
                    var compared = Compared(request, folders.Select(f => f.Folder).ToList(), () => all.Value, limit.Token);
                    outside = Join(outside, compared);
                    var inside = files.Count == 0 && names.Count == 0 && mapChars <= 0 ? null : Locate(request, all.Value, files, names, mapChars, limit.Token);
                    outside = Join(Outside(folders, names, search: true, limit.Token), compared);
                    if (outside is null && inside is not null) semanticInputs = all.Value;
                    return Join(outside, inside);
                }, limit.Token).ConfigureAwait(false);
                if (note is not null && semanticInputs is not null)
                    note = Join(note, await CallHintAsync(request, names, semanticInputs, limit.Token, cancellationToken).ConfigureAwait(false));
                return note;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return outside; // known before the search that took too long
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                return outside; // a help only
            }
        }

        bool CanRead(string file) => _context.Permissions.Evaluate("read", _context.Display(file)) == PermissionEffect.Allow;

        /// <summary>Who calls the method that the request names, and which overload. A request to explain code gets more from <see cref="CodeFlow"/>.</summary>
        async Task<string?> CallHintAsync(string request, List<(string Name, bool Sure)> names, List<string> inputs, CancellationToken limit, CancellationToken caller)
        {
            bool enabled = (_context.Config.Agent.SemanticRequestHints ?? "").Trim().ToLowerInvariant() switch
            {
                "on" => true, "off" => false, _ => ModelProfile.For(_context.Config).GuidedHints,
            };
            if (!enabled || (_context.Config.Agent.CodeFlow && RuleClassifier.AsksToExplain(request))) return null;
            var qualified = names.FirstOrDefault(n => n.Sure && n.Name.Contains(".")).Name;
            if (string.IsNullOrEmpty(qualified) || inputs.Count(SyntaxChecker.IsCSharp) > 250 ||
                inputs.Count(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) is 0 or > 8) return null;
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(limit);
            bounded.CancelAfter(CallsTimeLimit);
            try
            {
                _workspace.MaxFileBytes = _context.Limits.MaxFileBytes;
                return await _workspace.UseAsync(_context.Root, _context.Walker, snapshot =>
                {
                    if (snapshot.Projects.Count > 8 || snapshot.Projects.Sum(p => p.SourceFiles.Count) > 500 ||
                        snapshot.Projects.Any(p => p.SourceFiles.Concat(p.ProjectReferences).Concat(new[] { p.Path }).Any(f => !PathUtil.IsUnder(_context.Root, f) || !PathUtil.IsSafePath(f)))) return null;
                    var (targets, _, _) = FindReferencesTool.Resolve(snapshot, _context, qualified, null, null, null);
                    if (targets is null || targets.Count == 0 || targets.Any(t => t is not Microsoft.CodeAnalysis.IMethodSymbol || !t.Locations.Any(l => l.IsInSource))) return null;
                    var search = ReferenceFinder.Find(snapshot, targets, 8);
                    return ReferenceFinder.CompactCallEvidence(search, _context.Display, CanRead, 900);
                }, bounded.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return null; }
        }

        static string? Join(string? first, string? second) => first is null ? second : second is null ? first : first + "\n\n" + second;

        /// <summary>
        /// The two projects a request compares, side by side. What is missing in one of them is counted here, not left to a model
        /// that has seen the results of a few searches.
        /// </summary>
        string? Compared(string request, List<string> outside, Func<List<string>> files, CancellationToken cancellationToken)
        {
            if (!RuleClassifier.IsComparison(request) || !outside.All(f => RequestFolders.MayRead(_context, f))) return null;
            var added = Opened();
            var all = added.Count == 0 ? files() : files().Concat(added.SelectMany(f => _context.Walker.EnumerateFiles(f).Take(20_000))).ToList();
            if (new ProjectPlaces(_context.Root, outside.Concat(added).Distinct(PathUtil.Comparer).ToList(), all).Pair(request, outside, added) is not { } pair) return null;
            bool small = ModelProfile.For(_context.Config) == ModelProfile.Small;
            var text = _diff.Describe(pair.A, pair.B, null, small ? MaxComparisonCharsSmall : MaxComparisonChars, small ? "" : "compare_projects shows the rest", cancellationToken);
            if (text == _lastComparison) return null; // it is in the conversation already
            _lastComparison = text;
            _context.Stats.Count(AgentStats.RequestCompared);
            return "The two projects of the request, compared by NexaCoder from their code (without namespaces, comments and layout). " +
                   "What is missing or different is in this list: do not guess it. Read both versions of a type before you explain how it differs.\n" + text;
        }

        /// <summary>The folders the user opened besides this one.</summary>
        List<string> Opened() => _context.Others.Added.Where(f => Directory.Exists(f) && RequestFolders.MayRead(_context, f)).ToList();

        const int MaxComparisonChars = 8000;
        const int MaxComparisonCharsSmall = 4000;

        /// <summary>
        /// The folders of the request that are not in the opened one, and what the request names in them. Without being told, a
        /// model searches the opened folder, finds nothing and says that the class does not exist.
        /// </summary>
        string? Outside(List<(string Folder, bool ByName)> folders, List<(string Name, bool Sure)> names, bool search, CancellationToken cancellationToken)
        {
            search = search && names.Count > 0;
            var lines = new List<string>();
            void AddNamesIn(string folder)
            {
                var sources = _context.Walker.EnumerateFiles(folder).Where(f => SyntaxChecker.IsCSharp(f) && CanRead(f)).Take(20_000).ToList();
                _index.Refresh(sources, _context.Limits.MaxFileBytes, cancellationToken);
                AddNames(lines, "  - ", sources, names, null, cancellationToken);
            }

            foreach (var (folder, byName) in folders)
            {
                lines.Add($"- {PathUtil.ToSlash(folder)}" + (byName ? " (a project next to the opened folder)" : ""));
                if (search && RequestFolders.MayRead(_context, folder)) AddNamesIn(folder);
            }

            // The system prompt names these for every request; here only when they have something of this one.
            foreach (var folder in search ? Opened().Where(o => !folders.Any(f => PathUtil.IsUnder(o, f.Folder) || PathUtil.IsUnder(f.Folder, o))) : Enumerable.Empty<string>())
            {
                int before = lines.Count;
                lines.Add($"- {PathUtil.ToSlash(folder)} (opened by the user too)");
                AddNamesIn(folder);
                if (lines.Count == before + 1) lines.RemoveAt(before);
            }

            return lines.Count == 0
                ? null
                : $"Folders of the request that are outside the opened folder {PathUtil.ToSlash(_context.Root)}. To search there, " +
                  "give find_symbol, grep, glob, outline and read the full path. Do not say that something is missing before you searched there.\n" +
                  Cut(lines);
        }

        static string Cut(IEnumerable<string> lines)
        {
            var sb = new StringBuilder();
            int used = 0;
            foreach (var line in lines)
            {
                used += TokenEstimator.Estimate(line) + 1;
                if (used > MaxTokens)
                {
                    sb.Append("\n- ... and more; find_symbol lists them");
                    break;
                }

                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
            }

            return sb.ToString();
        }

        void AddNames(List<string> lines, string indent, List<string> sources, List<(string Name, bool Sure)> names, HashSet<string>? named, CancellationToken cancellationToken, CompiledFiles? compiled = null)
        {
            foreach (var (name, sure) in names)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A plain word counts only when it is exactly the name of a type.
                var hits = _index.Search(sources, name, sure ? null : "type", 50).Where(h => h.Score >= (sure ? 90 : 100)).ToList();
                if (hits.Any(h => h.Entry.IsType)) hits.RemoveAll(h => !h.Entry.IsType); // the class, not its constructors
                if (compiled is not null) hits = hits.OrderBy(h => compiled.IsLeftOut(h.File)).ToList();
                foreach (var h in hits.Take(MaxPerName))
                {
                    var e = h.Entry;
                    named?.Add(h.File);
                    var signature = e.Signature.Length > 160 ? e.Signature.Substring(0, 160) + "..." : e.Signature;
                    lines.Add($"{indent}{_context.Display(h.File)}:{e.Line}-{e.EndLine}  {signature}" + (e.Container.Length > 0 && !e.IsType ? $"   (in {e.Container})" : "") +
                        (compiled?.IsLeftOut(h.File) == true ? $"   ({CompiledFiles.Mark})" : ""));
                }

                if (hits.Count > MaxPerName) lines.Add($"{indent}... and {hits.Count - MaxPerName} more named {name}; find_symbol lists them");
            }
        }

        string? Locate(string request, List<string> all, List<string> files, List<(string Name, bool Sure)> names, int mapChars, CancellationToken cancellationToken)
        {
            var named = new HashSet<string>(PathUtil.Comparer);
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
            var compiled = sources.Count == 0 ? null : CompiledFiles.Of(_context.Root, all);
            if (names.Count > 0 || mapChars > 0) _index.Refresh(sources, _context.Limits.MaxFileBytes, cancellationToken);
            if (names.Count > 0) AddNames(lines, "- ", sources, names, named, cancellationToken, compiled);
            lines.AddRange(TestPlaces.Lines(_index, sources, request, names, _context.Display));

            var map = RequestMap.Build(_index, sources.Where(f => !ProjectScanner.IsGenerated(f) && (named.Contains(f) || compiled?.IsLeftOut(f) != true)).ToList(), request, named, _context.Tracker.HasRead, _context.Display, mapChars, cancellationToken);
            if (map == _lastMap) map = null; // it is in the conversation already
            else _lastMap = map ?? _lastMap;
            if (map is not null) _context.Stats.Count(AgentStats.RequestMap);
            if (lines.Count == 0) return map;
            var limits = CodeLimits.AreAsked(request) ? CodeLimits.Named(_index, sources, request, _context).Take(MaxWithLimits).Select(n => CodeLimits.Describe(n.Type, _context.Display(n.File), n.Limits)).ToList() : new List<string>();
            var sb = new StringBuilder(Header);
            int used = TokenEstimator.Estimate(Header);
            foreach (var line in lines.Distinct(StringComparer.Ordinal))
            {
                used += TokenEstimator.Estimate(line) + 1;
                if (used > MaxTokens)
                {
                    sb.Append("\n- ... and more; find_symbol lists them");
                    break;
                }

                sb.Append('\n').Append(line);
            }

            if (map is not null) sb.Append("\n\n").Append(map);
            foreach (var text in limits) sb.Append("\n\n").Append(text);
            return sb.ToString();
        }

        /// <summary>
        /// True when everything the request names was read or told before in this conversation, also when it names nothing ("그럼 최대는?"):
        /// it goes on from there. What only the user wrote does not count.
        /// </summary>
        internal static bool IsSpokenOf(string request, IReadOnlyList<ChatMessage> history)
        {
            var (files, names) = Extract(request);
            var first = request.TrimStart();
            var asked = names.Where(n => n.Sure || !first.StartsWith(n.Name + " ", StringComparison.Ordinal)) // "What does ..."
                .Select(n => n.Name.Substring(n.Name.LastIndexOf('.') + 1)).Concat(files.Select(f => Path.GetFileName(f.Replace('\\', '/'))));
            var told = history.Where(m => m.Role != Roles.User || m.Kind != MessageKind.Normal).Select(m => m.Content ?? "").ToList();
            return asked.All(name => told.Any(text => Regex.IsMatch(text, @"(?<![A-Za-z0-9_])" + Regex.Escape(name) + @"(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)));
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
