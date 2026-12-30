using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What an explanation of code gets wrong without a look at its meaning: a name that is nowhere in the code but much like one
    /// that is, and a method nothing calls, told as if it ran. For a question about a whole program also what holds it together and the
    /// answer leaves out. The user reads it below the answer; the model is not asked again.
    /// </summary>
    public sealed class AnswerNames
    {
        const int MaxShown = 5;
        const int MaxSources = 20_000;
        static readonly Regex Quoted = new(@"`(?<n>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)(?:\([^`]*\))?`", RegexOptions.CultureInvariant);
        static readonly Regex Torn = new(@"`(?<n>[A-Za-z_][A-Za-z0-9_]*(?: [A-Za-z0-9_]+){1,2})`", RegexOptions.CultureInvariant);
        static readonly Regex Hump = new(@"[A-Z]+(?![a-z])|[A-Z][a-z0-9]*|[a-z0-9]+", RegexOptions.CultureInvariant);

        // "`SendQueue`를 새로 두어": a name that is not there yet.
        static readonly Regex Proposes = new(@"추가|새로|새\s|신설|도입|두어|두고|만들|제안|권장|\b(?:add|new|introduce|create|propose|suggest)\w*\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        readonly SymbolIndex _index;

        public AnswerNames(ToolContext context, SymbolIndex index)
        {
            _context = context;
            _index = index;
        }

        /// <summary>What an answer about a whole program should tell (CodeFlow.Facts).</summary>
        internal Func<IReadOnlyList<ProgramFact>>? Facts { get; set; }

        /// <summary>Longer than this and nothing is said.</summary>
        public TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>What to tell about the names in an answer, or null.</summary>
        public async Task<string?> LookAsync(string request, string answer, CancellationToken cancellationToken)
        {
            if (!RuleClassifier.AsksToExplain(request) || _context.Permissions.Evaluate("read", ".") != PermissionEffect.Allow) return null;
            var missing = Missing(answer);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                var names = await Task.Run(() => Look(answer, limit.Token), limit.Token).ConfigureAwait(false);
                return names is null ? missing : missing is null ? names : names + "\n" + missing;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return missing;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                return missing; // a help only
            }
        }

        string? Missing(string answer)
        {
            var lines = (Facts?.Invoke() ?? Array.Empty<ProgramFact>()).Where(f => f.About is not null && !f.IsIn(answer)).Take(MaxShown).Select(f => "- " + f.Line).ToList();
            return lines.Count == 0 ? null : "NexaCoder found this in the code too, and the answer does not tell it:\n" + string.Join("\n", lines);
        }

        string? Look(string answer, CancellationToken cancellationToken)
        {
            // The last part of a name is what it is about; a proposal may name what is not there yet.
            var names = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var line in answer.Split('\n'))
            {
                bool proposes = Proposes.IsMatch(line);
                foreach (var part in Quoted.Matches(line).Cast<Match>().SelectMany(m => m.Groups["n"].Value.Split('.')).Where(p => p.Length > 5 && char.IsUpper(p[0]) && Hump.Matches(p).Count > 1))
                    names[part] = proposes && (!names.TryGetValue(part, out var before) || before);
            }

            // "PLC V_Common": a model that breaks up a name it does not know as a word.
            var torn = Torn.Matches(answer).Cast<Match>().Select(m => m.Groups["n"].Value).Distinct().ToList();
            if (names.Count == 0 && torn.Count == 0) return null;
            var all = _context.Walker.EnumerateFiles(_context.Root).Take(50_000).Where(f => _context.Permissions.Evaluate("read", _context.Display(f)) == PermissionEffect.Allow).ToList();
            var compiled = CompiledFiles.Of(_context.Root, all);
            var code = all.Where(f => SyntaxChecker.IsCSharp(f) && !compiled.IsLeftOut(f)).ToList();
            if (code.Count is 0 or > MaxSources) return null;
            var sources = code.Where(f => !ProjectScanner.IsGenerated(f) && !RequestMap.IsAside(_context.Display(f))).ToList();
            var screens = all.Where(f => f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)).Concat(code.Where(f => f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))).ToList();
            _index.Refresh(sources, _context.Limits.MaxFileBytes, cancellationToken);

            var lines = new List<string>();
            if (torn.Count > 0)
            {
                var declared = new HashSet<string>(sources.SelectMany(f => _index.Entries(f)).Select(e => e.Name), StringComparer.Ordinal);
                var whole = torn.Select(t => t.Replace(" ", "")).Where(declared.Contains).ToList();
                if (whole.Count > 0) lines.Add($"In the code, written without the space: {string.Join(", ", whole.Take(MaxShown))}.");
            }

            if (names.Count == 0) return Told(lines);

            // How often each name is anywhere: in code, comments, screens and texts.
            var word = new Regex(@"(?<![A-Za-z0-9_])(?:" + string.Join("|", names.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape)) + ")(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);
            var times = names.Keys.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
            foreach (var file in code.Concat(screens).Distinct(PathUtil.Comparer))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (new FileInfo(file).Length > _context.Limits.MaxFileBytes) return null; // it cannot be said then what is nowhere
                foreach (Match m in word.Matches(File.ReadAllText(file))) times[m.Value]++;
            }

            CallGraph? graph = null;
            foreach (var (name, proposed) in names.Select(n => (n.Key, n.Value)))
            {
                var meant = name;
                if (times[name] == 0)
                {
                    if (proposed || Like(name, sources) is not { } like) continue;
                    meant = like.Entry.Name;
                    lines.Add($"{name} is nowhere in the code; most like it is {meant} ({_context.Display(like.File)}:{like.Entry.Line}).");
                }
                else if (times[name] > 1) continue; // something else has the name in it: a call, a text, a comment

                var declared = sources.SelectMany(f => _index.Entries(f).Where(e => e.Name == meant).Select(e => (File: f, Entry: e))).Take(2).ToList();
                if (declared.Count != 1 || declared[0].Entry is not { Kind: "method" } method || meant == "Main" || !IsOwn(method.Signature) || HasAttribute(declared[0].File, method.Line)) continue;
                graph ??= new CallGraph(_index, sources, cancellationToken, screens);
                if (graph.Find(method.Container.Split('.').Last(), meant) is not { } member || graph.CallersOf(member, cancellationToken).Count > 0) continue;
                if (meant != name && code.Sum(f => Regex.Matches(File.ReadAllText(f), @"(?<!\w)" + Regex.Escape(meant) + @"(?!\w)").Count) > 1) continue;
                lines.Add($"Nothing calls {member} ({_context.Display(declared[0].File)}:{method.Line}): what the answer says about it may never happen.");
            }

            return Told(lines);
        }

        static string? Told(List<string> lines) =>
            lines.Count == 0 ? null : "NexaCoder looked up the names in the answer:\n" + string.Join("\n", lines.Take(MaxShown).Select(l => "- " + l));

        /// <summary>Not for others to call: private or internal, and no override.</summary>
        static bool IsOwn(string signature) => !Regex.IsMatch(signature, @"\b(?:public|protected|override|virtual|abstract|partial|extern)\b", RegexOptions.CultureInvariant);

        bool HasAttribute(string file, int line)
        {
            var before = File.ReadLines(file).Skip(Math.Max(0, line - 2)).Take(line > 1 ? 2 : 1).Select(l => l.TrimStart()).ToList();
            return before.Any(l => l.StartsWith("[", StringComparison.Ordinal));
        }

        /// <summary>A name with a word more or less ("QueueData" for QueueSendData), or with a letter or two that differ.</summary>
        (string File, SymbolIndex.Entry Entry)? Like(string name, List<string> sources)
        {
            var words = Humps(name);
            return sources.SelectMany(f => _index.Entries(f).Select(e => (File: f, Entry: e)))
                .Where(e => e.Entry.Name.Length > 5 && e.Entry.Name[0] == name[0])
                .Select(e => (e.File, e.Entry, Far: Far(name, words, e.Entry.Name)))
                .Where(e => e.Far < int.MaxValue).OrderBy(e => e.Far).ThenBy(e => e.Entry.Name, StringComparer.Ordinal)
                .Select(e => ((string, SymbolIndex.Entry)?)(e.File, e.Entry)).FirstOrDefault();
        }

        static int Far(string name, List<string> words, string other)
        {
            if (Math.Abs(name.Length - other.Length) <= 2 && name.Length > 7 && NameSimilarity.Distance(name, other) is <= 2 and var letters) return letters;
            var theirs = Humps(other);
            if (words.Count == theirs.Count || Math.Min(words.Count, theirs.Count) < 2 || words[0] != theirs[0] || words[words.Count - 1] != theirs[theirs.Count - 1]) return int.MaxValue;
            var (few, many) = words.Count < theirs.Count ? (words, theirs) : (theirs, words);
            int next = 0;
            foreach (var w in many) if (next < few.Count && few[next] == w) next++;
            return next == few.Count ? 2 + 3 * (many.Count - few.Count) : int.MaxValue;
        }

        static List<string> Humps(string name) => Hump.Matches(name).Cast<Match>().Select(m => m.Value.ToUpperInvariant()).ToList();
    }
}
