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
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// For a request to explain code: NexaCoder itself follows the code the request names, through calls, interfaces and events and
    /// back to its callers, and gives the model this with the code of the most important places (agent.codeFlow). A model left to itself
    /// reads the file that is named, and tells the rest from the names it saw there.
    /// </summary>
    public sealed class CodeFlow
    {
        public const string Header = "How the code this request names is connected, followed by NexaCoder through calls, interfaces, events and methods found by name (tests left out)";

        const string OverviewHeader = "How this repository is built up, read by NexaCoder from its project files and code (complete: no need to read the .sln or .csproj files)";

        const string Steps =
            "Steps that work well for explaining code:\n" +
            "1. Read the code the request is about whole, not only the lines a search shows.\n" +
            "2. Read on where it leads: what it calls and what calls it (find_references), the classes behind its interfaces, the methods that take its events, " +
            "and the settings it uses, until each part of the question is answered.\n" +
            "3. Tell for each statement the file and line it comes from. Say what you did not read instead of guessing.";

        const int MaxSources = 5000;
        const int MaxStarts = 8;
        const int MaxBlockLines = 90;   // longer ones are shown by their branches
        const int MaxSkeletonLines = 45;
        const int MaxKeys = 8;
        const int MaxPicked = 4;
        const int MaxConfigBytes = 200_000;

        const string PickRules = "You pick the code a question is about from a list of the classes of a C# project. Answer with names from the list only, one per line, the most important first, at most four. " +
            "Answer \"none\" when the question is not about what this code does, or is about the project as a whole.";

        const string NoteRules = "You read a part of a C# code base for someone who has to explain how it works. Write notes from the code you are given, not from what names sound like. No introduction, no summary.";

        static readonly Regex Mention = new(@"(?<![\w.])@(?:""(?<path>[^""\r\n]+)""|(?<path>[^\s""]+\.cs))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        // Nobody asked for the line of a password: where it is says enough.
        static readonly Regex Secret = new(@"passw|pwd|secret|token|api_?-?key|credential|connection_?string", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly HashSet<string> ConfigFiles = new(StringComparer.OrdinalIgnoreCase) { ".config", ".json", ".ini", ".xml", ".yaml", ".yml", ".settings", ".properties" };

        readonly ToolContext _context;
        readonly SymbolIndex _index;
        readonly List<(string File, int First, int Last)> _shown = new();
        string? _last;

        public CodeFlow(ToolContext context, SymbolIndex index)
        {
            _context = context;
            _index = index;
        }

        /// <summary>Longer than this and only the steps go with the request (the index is then partly filled for the next one).</summary>
        public TimeSpan TimeLimit { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>After this the user is told what takes so long: the first question about a repository of thousands of files.</summary>
        internal TimeSpan NoticeAfter { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>For reading the code that has no room in parts: with a slow model four parts take ten minutes before the answer begins.</summary>
        internal TimeSpan PartsTimeLimit { get; set; } = TimeSpan.FromMinutes(6);

        /// <summary>Whether code of the file went with a request, or was read for its notes; with a line, whether this line did.</summary>
        internal bool WasShown(string file, int? line = null) => _shown.Any(s => PathUtil.Comparer.Equals(s.File, file) && (line is null || (s.First <= line && s.Last >= line)));

        /// <summary>Asks the model a short question outside of the conversation: rules, question. Null: it is not asked, so long code is not read in parts.</summary>
        public Func<string, string, CancellationToken, Task<string?>>? Ask { get; set; }

        /// <summary>The tokens a small window has for the code of a question, or 0; more than its usual share then goes with the question (CodingAgent.RoomForAnswer).</summary>
        public Func<int>? RoomForAnswer { get; set; }

        /// <summary>What holds the program of the last request together, when that asked about the whole of it.</summary>
        internal IReadOnlyList<ProgramFact> Facts { get; private set; } = Array.Empty<ProgramFact>();

        /// <summary>The names in each line of the overview and the list of calls that went with such a request.</summary>
        internal IReadOnlyList<HashSet<string>> Named { get; private set; } = Array.Empty<HashSet<string>>();

        /// <summary>The note for the model, or null when the request is not one to explain code.</summary>
        /// <param name="notice">Tells the user what takes time.</param>
        public async Task<FollowedCode?> FollowAsync(string request, Action<string> notice, CancellationToken cancellationToken)
        {
            Facts = Array.Empty<ProgramFact>();
            Named = Array.Empty<HashSet<string>>();
            if (!RuleClassifier.AsksToExplain(request) || RuleClassifier.IsComparison(request) || _context.Permissions.Evaluate("read", ".") != PermissionEffect.Allow) return null;
            bool clearly = RuleClassifier.SaysToExplain(request);
            var work = await LimitedAsync(ct => Prepare(request, ct), notice, cancellationToken).ConfigureAwait(false);
            if (work is null) return clearly && _index.FileCount > 0 ? new FollowedCode(Steps, false) : null;
            Facts = work.Facts;
            if (work.Starts.Count == 0 && work.Overview is null && Ask is not null && (clearly || request.Length >= 20)) await PickAsync(request, work, cancellationToken).ConfigureAwait(false);
            if (work.Starts.Count == 0 && work.Overview is null) return clearly ? new FollowedCode(Steps, false) : null;

            var written = await LimitedAsync(ct => Write(work, ct), null, cancellationToken).ConfigureAwait(false);
            if (written is null) return new FollowedCode(Steps, false);
            var (list, code, settings, parts) = written.Value;
            if (work.Overview is not null) Named = (work.Overview + "\n" + list).Split('\n').Select(l => new HashSet<string>(Regex.Split(l, @"\W+"), StringComparer.Ordinal)).ToList();
            var text = new StringBuilder();
            if (work.Overview is not null) text.Append(OverviewHeader).Append(":\n").Append(work.Overview).Append("\n\n");
            if (list.Length > 0) text.Append(Header).Append(work.Overview is null ? "" : "; here from where the program starts").Append(":\n").Append(list);
            foreach (var line in settings) text.Append('\n').Append(line);
            if (work.Note is not null) text.Append('\n').Append(work.Note);
            if (code.Length > 0) text.Append("\n\nThe code of these places, as it is in the files now:\n").Append(code);
            var key = text.ToString();
            if (key == _last) return null; // it is in the conversation already
            _last = key;

            var notes = await ReadPartsAsync(request, list, parts, notice, cancellationToken).ConfigureAwait(false);
            if (notes.Length > 0) text.Append("\n\nNotes from the code that had no room here, which you read before for this request:\n").Append(notes);
            text.Append("\n\nWhat has no code and no notes here is only named: read it before you say what it does.\n\n").Append(Steps);
            var whole = work.Overview is null ? null : AboutWhole(work.Facts, work.Starts.Count > 0);
            if (whole is not null) text.Append("\n\n").Append(whole);
            _context.Stats.Count(AgentStats.RequestFlow);
            return new FollowedCode(text.ToString(), code.Length > 0) { Answer = whole };
        }

        /// <summary>
        /// What an answer about a whole program has in it. A small model else copies the list of projects with their sizes, and leaves out
        /// what holds them together although it stands below.
        /// </summary>
        static string AboutWhole(IReadOnlyList<ProgramFact> facts, bool starts)
        {
            var parts = new List<string>();
            if (starts) parts.Add("where it starts, and what is set up in which order");
            parts.Add("what the projects are for: one line for each important one, without its size and its classes");
            parts.AddRange(facts.Select(f => f.About).OfType<string>().Distinct());
            return "The answer tells, with the names, files and lines from above: " + string.Join("; ", parts.Select((p, i) => $"({i + 1}) {p}")) + ".";
        }

        async Task<T?> LimitedAsync<T>(Func<CancellationToken, T?> work, Action<string>? notice, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (TimeLimit > TimeSpan.Zero) limit.CancelAfter(TimeLimit);
            else limit.Cancel();
            try
            {
                var running = Task.Run(() => work(limit.Token), limit.Token);
                if (notice is not null && (NoticeAfter <= TimeSpan.Zero || await Task.WhenAny(running, Task.Delay(NoticeAfter, limit.Token)).ConfigureAwait(false) != running) && !limit.IsCancellationRequested)
                    notice("Reading the C# files to follow the code of this question; the next question is faster (agent.codeFlow).");
                return await running.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                notice?.Invoke($"Following the code took longer than {TimeLimit.TotalSeconds:0} s, so the model reads it by itself.");
                return default;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                // A help only, but "no code is named" would be wrong.
                var cause = (ex as AggregateException)?.Flatten().InnerException ?? ex;
                notice?.Invoke($"The code could not be followed, so the model reads it by itself: {cause.GetType().Name}: {cause.Message}");
                return default;
            }
        }

        /// <summary>The code of a repository for one request.</summary>
        sealed class Work
        {
            public Work(List<string> all, List<string> sources, CallGraph graph)
            {
                All = all;
                Sources = sources;
                Graph = graph;
            }

            public List<string> All { get; }
            public List<string> Sources { get; }
            public CallGraph Graph { get; set; }
            public List<CallGraph.Member> Starts { get; set; } = new();

            /// <summary>What has to be known about the files: those that are no part of the program.</summary>
            public string? Note { get; set; }

            /// <summary>The types that are asked about as a whole.</summary>
            public List<string> Types { get; set; } = new();

            /// <summary>How the repository is built up, for a question about the whole of it.</summary>
            public string? Overview { get; set; }
            public List<ProgramFact> Facts { get; set; } = new();

            /// <summary>What the request says in the letters of code, without the names it starts from.</summary>
            public List<string> Words { get; set; } = new();

            /// <summary>The words for where the question ends (WayTo).</summary>
            public List<string> Ends { get; set; } = new();

            /// <summary>The question is about threads or speed.</summary>
            public bool Threads { get; set; }

            /// <summary>The question is about an answer that does not come (TimeLimits).</summary>
            public bool NoAnswer { get; set; }
            public bool Faults { get; set; }

            /// <summary>What runs when a time limit is over: its code is shown, however much else calls it.</summary>
            public List<CallGraph.Member> Over { get; set; } = new();
        }

        Work? Prepare(string request, CancellationToken cancellationToken)
        {
            var all = _context.Walker.EnumerateFiles(_context.Root).Take(50_000).ToList();
            var sources = all.Where(f => SyntaxChecker.IsCSharp(f) && !ProjectScanner.IsGenerated(f) && MayRead(f)).ToList();
            if (sources.Count is 0 or > MaxSources) return null;

            // An old copy of a class that no project compiles any more would be followed instead of the one that runs.
            var compiled = CompiledFiles.Of(_context.Root, all);
            var leftOut = sources.Where(compiled.IsLeftOut).ToList();
            var built = leftOut.Count == 0 ? sources : sources.Except(leftOut, PathUtil.Comparer).ToList();
            var designers = all.Where(f => f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) && !compiled.IsLeftOut(f) && MayRead(f)).ToList();
            var views = all.Where(f => f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) && MayRead(f)).ToList();
            var work = Among(built.Where(f => !RequestMap.IsAside(_context.Display(f))).ToList(), built);
            if (leftOut.Count > 0) work.Note = $"(Not followed, as no project compiles them, so they are no part of the program: {compiled.Describe(leftOut, _context.Display)})";
            if (work.Starts.Count > 0) return work;
            if (RuleClassifier.AsksAboutWhole(request))
            {
                var overview = new ProgramOverview(_context.Root, all.Where(MayRead).ToList(), _index, work.Graph, _context.Display, cancellationToken);
                if (overview.Count > 0)
                {
                    int window = _context.Config.Llm.ContextWindow;
                    work.Overview = overview.Write(Math.Max(500, Math.Min(4000, window / 10)));
                    var facts = new ProgramFacts(work.Graph, _index, f => string.Join("\n", Lines(f)), _context.Display, overview.ProjectOf);
                    work.Facts = facts.Find(Math.Max(450, Math.Min(1500, window / 14)), leftOut.Count > 0 ? compiled.Describe(leftOut, _context.Display) : null, cancellationToken);
                    if (work.Facts.Any(f => f.About == ProgramFacts.LeftOut)) work.Note = null;
                    if (work.Facts.Count > 0) work.Overview += "\n" + string.Join("\n", work.Facts.Select(f => "- " + f.Line));
                    work.Starts = overview.MainStarts;
                    return work;
                }
            }

            // A request about a test gets the tests too, and one about a file that is not compiled gets that.
            if (built.Any(f => RequestMap.IsAside(_context.Display(f))) && Among(built, built) is { Starts: { Count: > 0 } } tests)
            {
                tests.Note = work.Note;
                return tests;
            }

            if (leftOut.Count > 0 && Among(sources, sources) is { Starts: { Count: > 0 } } old)
            {
                old.Note = $"(No project compiles these files, so changes there have no effect: {compiled.Describe(leftOut, _context.Display)})";
                return old;
            }

            return work;

            Work Among(List<string> followed, List<string> known)
            {
                _index.Refresh(followed.Concat(designers).ToList(), _context.Limits.MaxFileBytes, cancellationToken);
                var made = new Work(all, known, new CallGraph(_index, followed, cancellationToken, designers.Concat(views)));
                made.Threads = RuleClassifier.AsksAboutThreads(request);
                made.NoAnswer = RuleClassifier.AsksAboutNoAnswer(request);
                made.Faults = RuleClassifier.AsksAboutFaults(request);
                FindStarts(request, made);
                return made;
            }
        }

        /// <summary>A request in words only ("주문 처리 흐름 분석해 줘"): the model says which classes of the list it means.</summary>
        async Task PickAsync(string request, Work work, CancellationToken cancellationToken)
        {
            var graph = work.Graph;
            var types = work.Sources.SelectMany(f => _index.Entries(f)).Where(e => e.Kind is "class" or "struct" && !RequestMap.IsAside(e.Name)).Select(e => e.Name).Distinct(StringComparer.Ordinal)
                .Select(t => (Name: t, Methods: graph.MembersOf(t).Where(m => m.Parts[0].Entry.Kind == "method" && Visible(m)).Select(m => m.Name).ToList())).Where(t => t.Methods.Count > 0)
                .OrderByDescending(t => t.Methods.Count).ToList();
            if (types.Count == 0) return;
            int room = Math.Max(1000, Math.Min(12_000, _context.Config.Llm.ContextWindow / 3));
            var lines = types.Select(t => $"{t.Name}: {string.Join(", ", t.Methods.Take(6))}").ToList();
            if (lines.Sum(TokenEstimator.Estimate) > room) lines = types.Select(t => t.Name).ToList();
            var list = new StringBuilder();
            foreach (var line in lines)
            {
                if ((room -= TokenEstimator.Estimate(line) + 1) < 0) break;
                list.Append(line).Append('\n');
            }

            var answer = await Ask!(PickRules, $"The classes, with their main methods:\n{list}\nThe question: {request}\n\nThe names of the classes it is about, one per line:", cancellationToken).ConfigureAwait(false);
            if (answer is null) return;
            var picked = answer.Split('\n').Take(12).SelectMany(l => Regex.Matches(l, @"[A-Za-z_]\w*").Cast<Match>().Select(m => m.Value).Where(n => graph.Types(n).Count > 0).Take(1)).Distinct().Take(MaxPicked).ToList();
            SetTypes(picked, work);
        }

        (string List, string Code, List<string> Settings, List<string> Parts)? Write(Work work, CancellationToken cancellationToken)
        {
            int window = _context.Config.Llm.ContextWindow, budget = Math.Max(Budget(window), Math.Min(2 * Budget(window), RoomForAnswer?.Invoke() * 36 / 100 ?? 0));
            var ways = WayTo.Find(work.Graph, work.Starts, work.Ends, cancellationToken);
            var way = WayTo.Render(ways, _context.Display);
            int forList = work.Overview is null ? budget / 2 : budget * 3 / 4;
            var limits = new List<TimeLimits.Limit>();
            if (work.Starts.Count > 0)
            {
                // Without a word about it only a wait that other code ends: the flow goes on there.
                bool small = window <= 16_384;
                var times = new TimeLimits(work.Graph, _index, f => string.Join("\n", Lines(f)));
                limits = times.Find(work.Starts, work.Words, work.NoAnswer ? small ? 3 : 6 : small ? 1 : 2, cancellationToken, !work.NoAnswer);
                var told = times.Render(limits, _context.Display);
                while (limits.Count > 1 && TokenEstimator.Estimate(way + told) > forList * 6 / 10)
                {
                    limits.RemoveAt(limits.Count - 1); // the least of them, or no room is left for the calls
                    told = times.Render(limits, _context.Display);
                }

                way += told;
            }

            var tree = new FlowTree(work.Graph, work.Starts, _context.Display, InXaml, Math.Max(forList / 4, forList - TokenEstimator.Estimate(way)), cancellationToken, startUp: work.Overview is not null, words: work.Words);
            if (tree.Count == 0) return work.Overview is null ? null : ("", "", new List<string>(), new List<string>());
            var list = way + tree.Render();
            work.Over = limits.Take(1).SelectMany(l => new[] { work.NoAnswer ? l.Then : null, l.Ends.Count > 0 ? l.Ends[0].In : null }).Concat(limits.Skip(1).Select(l => work.NoAnswer ? l.Then : null)).OfType<CallGraph.Member>().Distinct().Take(2).ToList();
            var order = work.Starts.Concat(work.Over).Concat(ways.SelectMany(w => w)).Concat(tree.Order).Concat(limits.Take(1).Select(l => l.In)).Distinct().Where(m => work.Starts.Contains(m) || work.Graph.HasBody(m)).ToList();
            var shown = new List<(string File, int First, int Last)>();
            var code = Code(work, order, budget - TokenEstimator.Estimate(list), shown, cancellationToken);
            var settings = Settings(shown, work.All, work.Sources, cancellationToken).ToList();
            var parts = Ask is null ? new List<string>() : Parts(work.Graph, order, shown, PartTokens(window), cancellationToken);
            _shown.AddRange(shown);
            if ((work.Threads || work.Faults) && Threads(work, tree, window, cancellationToken) is { Length: > 0 } threads) list += "\n\n" + threads;
            return (list, code, settings, parts);
        }

        /// <summary>For a question about threads, speed or faults: the locks, the waiting and the shared fields of the code it is about, and what looks forgotten.</summary>
        string Threads(Work work, FlowTree tree, int window, CancellationToken cancellationToken)
        {
            var members = work.Types.SelectMany(work.Graph.MembersOf).Concat(work.Starts).Concat(tree.Order.Take(40)).ToList();
            var facts = new ThreadFacts(work.Graph, f => string.Join("\n", Lines(f)), _context.Display).Write(members, work.Types, Math.Max(500, Math.Min(4000, window / 10)), cancellationToken, !work.Threads);
            return facts.Length == 0 ? "" : "What stands out in this code (locks, threads, waiting, errors and values nobody looks at), found by NexaCoder in its syntax (facts to judge, not each one is a problem):\n" + facts;
        }

        static int PartTokens(int window) => Math.Max(1200, Math.Min(10_000, window * 3 / 10));

        /// <summary>The code that had no room, nearest to the request first, in pieces the model can read one at a time.</summary>
        List<string> Parts(CallGraph graph, List<CallGraph.Member> order, List<(string File, int First, int Last)> shown, int maxTokens, CancellationToken cancellationToken)
        {
            int max = Math.Max(0, Math.Min(12, _context.Config.Agent.CodeFlowParts));
            var parts = new List<string>();
            var part = new StringBuilder();
            int used = 0;
            foreach (var member in order.Where(m => !graph.IsUsual(m, cancellationToken)))
            {
                foreach (var (file, entry) in member.Parts)
                {
                    if (parts.Count >= max) return parts;
                    if (shown.Any(s => PathUtil.Comparer.Equals(s.File, file) && s.First <= entry.Line && s.Last >= entry.EndLine) || _context.Tracker.IsShown(file)) continue;
                    var lines = Lines(file);
                    int first = entry.Line, last = Math.Min(entry.EndLine, lines.Length);
                    if (last - first < 3) continue; // its line in the list says as much
                    while (first <= last && parts.Count < max)
                    {
                        var block = new StringBuilder($"{_context.Display(file)}, {member}{(first == entry.Line ? "" : " (goes on)")}\n");
                        int cost = TokenEstimator.Estimate(block.ToString()), next = first;
                        while (next <= last)
                        {
                            var line = $"{next,5}| {Short(lines[next - 1])}\n";
                            int more = TokenEstimator.Estimate(line);
                            if (used + cost + more > maxTokens && next > first) break;
                            block.Append(line);
                            cost += more;
                            next++;
                        }

                        // A method that fits into a part of its own is not torn apart to fill the last one.
                        if (next <= last && used > 0 && first == entry.Line)
                        {
                            Close();
                            continue;
                        }

                        part.Append(block);
                        used += cost;
                        first = next;
                        shown.Add((file, entry.Line, next - 1));
                        if (next <= last) Close();
                    }
                }
            }

            Close();
            return parts;

            void Close()
            {
                if (used > 0 && parts.Count < max) parts.Add(part.ToString());
                part.Clear();
                used = 0;
            }
        }

        async Task<string> ReadPartsAsync(string request, string list, List<string> parts, Action<string> notice, CancellationToken cancellationToken)
        {
            if (parts.Count == 0 || Ask is null) return "";
            notice($"The code for this question does not fit into the context at once; reading {parts.Count} more part{(parts.Count == 1 ? "" : "s")} of it first (agent.codeFlowParts).");
            int window = _context.Config.Llm.ContextWindow, maxTokens = Math.Max(200, Math.Min(800, window / 40));
            var outline = Cut(list, window / 8);

            // No more than is kept of it: a slow model wrote for a minute, and half of that was cut off.
            int most = Math.Min(12, maxTokens / 40);
            var length = $"At most {most} lines" + (most < 12 ? $", in all no more than {maxTokens * 6 / 10} words. Think only briefly." : ".");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var notes = new StringBuilder();
            for (int i = 0, end = parts.Count; i < end; i++)
            {
                // A slow or busy server: one part must not take the whole time either.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var left = PartsTimeLimit - clock.Elapsed;
                limit.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                string? answer;
                try
                {
                    answer = await Ask(NoteRules,
                        $"The question to be answered later: {request}\n\nHow the code is connected:\n{outline}\n\nPart {i + 1} of {parts.Count} of the code:\n{parts[i]}\n" +
                        "Write for each method in this part one to three short lines: \"Type.Method (File.cs:line): \" and then what it does as far as the question needs it - the conditions, the order of the steps, " +
                        "the values and names as they are in the code, what it changes, sends or calls next. Leave out what has nothing to do with the question. " + length, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    notice($"Part {i + 1} of {parts.Count} took too long ({clock.Elapsed.TotalSeconds:0} s in all); the answer comes without it{(i + 1 < parts.Count ? " and the others" : "")}.");
                    break;
                }

                // A slow server: what is read by now has to do, and the rest is only named.
                if (clock.Elapsed.TotalSeconds * (i + 2) / (i + 1) > PartsTimeLimit.TotalSeconds) end = i + 1;
                if (clock.Elapsed > NoticeAfter) notice($"Read part {i + 1} of {parts.Count} ({clock.Elapsed.TotalSeconds:0} s){(end < parts.Count ? "; this takes long, so the answer comes without the others" : "")}.");
                if (string.IsNullOrWhiteSpace(answer)) continue;
                _context.Stats.Count(AgentStats.RequestFlowParts);
                if (notes.Length > 0) notes.Append('\n');
                notes.Append(Cut(answer!.Trim(), maxTokens));
            }

            return notes.ToString();
        }

        /// <summary>The first lines of a text that have no more than so many tokens.</summary>
        static string Cut(string text, int maxTokens)
        {
            var sb = new StringBuilder();
            foreach (var line in text.Split('\n'))
            {
                if ((maxTokens -= TokenEstimator.Estimate(line) + 1) < 0) break;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line.TrimEnd('\r'));
            }

            return sb.ToString();
        }

        /// <summary>About a fifth of the window: the answer needs room, and so do the files the model reads itself.</summary>
        internal static int Budget(int contextWindow) => Math.Max(1000, Math.Min(10_000, contextWindow / 5));

        bool MayRead(string file) => _context.Permissions.Evaluate("read", _context.Display(file)) == PermissionEffect.Allow;

        /// <summary>The members the request names; of a type or file it names, the ones other code can call.</summary>
        void FindStarts(string request, Work work)
        {
            var graph = work.Graph;
            var starts = new List<CallGraph.Member>();
            var types = new List<string>();
            var words = new List<string>();
            var (files, names) = RequestLocator.Extract(request);
            files.AddRange(Mention.Matches(request).Cast<Match>().Select(m => m.Groups["path"].Value).Where(SyntaxChecker.IsCSharp));
            foreach (var (name, sure) in names)
            {
                var parts = name.Split('.');
                var last = parts[parts.Length - 1];
                if (parts.Length > 1 && graph.Find(parts[parts.Length - 2], last) is { } exact) starts.Add(exact);
                else if (graph.Types(last).Count > 0) types.Add(last);
                else if (parts.Length == 1 && sure && graph.Named(last).ToList() is { Count: > 0 and <= 2 } named) starts.AddRange(named);
                else if (parts.Length == 1 && sure) words.Add(last);
            }

            // "What does Place of OrderService do", "OrderService의 Place 메서드": the two belong together.
            foreach (var type in types.ToList())
            {
                var members = names.Where(n => !n.Name.Contains(".") && n.Name != type).Select(n => graph.Find(type, n.Name)).Where(m => m is not null).Select(m => m!).ToList();
                if (members.Count == 0) continue;
                starts.AddRange(members);
                types.Remove(type);
            }

            foreach (var file in files.Take(4))
            {
                var wanted = "/" + PathUtil.ToSlash(file).TrimStart('.', '/');
                var found = work.Sources.Where(f => ("/" + PathUtil.ToSlash(_context.Display(f))).EndsWith(wanted, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
                if (found.Count == 1) types.AddRange(_index.Entries(found[0]).Where(e => e.IsType && e.Kind is not ("enum" or "delegate" or "extension")).Select(e => e.Name).Take(3));
            }

            var said = new HashSet<string>(Regex.Matches(request, "[A-Za-z][A-Za-z0-9]+").Cast<Match>().Select(m => m.Value), StringComparer.OrdinalIgnoreCase); // "PLC" tells PLC_READY from OPC_READY
            foreach (var word in words.Where(w => !starts.Any(s => s.Name == w)).Take(3)) starts.AddRange(About(word, said, types, work));
            work.Starts = starts.Distinct().Take(MaxStarts).ToList();
            work.Ends = WayTo.Ends(request).Where(e => !names.Any(n => n.Name.Split('.').Contains(e, StringComparer.OrdinalIgnoreCase) && n.Sure)).ToList();
            SetTypes(types, work);
            work.Words = said.Where(w => w.Length >= 4 && !types.Contains(w, StringComparer.OrdinalIgnoreCase) && !work.Starts.Any(s => s.Type.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        }

        /// <summary>
        /// The methods for a name that is none of a type or a method: a tag, a message, a command, a column. "ORDER_READY" is taken by a
        /// method On_ORDER_READY, or is a constant or a text that some methods use.
        /// </summary>
        IEnumerable<CallGraph.Member> About(string word, HashSet<string> said, List<string> types, Work work)
        {
            const int Max = 3;
            var graph = work.Graph;
            var part = new Regex("(?:^|_)" + Regex.Escape(word) + "(?<end>$|_)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            var named = graph.Methods.Select(m => (Member: m, Match: part.Match(m.Name))).Where(m => m.Match.Success).ToList();
            if (named.Any(m => m.Match.Groups["end"].Length == 0)) named.RemoveAll(m => m.Match.Groups["end"].Length > 0); // the one for this name, not for longer ones

            // Of a method and those that override it, the first one tells about all.
            var first = named.GroupBy(m => m.Member.Name).Select(g => g.OrderByDescending(m => types.Contains(m.Member.Type)).ThenByDescending(m => graph.Derived(m.Member.Type).Count).First().Member)
                .OrderByDescending(m => types.Contains(m.Type)).ThenByDescending(m => m.Name.Split('_').Count(p => p.Length > 1 && said.Contains(p))).ThenBy(m => m.Name.Length).ThenBy(m => m.File, StringComparer.OrdinalIgnoreCase).Take(Max).ToList();
            if (first.Count > 0) return first;

            var used = new List<CallGraph.Member>();
            var whole = new Regex(@"(?<!\w)" + Regex.Escape(word) + @"(?!\w)", RegexOptions.CultureInvariant);
            foreach (var file in graph.Sources)
            {
                if (used.Count > 20) break;
                var lines = Lines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].IndexOf(word, StringComparison.Ordinal) >= 0 && whole.IsMatch(lines[i]) && graph.Around(file, i + 1) is { } around && around.Parts[0].Entry.Kind == "method") used.Add(around);
                }
            }

            return used.GroupBy(m => m).OrderByDescending(g => types.Contains(g.Key.Type)).ThenByDescending(g => g.Count()).Select(g => g.Key).Take(Max);
        }

        static void SetTypes(IEnumerable<string> types, Work work)
        {
            var graph = work.Graph;
            work.Types = types.Distinct().Take(MaxPicked).ToList();
            int each = Math.Max(2, MaxStarts / Math.Max(1, work.Types.Count));
            foreach (var type in work.Types)
            {
                var members = graph.MembersOf(type).Where(m => m.Name != ".ctor" && (m.Parts[0].Entry.Kind == "method" || graph.StepsOf(m).Count > 0)).ToList();

                // Of a class with a hundred methods, those that events, timers and other classes start are where things begin.
                int Begins(CallGraph.Member m) => members.Count <= each ? 0 : graph.CallersOf(m, CancellationToken.None).Any(p => p.How is not null) ? 2 : graph.CallersOf(m, CancellationToken.None).Any(p => p.In?.Type != type) ? 1 : 0;
                work.Starts.AddRange(members.OrderByDescending(m => Begins(m) == 2 ? graph.Reach(m) : 0).ThenByDescending(Visible).ThenByDescending(Begins).ThenByDescending(m => Math.Min(3, graph.StepsOf(m).Count))
                    .ThenBy(m => m.File, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Line).Take(each));
            }

            work.Starts = work.Starts.Distinct().Take(MaxStarts).ToList();
        }

        static bool Visible(CallGraph.Member member) => !member.Parts[0].Entry.Signature.Contains("private ") && Regex.IsMatch(member.Parts[0].Entry.Signature, @"\b(?:public|internal|protected)\b");

        string At(string file, int line) => $"{_context.Display(file)}:{line}";

        /// <summary>The elements of the view of a code-behind file that name the method as their handler.</summary>
        string? InXaml(CallGraph.Member member)
        {
            if (!member.File.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase)) return null;
            var view = member.File.Substring(0, member.File.Length - 3);
            if (!File.Exists(view) || !MayRead(view)) return null;
            var lines = TextFile.Read(view).Text.Split('\n');
            var handler = new Regex(@"(?<event>[\w.]+)\s*=\s*""" + Regex.Escape(member.Name) + "\"", RegexOptions.CultureInvariant);
            var found = Enumerable.Range(0, lines.Length).Select(i => (Line: i + 1, Match: handler.Match(lines[i]))).Where(l => l.Match.Success).Take(3).ToList();
            return found.Count == 0 ? null : string.Join(", ", found.Select(f => $"{f.Match.Groups["event"].Value} in {At(view, f.Line)}"));
        }

        /// <summary>The code of the starts, then of what they lead to, nearest first, as long as there is room; of a long method its branches.</summary>
        string Code(Work work, List<CallGraph.Member> order, int maxTokens, List<(string File, int First, int Last)> shown, CancellationToken cancellationToken)
        {
            var graph = work.Graph;
            var sb = new StringBuilder();
            int left = maxTokens, skeletons = 0;

            // A class that is asked about is shown whole when it is not long: its fields say what it works with.
            foreach (var type in work.Types)
            {
                foreach (var (file, entry) in graph.Types(type).Take(2)) if (entry.EndLine - entry.Line < MaxBlockLines) Show(file, entry.Line, entry.EndLine);
            }

            foreach (var member in order.OrderBy(m => graph.IsUsual(m, cancellationToken) && !work.Starts.Contains(m) && !work.Over.Contains(m)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var (file, entry) in member.Parts.Take(3))
                {
                    if (entry.EndLine - entry.Line < MaxBlockLines) Show(file, entry.Line, entry.EndLine);
                    // The long part is often a private method that the one asked about calls.
                    else if (work.Starts.Any(s => s.Type == member.Type) && skeletons++ < 2) ShowBranches(member, file, entry);
                }
            }

            return sb.ToString().TrimEnd();

            void Show(string file, int first, int last)
            {
                if (shown.Any(s => PathUtil.Comparer.Equals(s.File, file) && s.First <= first && s.Last >= last) || _context.Tracker.IsShown(file)) return;
                var lines = Lines(file);
                last = Math.Min(last, lines.Length);
                var block = new StringBuilder($"{_context.Display(file)} (lines {first}-{last})\n");
                for (int i = first; i <= last; i++) block.Append($"{i,5}| ").Append(Short(lines[i - 1])).Append('\n');
                if (Take(block)) shown.Add((file, first, last));
            }

            // Not counted as shown: what is between the branches was not seen.
            void ShowBranches(CallGraph.Member member, string file, SymbolIndex.Entry entry)
            {
                var calls = graph.StepsOf(member).Select(s => s.Line).ToList();
                var lines = CodeSkeleton.Of(string.Join("\n", Lines(file)), entry.Line, entry.EndLine, calls, MaxSkeletonLines, Math.Min(140, _context.Limits.LineMaxChars));
                Take(new StringBuilder($"{_context.Display(file)} (lines {entry.Line}-{entry.EndLine}, {entry.EndLine - entry.Line + 1} lines: only its branches and calls; read the lines you need with offset and limit)\n").Append(lines));
            }

            bool Take(StringBuilder block)
            {
                int cost = TokenEstimator.Estimate(block.ToString());
                if (cost > left) return false; // a shorter one may still fit
                left -= cost;
                sb.Append(block);
                return true;
            }
        }

        /// <summary>
        /// The code of some methods, each with its part of the room; of a longer one its beginning and the lines asked for. What is given
        /// out counts as shown.
        /// </summary>
        /// <param name="asked">The lines of a file that something was said about.</param>
        internal string CodeOf(IReadOnlyList<(string File, SymbolIndex.Entry Entry)> methods, int maxTokens, Func<string, IEnumerable<int>>? asked = null)
        {
            const int least = 60; // tokens: with less, the lines say nothing
            var sb = new StringBuilder();
            for (int i = 0; i < methods.Count; i++)
            {
                var (file, entry) = methods[i];
                int room = maxTokens / (methods.Count - i);
                if (room < least) break;
                var lines = Lines(file);
                int last = Math.Min(entry.EndLine, lines.Length), used = 0;
                var taken = new SortedSet<int>();
                string Text(int line) => $"{line,5}| {Short(lines[line - 1])}\n";
                bool Take(int line, int most)
                {
                    if (taken.Contains(line)) return true;
                    int cost = TokenEstimator.Estimate(Text(line));
                    if (used + cost > most) return false;
                    used += cost;
                    return taken.Add(line);
                }

                bool FromTheTop(int most)
                {
                    for (int line = entry.Line; line <= last; line++) if (!Take(line, most)) return false;
                    return true;
                }

                var wanted = asked?.Invoke(file).Where(l => l > entry.Line && l <= last).Distinct().OrderBy(l => l).ToList() ?? new List<int>();
                if (wanted.Count == 0 || Enumerable.Range(entry.Line, last - entry.Line + 1).Sum(l => TokenEstimator.Estimate(Text(l))) <= room)
                {
                    FromTheTop(room);
                }
                else
                {
                    FromTheTop(room / 3);
                    for (int away = 0; away <= last - entry.Line; away++)
                    {
                        if (!wanted.SelectMany(l => away == 0 ? new[] { l } : new[] { l - away, l + away }).Where(l => l >= entry.Line && l <= last).All(l => Take(l, room))) break;
                    }
                }

                if (used == 0) continue;
                var parts = new List<(int First, int Last)>();
                foreach (int line in taken)
                {
                    if (parts.Count > 0 && parts[parts.Count - 1].Last == line - 1) parts[parts.Count - 1] = (parts[parts.Count - 1].First, line);
                    else parts.Add((line, line));
                }

                sb.Append($"{_context.Display(file)} (lines {string.Join(", ", parts.Select(p => p.First == p.Last ? p.First.ToString() : $"{p.First}-{p.Last}"))}{(taken.Count <= last - entry.Line ? $" of {entry.Line}-{last}" : "")})\n")
                    .Append(string.Join("  ...\n", parts.Select(p => string.Concat(Enumerable.Range(p.First, p.Last - p.First + 1).Select(Text)))));
                maxTokens -= used;
                _shown.AddRange(parts.Select(p => (file, p.First, p.Last)));
            }

            return sb.ToString().TrimEnd();
        }

        static string[] Lines(string file) => TextFile.Read(file).Text.Replace("\r\n", "\n").Split('\n');

        string Short(string line) => line.Length > _context.Limits.LineMaxChars ? line.Substring(0, _context.Limits.LineMaxChars) + " ..." : line;

        /// <summary>Where the setting keys of the shown code get their values: other C# files that have them, and configuration files.</summary>
        IEnumerable<string> Settings(List<(string File, int First, int Last)> shown, List<string> all, List<string> sources, CancellationToken cancellationToken)
        {
            var keys = shown.SelectMany(s => _index.Calls(s.File).Keys.Where(k => k.Line >= s.First && k.Line <= s.Last).Select(k => k.Key)).Distinct(StringComparer.Ordinal).Take(MaxKeys).ToList();
            if (keys.Count == 0) yield break;
            var configs = all.Where(f => ConfigFiles.Contains(Path.GetExtension(f)) && MayRead(f)).Take(200).ToList();
            foreach (var key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool part = !char.IsLetterOrDigit(key[key.Length - 1]);
                var places = sources.Where(f => !RequestMap.IsAside(_context.Display(f)))
                    .SelectMany(f => _index.Calls(f).Keys.Where(k => (part ? k.Key.StartsWith(key, StringComparison.OrdinalIgnoreCase) && k.Key.Length > key.Length : k.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) &&
                        !shown.Any(s => PathUtil.Comparer.Equals(s.File, f) && k.Line >= s.First && k.Line <= s.Last)).Select(k => (File: f, k.Line)))
                    .Concat(configs.SelectMany(f => InConfig(f, key)))
                    .Take(6).Select(p => $"{At(p.File, p.Line)} `{Line(p.File, p.Line)}`").ToList();
                if (places.Count > 0) yield return $"- the setting \"{key}\"{(part ? " + a value" : "")} is also in {string.Join(", ", places)}";
            }
        }

        static IEnumerable<(string File, int Line)> InConfig(string file, string key)
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > MaxConfigBytes) yield break;
            var lines = TextFile.Read(file).Text.Split('\n');

            // "Mail:Host" is "Host" below "Mail" in JSON.
            var names = key.TrimEnd('.', ':').Split('.', ':').Select(n => new Regex("\"" + Regex.Escape(n) + "\"\\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToList();
            int below = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                if (below < names.Count - 1 && names[below].IsMatch(lines[i])) below++;
                if (lines[i].IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0 || (below > 0 && below == names.Count - 1 && names[below].IsMatch(lines[i]))) yield return (file, i + 1);
            }
        }

        static string Line(string file, int line)
        {
            var text = TextFile.Read(file).Text.Split('\n')[line - 1].Trim();
            if (Secret.IsMatch(text)) return "(its value is not shown here)";
            return text.Length > 120 ? text.Substring(0, 120) + "..." : text;
        }
    }
}
