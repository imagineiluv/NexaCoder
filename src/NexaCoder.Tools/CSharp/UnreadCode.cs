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
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Finds the classes an explanation tells about whose code the model never saw: it knows them from a name in another file, and says
    /// what the name sounds like. The answer goes back to the model once, with the code of the methods it names (agent.codeFlow).
    /// </summary>
    public sealed class UnreadCode
    {
        const int MaxShown = 4;
        const int MaxMethods = 3; // of a class
        const int UsualCalls = 20;

        // A file ("Server.cs") is a place and says nothing about the class.
        static readonly Regex Name = new(@"(?<![A-Za-z0-9_.@/\\])(?<n>[A-Z][A-Za-z0-9_]*)(?!(?:\.[A-Za-z0-9_]+)*\.cs\b)(?:\.(?<m>[A-Z][A-Za-z0-9_]*))?(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);

        // "Server.cs:1177", also with folders before it
        static readonly Regex Place = new(@"(?<f>[\w.\-]+\.cs):(?<l>\d{1,6})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        readonly SymbolIndex _index;
        readonly CodeFlow _flow;

        public UnreadCode(ToolContext context, SymbolIndex index, CodeFlow flow)
        {
            _context = context;
            _index = index;
            _flow = flow;
        }

        /// <summary>Longer than this and the answer goes out unchecked.</summary>
        public TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>The classes to read, or null when the answer is no explanation or all of it was read.</summary>
        public async Task<AnswerProblem?> CheckAsync(string request, string answer, IReadOnlyCollection<string> changed, CancellationToken cancellationToken)
        {
            if (changed.Count > 0 || !RuleClassifier.AsksToExplain(request) || RuleClassifier.IsComparison(request) || _context.Permissions.Evaluate("read", ".") != PermissionEffect.Allow) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await Task.Run(() => Check(answer, limit.Token), limit.Token).ConfigureAwait(false);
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

        AnswerProblem? Check(string answer, CancellationToken cancellationToken)
        {
            // By how often the answer names them: what it tells most about comes first.
            var names = Name.Matches(answer).Cast<Match>().GroupBy(m => m.Groups["n"].Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (Times: g.Count(), Members: g.Where(m => m.Groups["m"].Success).Select(m => m.Groups["m"].Value).Distinct().ToList()), StringComparer.Ordinal);
            if (names.Count == 0) return null;
            var sources = _context.Walker.EnumerateFiles(_context.Root).Take(50_000)
                .Where(f => SyntaxChecker.IsCSharp(f) && !ProjectScanner.IsGenerated(f) && !RequestMap.IsAside(_context.Display(f)) && _context.Permissions.Evaluate("read", _context.Display(f)) == PermissionEffect.Allow).ToList();
            var compiled = CompiledFiles.Of(_context);
            sources.RemoveAll(compiled.IsLeftOut);
            _index.Refresh(sources, _context.Limits.MaxFileBytes, cancellationToken);

            // Only what has code of its own to be wrong about: a class with a method. An interface, a record of data or an enum is told by its name.
            var unread = new List<(string Type, string File, int Line, int Times, List<(string File, SymbolIndex.Entry Entry)> Named)>();
            foreach (var group in sources.SelectMany(f => _index.Entries(f).Where(e => e.Kind is "class" or "struct" && names.ContainsKey(e.Name)).Select(e => (File: f, Entry: e))).GroupBy(t => t.Entry.Name))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var places = group.ToList();
                var (times, members) = names[group.Key];
                if ((places.Count > 2 && !places.All(p => p.Entry.Signature.Contains("partial "))) || places.Any(p => _context.Tracker.HasRead(p.File))) continue;

                // Of a class that was shown in part, the methods the answer names have to be in this part; one of a few lines is told by its call.
                var named = places.SelectMany(p => _index.Entries(p.File).Where(e => e.Kind == "method" && members.Contains(e.Name) && e.Line >= p.Entry.Line && e.EndLine <= p.Entry.EndLine && e.EndLine - e.Line > 2).Select(e => (p.File, Entry: e))).ToList();
                if (places.Any(p => _flow.WasShown(p.File)) && (named.Count == 0 || named.Any(m => _flow.WasShown(m.File, m.Entry.Line)))) continue;
                if (!places.Any(p => _index.Entries(p.File).Any(e => e.Kind == "method" && e.Line >= p.Entry.Line && e.EndLine <= p.Entry.EndLine))) continue;
                if ((times > 1 || members.Count > 0) && !IsToldByNote(group.Key, members) && !IsKnownByName(group.Key, members)) unread.Add((group.Key, places[0].File, places[0].Entry.Line, times, named));
            }

            // An answer about the whole program shall name what the note lists: what holds it together, and what runs in which order. Asked
            // again with a part of the code, a model took back an order that was right, as this part did not show it.
            bool IsToldByNote(string type, List<string> members)
            {
                var lines = _flow.Named.Where(words => words.Contains(type)).ToList();
                return lines.Count > 0 && members.All(m => lines.Any(words => words.Contains(m)));
            }

            // "Log.Write" says all there is to know: a method that is called all over the program is a helper, and its code answers no question.
            bool IsKnownByName(string type, List<string> members)
            {
                if (members.Count == 0) return false;
                var left = members.ToDictionary(m => m, _ => UsualCalls, StringComparer.Ordinal);
                foreach (var call in sources.SelectMany(f => _index.Calls(f).Calls).Where(c => left.ContainsKey(c.Name) && (c.Type == type || (c.Type?[0] == CodeCalls.Elsewhere && c.Type.EndsWith("." + type, StringComparison.Ordinal))))) left[call.Name]--;
                return left.Values.All(n => n <= 0);
            }

            if (unread.Count == 0) return null;
            var told = unread.OrderByDescending(u => u.Times).ThenBy(u => u.Type, StringComparer.Ordinal).Take(MaxShown).ToList();
            var shown = string.Join("\n", told.Select(u => $"- {u.Type}: {_context.Display(u.File)}:{u.Line}"));

            // The code comes along: in a small context the model would lose what it was given before while it searches for it, and each
            // step of a slow one takes minutes.
            var said = Place.Matches(answer).Cast<Match>().ToLookup(m => m.Groups["f"].Value, m => int.Parse(m.Groups["l"].Value), StringComparer.OrdinalIgnoreCase);
            var code = _flow.CodeOf(told.SelectMany(u => u.Named.Take(MaxMethods)).ToList(), Math.Max(500, Math.Min(4000, _context.Config.Llm.ContextWindow / 8)), f => said[Path.GetFileName(f)]);
            bool whole = code.Length > 0 && told.All(u => u.Named.Any(n => _flow.WasShown(n.File, n.Entry.Line)));
            var found = "NexaCoder checked your answer. It tells about these classes, but you have not read their code, only their names:\n" + shown;
            return new AnswerProblem(
                found +
                (code.Length == 0 ? "\nRead them now, as far as the question needs them. Then give" : "\n\nThe code of the methods you name:\n" + code +
                    (whole ? "\n\nRead more only where the question cannot be answered without it. Give" : "\n\nRead the others now, as far as the question needs them. Then give")) +
                " the whole answer again, corrected and completed from the code. Do not write about this check.",
                $"The answer tells about classes that were not read; {(code.Length == 0 ? "asking the model to read them first" : "giving their code to the model and asking again")} (agent.codeFlow):\n" + shown)
            {
                Statistic = AgentStats.AnswerUnread,
                NoteForMore = code.Length == 0 ? null : found + "\n\nThe code of the methods you name:\n" + code +
                    "\n\nThe user has your answer. Do not write it again: write only what this code corrects in it or adds to it for the question, in at most 8 lines, in the language of the answer. When there is nothing, say so in one sentence. Do not write about this check, nor what this code does not show: it is only a part.",
            };
        }
    }
}
