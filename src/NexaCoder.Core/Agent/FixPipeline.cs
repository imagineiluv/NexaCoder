using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>A C# file a request may be about.</summary>
    /// <param name="Path">Relative, with '/'.</param>
    /// <param name="Summary">Its types with their main members, on one line.</param>
    /// <param name="Named">The request names it, or something it declares or says.</param>
    public sealed record CodeFile(string Path, string Summary, IReadOnlyList<string> Types, bool Named);

    /// <summary>A declaration; <paramref name="Name"/> with its types, as in "OrderService.Total".</summary>
    public sealed record CodeMember(string Path, string Name, string Kind, string Signature, int Line, int EndLine)
    {
        public bool IsType => Kind is "class" or "struct" or "interface" or "record" or "record struct" or "enum" or "delegate" or "extension";
    }

    /// <summary>What is declared where in the repository.</summary>
    public interface ICodeMap
    {
        /// <summary>The C# files that may be read, those closest to the request first.</summary>
        /// <param name="sure">Files known to have to do with it (full paths).</param>
        IReadOnlyList<CodeFile> Files(string request, IReadOnlyCollection<string> sure, CancellationToken cancellationToken);

        /// <summary>The declarations of a file that <see cref="Files"/> returned, in order.</summary>
        IReadOnlyList<CodeMember> Members(string path);

        /// <summary>The declarations with this name, as "Total", "OrderService.Total" or "OrderService".</summary>
        IReadOnlyList<CodeMember> Find(string name);

        /// <summary>The types with exactly these names, in the order of the names.</summary>
        IReadOnlyList<CodeMember> Types(IReadOnlyList<string> names);

        /// <summary>
        /// The members that set a property or field with one of these names, in the order of the names. Not tests, and not code
        /// that only fills a new object, unless nothing else sets it.
        /// </summary>
        /// <param name="isTest">Whether a file (relative path) is a test.</param>
        IReadOnlyList<(string Name, CodeMember Member)> Setters(IReadOnlyList<string> names, Func<string, bool> isTest);

        /// <summary>The classes with tests in these files, in their order.</summary>
        IReadOnlyList<TestClass> TestClasses(IReadOnlyList<CodeFile> files);

        /// <summary>The file of a test class, or as much of it as fits: how it starts, its helpers, some tests.</summary>
        string Excerpt(TestClass test, int tokens);

        /// <summary>The new test in a model's answer, ready to go into the class; null with what is wrong with it.</summary>
        (NewTest? Test, string Problem) ReadTest(TestClass target, string answer);

        /// <summary>
        /// When a test failed at an assertion with steps still to come after it: that assertion, and the first step the test did
        /// not get to. Null when nothing but assertions follow, or the line is not in the test.
        /// </summary>
        /// <param name="line">A line of the file the test failed at.</param>
        (string Failed, string Next)? NotReached(TestClass target, NewTest test, int line);
    }

    /// <summary>
    /// Fixes a bug in fixed steps (agent.pipeline), as Agentless does: which files, which members, a test that fails because of
    /// it, what change, then build and tests. NexaCoder takes the steps; the model only answers one narrow question in each, so it needs no skill in choosing
    /// tools. Every try starts from the original code. What comes out goes on in the ordinary loop: with the change made and
    /// checked the model only has to say what it did, without one it goes on as usual from the code that was read.
    /// </summary>
    public sealed partial class FixPipeline
    {
        /// <summary>Changes that are tried before the ordinary loop takes over.</summary>
        internal const int MaxTries = 3;

        /// <summary>How often the model may ask for other code instead.</summary>
        const int MaxMore = 3;

        /// <summary>How many answers that could not be used are not counted as a try.</summary>
        const int MaxSlips = 2;

        /// <summary>The model calls this takes at most.</summary>
        internal const int MaxSteps = MaxTries + MaxSlips + MaxMore + MaxTests + 4;

        const int MaxFiles = 4;
        const int MaxMembers = 8;
        const int MaxListed = 20;
        const int MaxSetters = 4;
        const int MaxEvidenceChars = 2500;
        const int MaxRulesChars = 4000;

        static readonly Regex TypeName = new(@"(?<![\w.])[A-Z]\w*", RegexOptions.CultureInvariant);
        static readonly Regex AnyName = new(@"(?<![A-Za-z0-9_])[A-Z][A-Za-z0-9_]*", RegexOptions.CultureInvariant);
        static readonly Regex QuotedName = new(@"['‘""](?<name>[A-Z]\w*)", RegexOptions.CultureInvariant);

        // "OrderServiceTests가", "the tests fail"; not "the latest".
        static readonly Regex AboutTests = new(@"테스트|(?<![A-Za-z])[Tt]ests?(?![A-Za-z])|[a-z0-9]Tests?(?![a-z])", RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        readonly ICodeMap _map;
        readonly Func<string>? _rules;

        /// <param name="rules">The repository's instructions (AGENTS.md).</param>
        public FixPipeline(ToolContext context, ICodeMap map, Func<string>? rules = null)
        {
            _context = context;
            _map = map;
            _rules = rules;
        }

        /// <summary>agent.pipeline: "off" or "bugfix"; null when it is neither.</summary>
        public static string? Mode(NexaConfig config) => (config.Agent.Pipeline ?? "").Trim().ToLowerInvariant() switch
        {
            "" or "off" => "off",
            "bugfix" => "bugfix",
            _ => null,
        };

        internal static bool Fits(string request) => Recipes.KindOf(request) == Recipes.Bug;

        /// <param name="execute">Runs a tool as if the model had called it.</param>
        internal Run Start(string request, string? attachments, ILlmClient llm, LlmOptions options, AgentSession session, Func<ToolCall, Task<ToolResult>> execute, IAgentObserver observer) =>
            new(this, request, attachments, llm, options, session, execute, observer);

        /// <summary>The steps for one request.</summary>
        internal sealed partial class Run
        {
            readonly FixPipeline _p;
            readonly string _request;
            readonly string? _attachments;
            readonly ILlmClient _llm;
            readonly LlmOptions _options;
            readonly AgentSession _session;
            readonly Func<ToolCall, Task<ToolResult>> _execute;
            readonly IAgentObserver _observer;
            readonly string _before;
            int _codeTokens;

            readonly List<ChatMessage> _messages = new();
            readonly List<Place> _places = new();
            readonly HashSet<string> _read = new(PathUtil.Comparer);
            readonly List<(string Tried, string Result)> _tries = new();
            (string Answer, string Why)? _slip;
            int _slips;
            bool _settersShown;
            string _evidence = "";
            string _cause = "";
            string _hint = "";
            IReadOnlyList<CodeFile> _files = Array.Empty<CodeFile>();
            readonly List<string> _typesInErrors = new();
            readonly List<(string Name, CodeMember Member)> _causalWriters = new();
            readonly Dictionary<string, IReadOnlyList<(string Name, CodeMember Member)>> _setterCache = new(StringComparer.Ordinal);
            string CausalHint => _causalWriters.Count == 0 ? "" :
                "State writers to investigate (candidates, not established causes): " +
                string.Join(", ", _causalWriters.Select(w => $"{w.Member.Name} (sets {w.Name})")) +
                ". Follow the state-changing operation and its event handlers before changing the code that merely reads the value.";
            HashSet<string>? _failedBefore;
            IReadOnlyList<TestCaseResult> _initialFailures = Array.Empty<TestCaseResult>();
            readonly Dictionary<string, string?> _originalTestHashes = new(PathUtil.Comparer);
            bool _originalSourcesKnown;
            string _checked = "";
            bool _passed;
            bool _regressionsPassed;
            bool NeedsRegression => _test is not null || _initialFailures.Count > 0;

            /// <summary>Lines of a file to show; End 0: all of it.</summary>
            sealed record Place(string Path, int Start, int End);

            public Run(FixPipeline pipeline, string request, string? attachments, ILlmClient llm, LlmOptions options, AgentSession session, Func<ToolCall, Task<ToolResult>> execute, IAgentObserver observer)
            {
                _p = pipeline;
                _request = request.Trim();
                _attachments = attachments;
                _llm = llm;
                _options = options;
                _session = session;
                _execute = execute;
                _observer = observer;
                _before = LastExchange(session);
                _codeTokens = Math.Max(1000, Math.Min(8000, options.ContextWindow / 4));
            }

            /// <summary>The change is made, and nothing that ran says it is wrong.</summary>
            public bool Finished { get; private set; }

            /// <summary>Model calls so far.</summary>
            public int Steps { get; private set; }

            /// <summary>
            /// What goes into the conversation after the request: the calls that led to the change with their results, as if the model
            /// had made them, and a note that it is made. Not finished: what was read, and a note of what was tried.
            /// </summary>
            public IReadOnlyList<ChatMessage> Messages => _messages;

            ToolContext Context => _p._context;

            bool Checks => !string.Equals((Context.Config.Build.Verify ?? "").Trim(), "off", StringComparison.OrdinalIgnoreCase);

            public async Task ExecuteAsync(CancellationToken cancellationToken)
            {
                Context.Stats.Count(AgentStats.PipelineStarted);
                _observer.OnNotice("Fixing this in fixed steps: find the place, change it, check it (agent.pipeline).");
                bool found = await FindAsync(cancellationToken);
                if (found)
                {
                    await GatherCausalWritersAsync(cancellationToken);
                    await ReproduceAsync(cancellationToken);
                }
                if (found && await ChangeAsync(cancellationToken))
                {
                    Finished = true;
                    Context.Stats.Count(AgentStats.PipelineFinished);
                    // A message of its own: Gemini refuses calls it did not make itself (they have no thought signature), but only
                    // looks at those after the last user message.
                    bool proven = NeedsRegression ? _reproducerPassed && _regressionsPassed : !_passed || _evidence.Length > 0;
                    _messages.Add(ChatMessage.User("[note] The change is made. " + _checked + (proven
                        ? "If the request asks for nothing else, give your final answer now: the cause, what was changed, and how it was checked."
                        : (NeedsRegression ? "The original failing case and independent regression checks have not both been verified green on this change; do not claim the bug is fixed. " : "But no test shows the bug, and they passed with it too: nothing proves yet that this was the cause. ") + "Before you answer, look at the code that sets what the request is about. " +
                          "When the cause is there, correct the change. Then give your answer: what was changed and what was not verified."), MessageKind.Note));
                    return;
                }

                if (_places.Count == 0 && _test is null) _messages.Clear();
                else
                {
                    Shown();
                    _messages.Add(ChatMessage.User("[note] " + Describe(), MessageKind.Note));
                }

                _observer.OnNotice("The fixed steps did not get it done; going on without them.");
            }

            // ---- Where ----

            async Task<bool> FindAsync(CancellationToken cancellationToken)
            {
                var sure = await FailingTestsAsync(cancellationToken);
                var files = await Task.Run(() => _p._map.Files(_request, sure, cancellationToken), cancellationToken);
                if (files.Count == 0) return false;
                int room = Math.Max(1000, Math.Min(6000, _options.ContextWindow / 5));
                if (sure.Count == 0 && !files.Any(f => f.Named) && TokenEstimator.Estimate(string.Join("\n", files.Select(f => f.Path + f.Summary))) > room)
                {
                    // Too many to show, and the request names none of them. Often it is not in English, as the code is.
                    var words = await AskAsync("You translate a bug report into the names a C# programmer would use in the code.",
                        About() + "\n\nWhich words are likely in the names of the types and members this is about? Give 3 to 8 English words, the most specific first.",
                        "words", cancellationToken);
                    if (words.Count > 0) files = await Task.Run(() => _p._map.Files(_request + "\n" + string.Join(" ", words), sure, cancellationToken), cancellationToken);
                }

                var chosen = await ChooseFilesAsync(files, room, cancellationToken);
                if (chosen.Count == 0) return false;
                _files = files;
                return await ChooseMembersAsync(chosen, cancellationToken) && await ReadAsync(cancellationToken);
            }

            /// <summary>Runs the tests when the request is about them. Returns the files their failures point at.</summary>
            async Task<IReadOnlyCollection<string>> FailingTestsAsync(CancellationToken cancellationToken)
            {
                if (!Checks || !AboutTests.IsMatch(_request)) return Array.Empty<string>();
                var files = await Task.Run(() => _p._map.Files(_request, Array.Empty<string>(), cancellationToken), cancellationToken);
                var testClass = files.Where(f => f.Named && BugReproduction.IsTestFile(f.Path)).SelectMany(f => f.Types)
                    .FirstOrDefault(t => _request.IndexOf(t, StringComparison.Ordinal) >= 0);
                var report = await CheckAsync("test", testClass);
                if (report is { Outcome: CheckOutcome.Failed, OnlySetupErrors: false, Tests: null })
                {
                    _evidence = "The code does not build now:\n" + Clip(report.Text, MaxEvidenceChars);
                    return report.Diagnostics.Where(d => d.IsError && d.File is not null && PathUtil.IsUnder(Context.Root, d.File)).Select(d => Path.GetFullPath(d.File!)).Distinct(PathUtil.Comparer).Take(MaxFiles).ToList();
                }

                if (report?.Tests is not { Failures: { Count: > 0 } failures })
                {
                    if (report is { Outcome: CheckOutcome.Passed }) _failedBefore = new HashSet<string>(StringComparer.Ordinal);
                    else DropLastCall();
                    return Array.Empty<string>();
                }

                _failedBefore = new HashSet<string>(failures.Select(f => f.Name), StringComparer.Ordinal);
                _initialFailures = failures.ToArray();
                // Keep the observed test sources unchanged; a green result after changing the original test
                // cannot prove the same failure was corrected. The stack trace gives the source when available.
                _originalSourcesKnown = failures.All(f => !string.IsNullOrWhiteSpace(f.Source) &&
                    report.Tests!.Cases.Count(c => c.SameCase(f)) == 1);
                foreach (var failure in failures)
                {
                    var sourceFrames = BuildRunner.Frames(failure.StackTrace, Context.Root)
                        .Where(f => BugReproduction.IsTestFile(Context.Display(f.Path))).ToList();
                    if (sourceFrames.Count == 0) _originalSourcesKnown = false;
                    foreach (var frame in sourceFrames) _originalTestHashes[frame.Path] = BackupStore.Hash(frame.Path);
                }
                _evidence = "The tests, as they are now:\n" + Clip(report.Text, MaxEvidenceChars);
                var frames = failures.Take(3).SelectMany(f => BuildRunner.Frames(f.StackTrace, Context.Root)).Take(MaxFiles).ToList();
                foreach (var (path, line) in frames)
                {
                    // The test itself says what is expected; its class is long.
                    var display = Context.Display(path);
                    var member = _p._map.Members(display).Where(m => !m.IsType && m.Line <= line && m.EndLine >= line).OrderBy(m => m.EndLine - m.Line).FirstOrDefault();
                    if (member is not null) _places.Add(new Place(display, member.Line, member.EndLine));
                }

                return frames.Select(f => f.Path).Distinct(PathUtil.Comparer).ToList();
            }

            async Task<List<string>> ChooseFilesAsync(IReadOnlyList<CodeFile> files, int room, CancellationToken cancellationToken)
            {
                if (files.Count <= 2) return files.Select(f => f.Path).ToList();
                var list = new StringBuilder();
                int used = 0, shown = 0;
                foreach (var f in files)
                {
                    var line = $"- {f.Path}: {f.Summary}\n";
                    if ((used += TokenEstimator.Estimate(line)) > room) break;
                    list.Append(line);
                    shown++;
                }

                var answer = await AskAsync("You find the place of a bug in a C# code base. You see which files there are, not their code.",
                    About() + $"\n\nFiles, those most likely first{(shown < files.Count ? $" ({files.Count - shown} more are not listed)" : "")}:\n{list}" +
                    $"\nWhich files hold the cause, or the code to read to find it? The most important first, at most {MaxFiles}, with their paths as listed.",
                    "files", cancellationToken);
                var chosen = answer.Select(a => Match(files, a)).Where(p => p is not null).Select(p => p!).Distinct(PathUtil.Comparer).Take(MaxFiles).ToList();
                return chosen.Count > 0 ? chosen : files.Where(f => f.Named).Take(MaxFiles - 1).Select(f => f.Path).ToList();
            }

            static string? Match(IReadOnlyList<CodeFile> files, string answer)
            {
                var wanted = "/" + PathUtil.ToSlash(answer.Trim().Trim('`', '"', '-', ' ')).TrimStart('.', '/');
                return files.FirstOrDefault(f => ("/" + f.Path).EndsWith(wanted, StringComparison.OrdinalIgnoreCase))?.Path
                       ?? files.FirstOrDefault(f => f.Types.Contains(wanted.Substring(1), StringComparer.OrdinalIgnoreCase))?.Path;
            }

            /// <summary>All of the files when they are short, or else the members the model picks from their outlines.</summary>
            async Task<bool> ChooseMembersAsync(List<string> files, CancellationToken cancellationToken)
            {
                var sizes = files.ToDictionary(f => f, f => TokenEstimator.Estimate(string.Join("\n", Lines(f))), PathUtil.Comparer);
                if (sizes.Values.Sum() + PlacesTokens() <= _codeTokens)
                {
                    foreach (var f in files) AddWhole(f);
                    return true;
                }

                var members = files.SelectMany(_p._map.Members).ToList();
                var list = new StringBuilder();
                foreach (var file in files)
                {
                    list.Append(file).Append('\n');
                    foreach (var m in _p._map.Members(file).Where(m => !IsState(m)))
                    {
                        if (TokenEstimator.Estimate(list.ToString()) > _codeTokens) break;
                        list.Append($"  {m.Name}: {m.Signature} (lines {m.Line}-{m.EndLine})\n");
                    }
                }

                var answer = await AskAsync("You find the place of a bug in a C# code base. You see what the files declare, not their code.",
                    About() + $"\n\n{list}\nWhich members hold the cause, or must be read to find it? The most important first, at most {MaxMembers}, as Type.Member.",
                    "members", cancellationToken);
                foreach (var name in answer.Take(MaxMembers))
                {
                    foreach (var m in members.Where(m => Named(m, name))) AddMember(m);
                }

                return _places.Any(p => files.Contains(p.Path, PathUtil.Comparer));
            }

            static bool IsState(CodeMember m) => m.Kind is "field" or "const" or "event";

            static bool Named(CodeMember m, string answer)
            {
                var name = answer.Trim().Trim('`', '"');
                int end = name.IndexOf('(');
                if (end > 0) name = name.Substring(0, end);
                name = name.Trim();
                return name.Length > 0 && (m.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || m.Name.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) ||
                                           name.EndsWith("." + m.Name, StringComparison.OrdinalIgnoreCase));
            }

            void AddWhole(string file)
            {
                _places.RemoveAll(p => PathUtil.Comparer.Equals(p.Path, file));
                _places.Add(new Place(file, 1, 0));
            }

            /// <summary>Adds all of a file, or as many of its members as there is room for.</summary>
            void AddFile(string file)
            {
                var before = _places.ToList();
                AddWhole(file);
                if (PlacesTokens() <= _codeTokens) return;
                _places.Clear();
                _places.AddRange(before);
                foreach (var m in _p._map.Members(file).Where(m => !m.IsType && !IsState(m))) AddMember(m);
            }

            /// <summary>Adds a member with the state it works on, as far as there is room; a type when all of it fits.</summary>
            void AddMember(CodeMember member)
            {
                if (_places.Any(p => PathUtil.Comparer.Equals(p.Path, member.Path) && (p.End == 0 || (p.Start <= member.Line && p.End >= member.EndLine)))) return;
                Add(new Place(member.Path, member.Line, member.EndLine));
                int dot = member.Name.LastIndexOf('.');
                if (member.IsType || dot < 0) return;
                var type = member.Name.Substring(0, dot + 1);
                foreach (var m in _p._map.Members(member.Path).Where(m => (IsState(m) || (m.Kind == "ctor" && m.EndLine - m.Line < 20)) && m.Name.StartsWith(type, StringComparison.Ordinal) && m.Name.IndexOf('.', type.Length) < 0))
                {
                    Add(new Place(member.Path, m.Line, m.EndLine));
                }
            }

            void Add(Place place)
            {
                if (_places.Any(p => PathUtil.Comparer.Equals(p.Path, place.Path) && p.Start <= place.Start && p.End >= place.End)) return;
                _places.Add(place);
                if (PlacesTokens() > _codeTokens) _places.Remove(place);
            }

            int PlacesTokens() => _places.Sum(p => TokenEstimator.Estimate(string.Join("\n", Slice(p))));

            IReadOnlyList<string> Lines(string path)
            {
                try
                {
                    return TextFile.SplitLines(TextFile.Read(Context.ResolvePath(path)).Text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Array.Empty<string>();
                }
            }

            IEnumerable<string> Slice(Place p) => p.End == 0 ? Lines(p.Path) : Lines(p.Path).Skip(p.Start - 1).Take(p.End - p.Start + 1);

            /// <summary>The places in the order of the files, those close to each other as one.</summary>
            List<Place> Merged()
            {
                var result = new List<Place>();
                foreach (var file in _places.GroupBy(p => p.Path, PathUtil.Comparer))
                {
                    foreach (var p in file.OrderBy(p => p.Start))
                    {
                        int last = result.Count - 1;
                        if (last >= 0 && result[last].Path == p.Path && (result[last].End == 0 || p.Start <= result[last].End + 4)) result[last] = result[last] with { End = p.End == 0 || result[last].End == 0 ? 0 : Math.Max(result[last].End, p.End) };
                        else result.Add(p);
                    }
                }

                return result;
            }

            /// <summary>Reads what was found with the read tool: a rule may forbid it, and an edit needs it.</summary>
            async Task<bool> ReadAsync(CancellationToken cancellationToken)
            {
                foreach (var p in Merged().Where(p => _read.Add(p.Path) || p.End != 0))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var args = new JsonObject { ["path"] = p.Path };
                    if (p.End != 0)
                    {
                        args["offset"] = p.Start;
                        args["limit"] = p.End - p.Start + 1;

                        // These lines were chosen: not all of a short file, which is what a first read shows.
                        Context.Tracker.Record(Context.ResolvePath(p.Path));
                        Context.Tracker.Shown(Context.ResolvePath(p.Path));
                    }

                    if (AlreadyRead(args) || !(await CallAsync("read", args)).IsError) continue;
                    Context.Tracker.Forget(Context.ResolvePath(p.Path));
                    _places.RemoveAll(x => PathUtil.Comparer.Equals(x.Path, p.Path));
                    DropLastCall();
                }

                return _places.Count > 0;
            }

            bool AlreadyRead(JsonObject args)
            {
                var text = args.ToJsonString();
                return _messages.Any(m => m.ToolCalls is { } calls && calls.Any(c => c.Name == "read" && c.Arguments == text));
            }

            // ---- What ----

            async Task<bool> ChangeAsync(CancellationToken cancellationToken)
            {
                _observer.OnNotice("Looking at " + string.Join(", ", Merged().Select(p => p.End == 0 ? p.Path : $"{p.Path}:{p.Start}-{p.End}").Take(8)));
                int more = 0, unanswered = 0;
                string problem = "";
                while (_tries.Count < MaxTries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Steps++;
                    Shown();
                    var text = await InternalQuery.AskTextAsync(_llm, _session, ChangeRules, ChangeQuestion(more < MaxMore), cancellationToken, why => problem = why, thinkLess: unanswered > 0);
                    if (text is null)
                    {
                        // Often it thought until there was no room for the answer: less of that the next time.
                        if (++unanswered < 2) continue;
                        _observer.OnNotice("The model did not answer: " + problem);
                        return false;
                    }

                    _hint = "";
                    _slip = null;
                    var said = EditBlocks.Parse(text, _places.Select(p => p.Path).Distinct(PathUtil.Comparer).ToList());
                    var answer = Repaired(said);
                    if (answer.Edits.Count == 0 && answer.More.Count > 0 && more < MaxMore)
                    {
                        more++;
                        var before = _places.ToList();
                        foreach (var name in answer.More.Take(MaxMembers))
                        {
                            if (!name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            {
                                foreach (var m in _p._map.Find(name).Take(3)) AddMember(m);
                            }
                            else if (Match(_files, name) is { } file) AddFile(file);
                        }

                        if (!_places.SequenceEqual(before) && await ReadAsync(cancellationToken)) continue;
                        _hint = await NearAsync(answer.More.Take(MaxMembers).ToList(), cancellationToken);
                        continue;
                    }

                    if (answer.Edits.Count == 0)
                    {
                        Unusable(Clip(text, 600), said.Edits.Count == 0 ? "That was not a change in the form asked for." : "It puts back the lines it takes out, so it changes nothing.");
                        if (said.Edits.Count > 0) await ShowSettersAsync(said, cancellationToken);
                        continue;
                    }

                    _cause = answer.Cause;
                    if (await TryAsync(answer, cancellationToken)) return true;
                }

                return false;
            }

            /// <summary>
            /// The blocks that change something, each once. One whose FILE line is missing, or names a file without these lines,
            /// belongs to the file that has them.
            /// </summary>
            EditBlocks.Answer Repaired(EditBlocks.Answer answer) => answer with
            {
                Edits = answer.Edits.Where(e => e.Old != e.New).Select(e => e.Path is null || !Has(e.Path, e.Old) ? e with { Path = OnlyFileWith(e.Old) ?? e.Path } : e).Distinct().ToList(),
            };

            string? OnlyFileWith(string code)
            {
                var files = _places.Select(p => p.Path).Distinct(PathUtil.Comparer).Where(f => Has(f, code)).Take(2).ToList();
                return files.Count == 1 ? files[0] : null;
            }

            /// <summary>Whatever the indentation: the edit tool finds the lines then too.</summary>
            bool Has(string path, string code) => Trimmed(Lines(path)).IndexOf(Trimmed(code.Split('\n')), StringComparison.Ordinal) >= 0;

            static string Trimmed(IEnumerable<string> lines) => string.Join("\n", lines.Select(l => l.Trim()));

            /// <summary>An answer that changed nothing says nothing about the cause: it costs no try, unless it goes on like that.</summary>
            void Unusable(string answer, string why)
            {
                if (++_slips > MaxSlips) _tries.Add((answer, why));
                else _slip = (answer, why);
            }

            // Read concrete state writers before the first reproducer. A symptom may be observed by
            // a policy/getter, while the incorrect state was persisted earlier by a different lifecycle operation.
            static readonly Regex StateAccess = new(@"\.(?<name>[A-Za-z_]\w*)\b(?!\s*\()", RegexOptions.CultureInvariant);

            async Task GatherCausalWritersAsync(CancellationToken cancellationToken)
            {
                var selected = Merged().Where(p => !BugReproduction.IsTestFile(p.Path)).ToList();
                var mentions = AnyName.Matches(_request).Cast<Match>().Select(m => m.Value);
                var accesses = selected.SelectMany(p => StateAccess.Matches(string.Join("\n", Slice(p))).Cast<Match>())
                    .Select(m => m.Groups["name"].Value).Distinct(StringComparer.Ordinal)
                    .OrderByDescending(n => n.Length);
                // Bound work even for a large selected type. Bare field/property names declared in
                // the selected code are also candidates, after explicit/member-access names.
                var locals = selected.SelectMany(p => _p._map.Members(p.Path))
                    .Where(m => m.Kind is "property" or "field").Select(m => ShortName(m.Name));
                var names = mentions.Concat(accesses).Concat(locals).Distinct(StringComparer.Ordinal).Take(32).ToList();
                if (names.Count == 0) return;
                var setters = await FindSettersAsync(names, cancellationToken);
                var candidates = setters.Where(w => !_places.Any(p => Covers(p, w.Member))).ToList();
                if (candidates.Count == 0) return;

                // Reserve a small additional budget for the cause rather than exhausting the
                // ordinary edit/reproducer context with every setter in the repository.
                _codeTokens += _codeTokens / 4;
                _settersShown = true;
                // Include different files first, so one property with several routine writers
                // cannot crowd out a separate event/lifecycle handler.
                var diverse = candidates.GroupBy(w => w.Member.Path, PathUtil.Comparer).Select(g => g.First())
                    .Concat(candidates).Distinct();
                foreach (var writer in diverse)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_causalWriters.Count >= MaxSetters) break;
                    if (_places.Any(p => Covers(p, writer.Member))) continue;
                    AddMember(writer.Member);
                    if (_places.Any(p => Covers(p, writer.Member))) _causalWriters.Add(writer);
                }
                if (_causalWriters.Count == 0) return;
                await ReadAsync(cancellationToken);
                _causalWriters.RemoveAll(w => !_places.Any(p => Covers(p, w.Member)));
                if (_causalWriters.Count > 0) _observer.OnNotice(CausalHint);
            }

            async Task<IReadOnlyList<(string Name, CodeMember Member)>> FindSettersAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
            {
                var missing = names.Distinct(StringComparer.Ordinal).Where(n => !_setterCache.ContainsKey(n)).ToList();
                if (missing.Count > 0)
                {
                    var found = await Task.Run(() => _p._map.Setters(missing, BugReproduction.IsTestFile), cancellationToken);
                    foreach (var name in missing) _setterCache[name] = found.Where(w => w.Name == name).ToList();
                }
                return names.Distinct(StringComparer.Ordinal).SelectMany(n => _setterCache[n]).ToList();
            }

            /// <summary>
            /// The cause was another one. Often the answer names the value that is wrong, but the code that sets it was never shown:
            /// here it is.
            /// </summary>
            async Task ShowSettersAsync(EditBlocks.Answer answer, CancellationToken cancellationToken)
            {
                if (!_settersShown) _codeTokens += _codeTokens / 4; // the room may be used up by what was chosen first
                _settersShown = true;
                var added = new List<string>();

                // What the change itself names is only a guess at it, for when the cause names nothing.
                foreach (var text in new[] { answer.Cause, string.Join("\n", answer.Edits.Select(e => e.Old + "\n" + e.New)) })
                {
                    var names = AnyName.Matches(text).Cast<Match>().Select(m => m.Value).Distinct().ToList();
                    foreach (var (name, member) in await FindSettersAsync(names, cancellationToken))
                    {
                        if (added.Count == MaxSetters) break;
                        if (_places.Any(p => Covers(p, member))) continue;
                        AddMember(member);
                        if (_places.Any(p => Covers(p, member))) added.Add($"{member.Name} (sets {name})");
                    }

                    if (added.Count > 0) break;
                }

                if (added.Count == 0) return;
                await ReadAsync(cancellationToken);
                _observer.OnNotice("Showing what sets the values it is about: " + string.Join(", ", added));
                _hint = "New in the code above: " + string.Join(", ", added) + ". Is the cause there?";
            }

            static bool Covers(Place place, CodeMember member) =>
                PathUtil.Comparer.Equals(place.Path, member.Path) && (place.End == 0 || (place.Start <= member.Line && place.End >= member.EndLine));

            /// <summary>The model guessed names that are not there: what there is instead, for its next answer.</summary>
            async Task<string> NearAsync(IReadOnlyList<string> wanted, CancellationToken cancellationToken)
            {
                var files = await Task.Run(() => _p._map.Files(_request + "\n" + string.Join(" ", wanted), Array.Empty<string>(), cancellationToken), cancellationToken);
                var sb = new StringBuilder($"You asked for {string.Join(", ", wanted)}: there is no such code besides what is shown, or no room for it.");
                var others = files.Where(f => !_places.Any(p => p.End == 0 && PathUtil.Comparer.Equals(p.Path, f.Path))).Take(MaxListed).ToList();
                if (others.Count > 0) sb.Append(" Files that come closest, with what they declare:");
                foreach (var f in others) sb.Append($"\n- {f.Path}: {f.Summary}");
                return sb.ToString();
            }

            /// <summary>Makes one change and checks it; takes it back when it does not work.</summary>
            async Task<bool> TryAsync(EditBlocks.Answer answer, CancellationToken cancellationToken)
            {
                int start = Context.Backups.Count, messages = _messages.Count;
                var tried = EditBlocks.Write(answer);
                var (problem, slip) = await EditAsync(answer, cancellationToken);
                List<string>? failing = null;
                if (!slip) Context.Stats.Count(AgentStats.PipelineTries);
                if (!Checks) _checked = "It was not built or tested (build.verify is off). ";
                else if (problem is null) (problem, failing) = await ProblemAsync();
                if (problem is null) return true;

                _observer.OnNotice("This change did not work; taking it back.");
                if (WorseEdits.TakeBack(Context, start) is null && Context.Backups.Count > start)
                {
                    // Someone else changed a file meanwhile: what is there now is for the ordinary loop to sort out.
                    _checked = "The last check failed, as shown above. ";
                    return true;
                }

                _messages.RemoveRange(messages, _messages.Count - messages);
                if (failing is { Count: > 0 } && _failedBefore is null && !failing.Any(ShowsBug))
                {
                    // Tests that failed without the change too say nothing against it.
                    var report = await CheckAsync("test", string.Join("|", failing.Take(20).Select(n => "FullyQualifiedName~" + n.Split('(')[0].Trim())));
                    DropLastCall();
                    _failedBefore = new HashSet<string>(report?.Tests?.Failures.Select(f => f.Name) ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
                    if (failing.All(_failedBefore.Contains))
                    {
                        _checked = $"The build passed with it. {ShownBy}These tests fail with and without it: {string.Join(", ", failing.Take(5))}. Say so in your answer, or go on if the request is about them. ";
                        Shown();
                        if ((await EditAsync(answer, cancellationToken)).Problem is null)
                        {
                            _reproducerPassed = false;
                            _checked = $"The same edit was reapplied; these tests failed in the earlier runs with and without it: {string.Join(", ", failing.Take(5))}. Verify it again before claiming success. ";
                            return true;
                        }
                    }
                }

                if (slip) Unusable(tried, problem);
                else _tries.Add((tried, problem));
                if (failing is not null) await ShowSettersAsync(answer, cancellationToken);
                return false;
            }

            /// <summary>The model sees the files as they are now, also after a change was taken back: it may edit them.</summary>
            void Shown()
            {
                foreach (var full in _read.Select(p => Context.ResolvePath(p)).Where(File.Exists)) Context.Tracker.Record(full);
            }

            /// <summary>Null when all of it is made, or else why not; Slip: the blocks do not fit the code.</summary>
            async Task<(string? Problem, bool Slip)> EditAsync(EditBlocks.Answer answer, CancellationToken cancellationToken)
            {
                var said = answer.Cause;
                foreach (var edit in answer.Edits)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (edit.Path is null) return ("One of the blocks has no FILE line with a file that was shown.", true);
                    if (_test is not null && PathUtil.Comparer.Equals(edit.Path, _testPath)) return ("The test that shows the bug stays as it is. Change the code it tests.", true);
                    bool fits = Once(edit.Path, edit.Old);
                    var result = await CallAsync("edit", new JsonObject { ["path"] = edit.Path, ["old_string"] = edit.Old, ["new_string"] = edit.New }, said);
                    said = "";
                    if (result.IsError) return ($"The change of {edit.Path} could not be made: {Clip(result.Output, MaxEvidenceChars)}", !fits);
                }

                return (null, false);
            }

            bool Once(string path, string code)
            {
                var text = string.Join("\n", Lines(path));
                int at = text.IndexOf(code, StringComparison.Ordinal);
                return at >= 0 && text.IndexOf(code, at + 1, StringComparison.Ordinal) < 0;
            }

            /// <summary>Builds and runs the related tests. Returns what is wrong, and the failing tests.</summary>
            async Task<(string? Problem, List<string>? Failing)> ProblemAsync()
            {
                _reproducerPassed = false;
                _regressionsPassed = false;
                _passed = false;
                var build = await CheckAsync("build", null);
                if (build is { Outcome: CheckOutcome.Failed, OnlySetupErrors: false })
                {
                    NoteTypes(build);
                    return ("The build failed:\n" + Clip(build.Text, MaxEvidenceChars), null);
                }

                if (build is not { Outcome: CheckOutcome.Passed })
                {
                    DropLastCall();
                    _checked = "It could not be built here, so it is not checked. ";
                    return (null, null);
                }

                string? reproductionFingerprint = null;
                if (_test is not null && _reproducerCase is not null && _reproducerFileHash is not null &&
                    _reproducerFileHash == BackupStore.Hash(Context.ResolvePath(_testPath)))
                {
                    var reproduction = await CheckAsync("test", "FullyQualifiedName=" + _test.Name);
                    reproductionFingerprint = reproduction?.InputFingerprint;
                    if (reproduction is { Outcome: CheckOutcome.Failed } && reproduction.Tests is { } rows &&
                        rows.Failures.Any(f => f.SameCase(_reproducerCase)))
                        return ("The build passed, but the test that shows the bug still fails: this was not the cause, or not all of it.\n" + Clip(reproduction.Text, MaxEvidenceChars),
                            rows.Failures.Select(f => f.Name).ToList());
                    _reproducerPassed = reproduction is { Outcome: CheckOutcome.Passed } && reproduction.Tests?.ProvesPassed(_reproducerCase) == true &&
                        _reproducerFileHash == BackupStore.Hash(Context.ResolvePath(_testPath));
                }

                if (_test is null && _initialFailures.Count > 0)
                {
                    // Full names are exact VSTest filter terms, never a related/substr match. Avoid interpreting
                    // filter metacharacters supplied by a display name as a different query.
                    var names = _initialFailures.Select(c => c.MethodName).Distinct(StringComparer.Ordinal).ToList();
                    if (names.Count <= 20 && names.All(n => Regex.IsMatch(n, @"^[\w.]+$")))
                    {
                        var reproduction = await CheckAsync("test", string.Join("|", names.Select(n => "FullyQualifiedName=" + n)));
                        reproductionFingerprint = reproduction?.InputFingerprint;
                        _reproducerPassed = reproduction is { Outcome: CheckOutcome.Passed } &&
                            reproduction.Tests is { } summary && _initialFailures.All(summary.ProvesPassed) &&
                            OriginalTestsUnchanged();
                    }
                }

                // A narrow reproducer is evidence of the specific red-to-green transition, not a regression suite.
                // Run all tests on the default build target separately for any observed failing case.
                var test = await CheckAsync("test", NeedsRegression ? null : "related");
                if (_reproducerPassed && reproductionFingerprint is not null &&
                    (reproductionFingerprint != VerificationInputs.Capture(Context.Root) ||
                    test is not null && reproductionFingerprint != test.InputFingerprint))
                    _reproducerPassed = false;
                if (test is null || test.Outcome == CheckOutcome.Unavailable)
                {
                    DropLastCall();
                    _checked = "The build passed; " + (NeedsRegression ? "independent regression" : "related test") + " verification did not complete. " + ShownBy;
                    return (null, null);
                }

                if (test.Outcome == CheckOutcome.Passed)
                {
                    _passed = true;
                    if (NeedsRegression)
                    {
                        var reproduced = _reproducerCase is not null ? new[] { _reproducerCase } : _initialFailures;
                        _regressionsPassed = _reproducerPassed &&
                            (_test is not null ? _reproducerFileHash == BackupStore.Hash(Context.ResolvePath(_testPath)) : OriginalTestsUnchanged()) &&
                            Context.Verification.LastJob?.IsFullTestScope == true &&
                            test.Tests?.ProvesIndependentRegression(reproduced) == true;
                        _checked = _regressionsPassed
                            ? "The build and independent regression tests passed. " + ShownBy
                            : "The build passed, but independent regression evidence is incomplete. " + ShownBy;
                    }
                    else _checked = "The build and the selected related tests passed. ";
                    return (null, null);
                }

                var failing = test.Tests?.Failures.Select(f => f.Name).ToList() ?? new List<string>();
                if (failing.Any(ShowsBug)) return ("The build passed, but the test that shows the bug still fails: this was not the cause, or not all of it.\n" + Clip(test.Text, MaxEvidenceChars), failing);
                if (failing.Count > 0 && _failedBefore is { } before && failing.Count < before.Count && failing.All(before.Contains))
                {
                    _checked = $"The build passed, and fewer tests fail than before. Still failing: {string.Join(", ", failing.Take(5))}. If the request is about them too, go on. ";
                    return (null, null);
                }

                return ("The build passed, but tests fail:\n" + Clip(test.Text, MaxEvidenceChars), failing);
            }

            bool OriginalTestsUnchanged() => _originalSourcesKnown && _originalTestHashes.Count > 0 &&
                _originalTestHashes.All(p => p.Value is not null && p.Value != BackupStore.Unreadable && p.Value == BackupStore.Hash(p.Key));

            string ShownBy => _test is null ? (_initialFailures.Count == 0 ? "" :
                _reproducerPassed ? "The original failing cases executed and passed. " : "The original failing cases were not proven to pass. ") : _reproducerPassed
                ? $"The new test {_test.Name} failed before the change and passes now. "
                : $"The original test {_test.Name} was not proven to pass after the change. ";

            /// <summary>The types in the errors of a build are those to show next.</summary>
            void NoteTypes(CheckReport build) =>
                _typesInErrors.InsertRange(0, build.Diagnostics.Where(d => d.IsError).SelectMany(d => QuotedName.Matches(d.Message).Cast<Match>()).Select(m => m.Groups["name"].Value));

            /// <summary>The report of a build or test run; null when it did not run (refused, or the tool failed).</summary>
            async Task<CheckReport?> CheckAsync(string tool, string? filter)
            {
                var before = Context.Verification.LastReport;
                var args = new JsonObject();
                if (filter is not null) args["filter"] = filter;
                await CallAsync(tool, args);
                return ReferenceEquals(before, Context.Verification.LastReport) ? null : Context.Verification.LastReport;
            }

            async Task<ToolResult> CallAsync(string tool, JsonObject args, string said = "")
            {
                var call = new ToolCall(ToolCallIds.New(), tool, args.ToJsonString());
                var result = await _execute(call);

                // With tools in the text, the call has to be there to be seen later.
                var raw = !_options.IsTextToolMode ? null : (said.Length > 0 ? said + "\n" : "") +
                    "<tool_call>\n" + new JsonObject { ["name"] = tool, ["arguments"] = args.DeepClone() }.ToJsonString() + "\n</tool_call>";
                _messages.Add(ChatMessage.Assistant(said, new[] { call }, rawContent: raw));
                _messages.Add(ChatMessage.Tool(call.Id, tool, result.Output));
                return result;
            }

            void DropLastCall() => _messages.RemoveRange(_messages.Count - 2, 2);

            // ---- The questions ----

            const string ChangeRules =
                "You fix a bug in a C# code base. You get the request and the code it is about. Find the cause, then write the smallest change that removes it in every case, " +
                "not only in the one the request tells of. Keep the style and the C# version of the code around it. Leave tests as they are unless the request is to change them.\n\n" +
                "Answer in exactly this form:\n" +
                "CAUSE: one or two sentences, in the language of the request\n" +
                "FILE: the path as shown\n" +
                "<<<<<<< SEARCH\n" +
                "the lines to replace, copied exactly from the code\n" +
                "=======\n" +
                "the lines that take their place\n" +
                ">>>>>>> REPLACE\n\n" +
                "One block for each place that changes, each after its own FILE line. Copy only the lines that change and as many around them as make them unique in the file.";

            string ChangeQuestion(bool mayAskForMore)
            {
                var sb = new StringBuilder();
                WriteCode(sb);
                sb.Append('\n').Append(About());
                foreach (var (tried, result) in _tries.Skip(_tries.Count - 2))
                {
                    sb.Append("\n\nThis was tried and taken back; the code above is without it:\n").Append(Clip(tried, 3000)).Append("\nWhat came of it:\n").Append(result);
                }

                if (_slip is var (unused, why)) sb.Append("\n\nYour last answer could not be used; nothing was changed:\n").Append(Clip(unused, 3000)).Append("\nWhy:\n").Append(why);
                if (_tries.Count > 0 || _slip is not null) sb.Append("\n\nWrite the whole change again, corrected, or a different one if the cause is another.");
                if (CausalHint.Length > 0) sb.Append("\n\n").Append(CausalHint);
                if (_reproductionFeedback.Length > 0) sb.Append("\n\n").Append(_reproductionFeedback);
                if (_hint.Length > 0) sb.Append("\n\n").Append(_hint);
                if (mayAskForMore) sb.Append("\n\nWhen the cause is not in the code shown, answer only with a line \"MORE: \" and the names of the types or members to show (Type.Member, separated by commas).");
                return sb.ToString();
            }

            /// <summary>The rules of the repository, the code that was found, and what the types it uses offer.</summary>
            /// <param name="more">Code the question shows besides; the types it uses come first.</param>
            void WriteCode(StringBuilder sb, string more = "", string moreFrom = "")
            {
                if (_p._rules?.Invoke() is { Length: > 0 } rules) sb.Append("Rules of this repository:\n").Append(Clip(rules, MaxRulesChars)).Append("\n\n");
                sb.Append("The code:\n");
                foreach (var p in Merged())
                {
                    sb.Append("\nFILE: ").Append(p.Path).Append(p.End == 0 ? "" : $" (lines {p.Start}-{p.End})").Append("\n```csharp\n");
                    foreach (var line in Slice(p)) sb.Append(line).Append('\n');
                    sb.Append("```\n");
                }

                if (UsedTypes(more, moreFrom) is { Length: > 0 } types) sb.Append("\nWhat types used there declare for other code (signatures only; use no member of them that is not listed):\n").Append(types);
            }

            /// <summary>
            /// The signatures of the types the code works with, those the last build errors name first. A model that does not see
            /// them makes up members that sound right.
            /// </summary>
            string UsedTypes(string more, string moreFrom)
            {
                var names = _typesInErrors.Concat(TypeName.Matches(more).Cast<Match>().Select(m => m.Value)).ToList();
                foreach (var p in Merged().Where(p => !BugReproduction.IsTestFile(p.Path))) names.AddRange(TypeName.Matches(string.Join("\n", Slice(p))).Cast<Match>().Select(m => m.Value));
                var sb = new StringBuilder();
                var done = new HashSet<string>(StringComparer.Ordinal);
                int room = _codeTokens / 4;
                var types = new List<CodeMember>(_p._map.Types(names));
                for (int i = 0; i < types.Count && room > 50; i++)
                {
                    var type = types[i];
                    if (!done.Add(type.Path + "|" + type.Name) || PathUtil.Comparer.Equals(type.Path, moreFrom) || _places.Any(p => PathUtil.Comparer.Equals(p.Path, type.Path) && (p.End == 0 || (p.Start <= type.Line && p.End >= type.EndLine)))) continue;
                    var members = _p._map.Members(type.Path).Where(m => m.Line >= type.Line && m.EndLine <= type.EndLine && m.Name.StartsWith(type.Name + ".", StringComparison.Ordinal) &&
                                                                        m.Name.IndexOf('.', type.Name.Length + 1) < 0 && !m.IsType && (type.Kind == "interface" || m.Signature.StartsWith("public ", StringComparison.Ordinal) || m.Signature.StartsWith("internal ", StringComparison.Ordinal)));
                    var text = type.Signature + (type.Kind == "enum" ? "" : " { " + string.Concat(members.Select(m => m.Signature.Replace("public ", "") + "; ")) + "}") + "\n";
                    int size = TokenEstimator.Estimate(text);
                    if (size > room) continue;
                    room -= size;
                    sb.Append(text);

                    // What it inherits can be used too.
                    int bases = type.Signature.IndexOf(" : ", StringComparison.Ordinal);
                    if (bases > 0) types.InsertRange(i + 1, _p._map.Types(TypeName.Matches(type.Signature.Substring(bases)).Cast<Match>().Select(m => m.Value).ToList()));
                }

                return sb.ToString();
            }

            string About()
            {
                var sb = new StringBuilder();
                if (_before.Length > 0) sb.Append("Said before the request:\n").Append(_before).Append("\n\n");
                if (_attachments is { Length: > 0 }) sb.Append(Clip(_attachments, _codeTokens * 2)).Append("\n\n");
                sb.Append("The request:\n").Append(_request);
                if (_evidence.Length > 0) sb.Append("\n\n").Append(_evidence);
                return sb.ToString();
            }

            /// <summary>Asks for a list of names; empty when no answer came.</summary>
            async Task<List<string>> AskAsync(string system, string question, string name, CancellationToken cancellationToken)
            {
                Steps++;
                var schema = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { [name] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } } },
                    ["required"] = new JsonArray(JsonValue.Create(name)),
                };
                var answer = await InternalQuery.AskAsync(_llm, _session, system, question, schema, cancellationToken);
                return answer?[name] switch
                {
                    JsonArray list => list.Where(x => x is JsonValue).Select(x => x!.ToString()).Where(x => x.Trim().Length > 0).ToList(),
                    JsonValue one => one.ToString().Split(',').Where(x => x.Trim().Length > 0).ToList(),
                    _ => new List<string>(),
                };
            }

            static string LastExchange(AgentSession session)
            {
                int said = session.History.FindLastIndex(m => m.Role == Roles.Assistant && m.ToolCalls is null && !string.IsNullOrWhiteSpace(m.Content));
                if (said < 0) return "";
                var asked = session.History.Take(said).LastOrDefault(m => m.Role == Roles.User && m.Kind == MessageKind.Normal);
                return (asked is null ? "" : "User: " + Clip(asked.Content ?? "", 500) + "\n") + "Assistant: " + Clip(session.History[said].Content!, 1500);
            }

            string Describe()
            {
                var sb = new StringBuilder("NexaCoder looked for the cause first and did not get it fixed. " +
                    (_test is null ? "No file is changed" : $"Only the test {_test.Name} was added: it shows the bug and has to pass in the end (when it expects the wrong thing, correct it)") +
                    ", and the code above is as it is now: do not read it again. The places that looked closest:");
                foreach (var p in Merged().Take(8)) sb.Append("\n- ").Append(p.Path).Append(p.End == 0 ? "" : $":{p.Start}-{p.End}");
                foreach (var (tried, result) in _tries) sb.Append("\nTried and taken back:\n").Append(Clip(tried, 700)).Append("\nWhat came of it: ").Append(Clip(result, 500));
                return sb.Append("\nThe cause may be somewhere else. Go on with the request from here.").ToString();
            }

            static string Clip(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "\n...[cut]";
        }
    }

    /// <summary>A change as text: SEARCH/REPLACE blocks, which small models write more reliably than code inside JSON.</summary>
    internal static class EditBlocks
    {
        /// <param name="Path">Null when the answer does not say which file.</param>
        public sealed record Edit(string? Path, string Old, string New);

        public sealed record Answer(string Cause, IReadOnlyList<string> More, IReadOnlyList<Edit> Edits);

        static readonly Regex File = new(@"^[\s#*`>-]*(?:FILE|File|file|파일)[\s*`]*:[\s*`]*(?<path>[^\s`*(]+)", RegexOptions.CultureInvariant);
        static readonly Regex BarePath = new(@"^[\s#*`]*(?<path>[\w.\-]+(?:[/\\][\w.\-]+)*\.cs)[\s*`:]*$", RegexOptions.CultureInvariant);
        static readonly Regex Search = new(@"^\s*<{5,}\s*(?:SEARCH|ORIGINAL)?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex Middle = new(@"^\s*={5,}\s*$", RegexOptions.CultureInvariant);
        static readonly Regex End = new(@"^\s*>{5,}\s*(?:REPLACE|UPDATED)?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex Cause = new(@"^[\s#*`]*(?:CAUSE|원인)[\s*`]*:[\s*`]*(?<text>.*)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex More = new(@"^[\s#*`]*MORE[\s*`]*:(?<names>.+)$", RegexOptions.CultureInvariant);
        static readonly Regex CodePath = new(@"[\w.\-]+(?:[/\\][\w.\-]+)*\.cs(?!\w)", RegexOptions.CultureInvariant);
        static readonly Regex Fence = new(@"^\s*```", RegexOptions.CultureInvariant);

        /// <param name="shown">The files the model saw; a block may only change one of them.</param>
        public static Answer Parse(string text, IReadOnlyList<string> shown)
        {
            var edits = new List<Edit>();
            var more = new List<string>();
            var cause = new StringBuilder();
            string? path = null;
            List<string>? old = null, now = null;
            bool inCause = false;
            foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (now is not null)
                {
                    if (!End.IsMatch(line))
                    {
                        now.Add(line);
                        continue;
                    }

                    var (before, after) = (Text(old!), Text(now));
                    if (before.Length > 0) edits.Add(new Edit(path ?? (shown.Count == 1 ? shown[0] : null), before, after));
                    old = now = null;
                }
                else if (old is not null)
                {
                    if (Middle.IsMatch(line)) now = new List<string>();
                    else old.Add(line);
                }
                else if (Search.IsMatch(line))
                {
                    old = new List<string>();
                    inCause = false;
                }
                else if (File.Match(line) is { Success: true } file)
                {
                    path = Shown(shown, file.Groups["path"].Value);
                    inCause = false;
                }
                else if (BarePath.Match(line) is { Success: true } bare && Shown(shown, bare.Groups["path"].Value) is { } known)
                {
                    path = known;
                    inCause = false;
                }
                else if (More.Match(line) is { Success: true } wanted)
                {
                    more.AddRange(wanted.Groups["names"].Value.Split(',', ';').Select(n => n.Trim(' ', '`', '*', '"', '.', '[', ']')).Where(n => n.Length > 0));
                    inCause = false;
                }
                else if (Cause.Match(line) is { Success: true } why)
                {
                    cause.Clear().Append(why.Groups["text"].Value.Trim());
                    inCause = true;
                }
                else if (inCause && line.Trim().Length > 0 && !Fence.IsMatch(line))
                {
                    cause.Append(cause.Length > 0 ? " " : "").Append(line.Trim());
                }
                else
                {
                    inCause = false;
                }
            }

            // "Please show me src/Orders/RefundService.cs": asked for in words of its own.
            if (edits.Count == 0 && more.Count == 0) more.AddRange(CodePath.Matches(text).Cast<Match>().Select(m => m.Value).Where(p => Shown(shown, p) is null).Distinct());
            return new Answer(cause.ToString(), more, edits);
        }

        public static string Write(Answer answer) =>
            (answer.Cause.Length > 0 ? "CAUSE: " + answer.Cause + "\n" : "") +
            string.Join("\n", answer.Edits.Select(e => $"FILE: {e.Path ?? "?"}\n<<<<<<< SEARCH\n{e.Old}\n=======\n{e.New}\n>>>>>>> REPLACE"));

        static string? Shown(IReadOnlyList<string> shown, string path)
        {
            var wanted = "/" + PathUtil.ToSlash(path).TrimStart('.', '/');
            return shown.FirstOrDefault(s => ("/" + s).EndsWith(wanted, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The lines of a block, without a code fence around them.</summary>
        static string Text(List<string> lines)
        {
            if (lines.Count >= 2 && Fence.IsMatch(lines[0]) && Fence.IsMatch(lines[lines.Count - 1])) lines = lines.GetRange(1, lines.Count - 2);
            return string.Join("\n", lines);
        }
    }
}
