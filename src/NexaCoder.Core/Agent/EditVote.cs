using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Where the first change for a bug goes, by majority (agent.editVotes). A small model that is asked the same thing again
    /// names the right place more often than any other, and the wrong places differ from one answer to the next: 6 of 10 single
    /// answers were right, and 9 of 10 choices out of five. Other wording of the rules changed nothing. After a wrong first
    /// change the build and the tests that exist still pass, so nothing else brings the model back. Agentless and
    /// self-consistency decide in the same way.
    /// When the answers do not agree, the model is guessing. The change is then not made; the model reads on first, and the next
    /// vote decides, together with the answers of the one before when it is split too.
    /// </summary>
    public sealed class EditVote
    {
        const int Most = 9;

        /// <summary>After a vote without a majority there is one more, at the next change the model wants to make.</summary>
        const int Rounds = 2;

        /// <summary>From this share of common lines on, two answers change the same place.</summary>
        const double SamePlace = 0.5;

        internal static readonly HashSet<string> EditTools = new(StringComparer.Ordinal) { "edit", "write", "replace_symbol" };

        readonly ToolRegistry _tools;
        readonly ToolContext _context;
        readonly int _answers;
        readonly string _request;
        readonly List<Answer> _earlier = new();
        int _rounds;

        EditVote(ToolRegistry tools, ToolContext context, int answers, string request)
        {
            _tools = tools;
            _context = context;
            _answers = answers;
            _request = request;
        }

        /// <summary>The vote on the first change of code is still to come.</summary>
        public bool Open { get; private set; } = true;

        /// <summary>The last vote had no majority, and there is time to read more first: what to tell the model. Else null.</summary>
        public string? Undecided { get; private set; }

        /// <summary>A change the model wanted to make was held back once, so that it reads more first.</summary>
        public bool Held { get; private set; }

        /// <param name="request">A request for a change; null when it is none.</param>
        /// <returns>Null when there is nothing to vote on.</returns>
        internal static EditVote? For(string? request, NexaConfig config, ToolRegistry tools, ToolContext context)
        {
            int answers = Answers(config);
            return answers > 1 && request is not null && Recipes.KindOf(request) == Recipes.Bug ? new EditVote(tools, context, answers, request) : null;
        }

        /// <summary>How many answers the configuration asks for; 1: no vote.</summary>
        public static int Answers(NexaConfig config) =>
            Compat.Clamp(config.Agent.EditVotes ?? (ModelProfile.For(config) == ModelProfile.Small ? 5 : 1), 1, Most);

        sealed class Answer
        {
            public Answer(ChatResponse response, Place? place, bool verificationIncomplete = false, bool locationOnly = false)
            {
                Response = response;
                Where = place;
                VerificationIncomplete = verificationIncomplete;
                LocationOnly = locationOnly;
            }

            public bool VerificationIncomplete { get; }
            public bool LocationOnly { get; }

            public ChatResponse Response { get; }

            /// <summary>
            /// Null when there is no edit, or one that would fail, change nothing, or use what does not exist. An answer that looks at more code has no
            /// vote either: a small model that has come to a change at last would go on reading until the steps are used up.
            /// </summary>
            public Place? Where { get; }
        }

        internal sealed class Place
        {
            public Place(string path, HashSet<int> lines)
            {
                Path = path;
                Lines = lines;
            }

            public string Path { get; }

            /// <summary>The changed lines, by their numbers before the change.</summary>
            public HashSet<int> Lines { get; }

            public double Like(Place other) =>
                PathUtil.Comparer.Equals(Path, other.Path) ? (double)Lines.Count(other.Lines.Contains) / Lines.Union(other.Lines).Count() : 0;

            /// <summary>
            /// The same lines, or the next ones: a check before the loop and a change in its first line are two ways to change one place, with at most a brace between them.
            /// </summary>
            public bool IsNear(Place other) => Like(other) >= SamePlace || PathUtil.Comparer.Equals(Path, other.Path) && Lines.Any(l => other.Lines.Any(o => Math.Abs(l - o) <= 2));
        }

        /// <summary>The answer to go on with: the given one, unless more of the others want to change another place.</summary>
        /// <param name="ask">Asks the model the same once more.</param>
        /// <param name="time">There are steps enough left to read more code before the change.</param>
        public async Task<ChatResponse> ChooseAsync(ChatResponse first, Func<Task<ChatResponse>> ask, bool time, IAgentObserver observer, CancellationToken cancellationToken)
        {
            Undecided = null;
            var call = EditCall(first);
            if (call is null) return first;
            if (PathOf(call) is { } target && (BugReproduction.IsTestFile(_context.Display(target)) || !File.Exists(target))) return first; // a test or a new file: the change of the code comes later
            var firstJudgment = await JudgeAsync(first, cancellationToken).ConfigureAwait(false);
            if (firstJudgment.VerificationIncomplete)
            {
                // More model proposals do not resolve missing project references/configuration.
                // Keep ordinary edit and approval handling; the tool will report its build requirement.
                Open = false;
                observer.OnNotice("Edit vote skipped: project context is incomplete; independent build evidence is required.");
                return first;
            }
            // A unique, explicitly named source file and a deterministic legal preview already
            // resolve the location question. Actual test evidence still decides the repair.
            if (_context.Config.Agent.EditVotes is null && _tools.Find("test") is not null && ModelProfile.For(_context.Config) == ModelProfile.Small &&
                string.Equals(_context.Config.Build.Verify, "test", StringComparison.OrdinalIgnoreCase) &&
                first.ToolCalls.Count == 1 && !firstJudgment.LocationOnly && firstJudgment.Where is { } grounded && ExplicitUniqueFile(grounded.Path))
            {
                Open = false;
                _context.Stats.Count(AgentStats.EditVoteExplicitFile);
                observer.OnNotice("The request names this unique file and the edit preview is valid; checking the actual change instead of voting on its location.");
                return first;
            }
            Open = ++_rounds < Rounds;
            observer.OnNotice($"Asking up to {_answers} times where the first change belongs (agent.editVotes).");
            var answers = new List<Answer> { firstJudgment };
            while (answers.Count < _answers && !Settled(answers))
            {
                try
                {
                    answers.Add(await JudgeAsync(await ask().ConfigureAwait(false), cancellationToken).ConfigureAwait(false));
                }
                catch (LlmException)
                {
                    break; // decide with those that came
                }
            }

            _context.Stats.Count(AgentStats.EditVoted);
            var chosen = Best(answers, out int agree);
            if (_earlier.Count > 0 && agree * 2 <= answers.Count)
            {
                // The model has read more and still guesses: then all its answers count, and of places with as many the later one.
                answers.AddRange(_earlier);
                chosen = Best(answers, out agree);
            }

            var others = answers.Where(a => a.Where is not null && chosen.Where is not null && a.Where.Like(chosen.Where) < SamePlace).Select(a => Name(a.Where!)).Distinct().ToList();
            if (chosen.Where is { } place) observer.OnNotice($"{agree} of {answers.Count} answers change {Name(place)}{(others.Count == 0 ? "" : "; others " + string.Join(", ", others))}.");

            // Answers without a vote (a test first, one more read, code that does not compile) speak for no other place.
            // Whether the model guesses is another question than which answer is the best: here the line next to it is no other place.
            others = answers.Where(a => a.Where is not null && chosen.Where is not null && !a.Where.IsNear(chosen.Where)).Select(a => Name(a.Where!)).Distinct().ToList();
            if (chosen.Where is not null) agree = answers.Count(a => a.Where is not null && a.Where.IsNear(chosen.Where));
            bool split = others.Count > 0 ? agree * 2 <= answers.Count : agree < 2;
            if (Open && time && split)
            {
                Held = true;
                _earlier.AddRange(answers);
                _context.Stats.Count(AgentStats.EditUndecided);
                observer.OnNotice("Not clear: the model reads more code before it changes anything.");
                Undecided = "Nothing is changed yet. Asked several times for the first change, you " +
                            (chosen.Where is null ? "sent no usable change to what the code does. "
                                : others.Count == 0 ? $"sent only one usable change to what the code does: {Name(chosen.Where)}. " : $"did not keep to one place: {string.Join(", ", others.Prepend(Name(chosen.Where)))}. ") +
                            "The code read so far does not show the cause. Follow the case in the request through the code first, step by step: where it comes in, " +
                            "which methods it runs through, and what each of them does with its values.";
                return first;
            }

            if (chosen.Where is not null) Open = false;
            if (!ReferenceEquals(chosen.Response, first)) _context.Stats.Count(AgentStats.EditVotedOther);
            return chosen.Response;
        }

        bool ExplicitUniqueFile(string path)
        {
            if (!PathUtil.IsUnder(_context.Root, path) || _context.Permissions.Evaluate("read", _context.Display(path)) != Permissions.PermissionEffect.Allow) return false;
            var file = Path.GetFileName(path);
            if (!Regex.IsMatch(_request, @"(?<![A-Za-z0-9_.])" + Regex.Escape(file) + @"(?![A-Za-z0-9_]|\.[A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            // A cap prevents turning this small optimization into a repository-wide scan.
            var files = _context.Walker.EnumerateFiles(_context.Root).Take(5001).ToList();
            return files.Count <= 5000 && files.Count(f => string.Equals(Path.GetFileName(f), file, PathUtil.Comparison)) == 1;
        }

        string Name(Place place) => $"{_context.Display(place.Path)}:{place.Lines.Min()}";

        /// <summary>More than half of all the answers there can be agree already.</summary>
        bool Settled(List<Answer> answers) => answers.Any(a => a.Where is not null && Agreeing(a, answers) * 2 > _answers);

        static int Agreeing(Answer answer, List<Answer> answers) => answers.Count(o => o.Where is not null && answer.Where!.Like(o.Where) >= SamePlace);

        static Answer Best(List<Answer> answers, out int agree)
        {
            agree = 0;

            // The one that has most in common with the others; the first of equals.
            var best = answers.Where(a => a.Where is not null)
                .OrderByDescending(a => answers.Where(o => o.Where is not null).Sum(o => a.Where!.Like(o.Where!))).FirstOrDefault();
            if (best is null) return answers[0];
            agree = Agreeing(best, answers);
            return best;
        }

        ToolCall? EditCall(ChatResponse response) => response.ToolCalls.FirstOrDefault(c => EditTools.Contains(_tools.Find(c.Name)?.Name ?? ""));

        string? PathOf(ToolCall call)
        {
            try
            {
                return Arguments(call, _tools, _context).GetString("path") is { Length: > 0 } path ? _context.ResolvePath(path) : null;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or IOException or NotSupportedException)
            {
                return null;
            }
        }

        internal static ToolArgs Arguments(ToolCall call, ToolRegistry tools, ToolContext context) =>
            new(CodingAgent.ParseArguments((context.Config.Agent.FixToolCalls ? ToolCallFixer.Fix(call, tools).Call : call).Arguments));

        async Task<Answer> JudgeAsync(ChatResponse response, CancellationToken cancellationToken)
        {
            if (EditCall(response) is not { } call) return new Answer(response, null);
            var previews = new List<ChangePreview>();
            try
            {
                await _tools.Find(call.Name)!.ExecuteAsync(Arguments(call, _tools, _context), _context.ForPreview(previews), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or ToolArgException or ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // The call would fail: no vote.
            }

            var change = previews.FirstOrDefault();
            if (change is null || change.Breaks || change.Before.Length == 0 || BugReproduction.IsTestFile(_context.Display(change.Path))) return new Answer(response, null);
            if (change.VerificationIncomplete && !change.LocationOnlyVote) return new Answer(response, null, verificationIncomplete: true);
            var lines = ChangedLines(change.Before, change.After);
            return new Answer(response, lines.Count == 0 ? null : new Place(change.Path, lines), locationOnly: change.VerificationIncomplete && change.LocationOnlyVote);
        }

        static readonly Regex Hunk = new(@"^@@ -(\d+),(\d+) ", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex Aside = new(@"^(?:|//.*|[{}]+;?|using [\w.= ]+;)$", RegexOptions.CultureInvariant);

        /// <summary>The numbers of the lines that a change touches, without layout, comments, braces and using directives.</summary>
        internal static HashSet<int> ChangedLines(string before, string after)
        {
            var numbers = new List<int>();
            var old = new List<string>();
            var all = TextFile.SplitLines(before);
            for (int i = 0; i < all.Count; i++)
            {
                var line = all[i].Trim();
                if (Aside.IsMatch(line)) continue;
                old.Add(line);
                numbers.Add(i + 1);
            }

            var now = TextFile.SplitLines(after).Select(l => l.Trim()).Where(l => !Aside.IsMatch(l));
            var diff = LineDiff.Unified(string.Join("\n", old), string.Join("\n", now), "", context: 0, maxLines: int.MaxValue);
            var changed = new HashSet<int>();
            foreach (Match hunk in Hunk.Matches(diff.Text))
            {
                int start = int.Parse(hunk.Groups[1].Value), count = Math.Max(1, int.Parse(hunk.Groups[2].Value)); // only added: the line it comes before
                for (int i = start; i < start + count; i++) if (numbers.Count > 0) changed.Add(numbers[Math.Min(i, numbers.Count) - 1]);
            }

            return changed;
        }
    }
}
