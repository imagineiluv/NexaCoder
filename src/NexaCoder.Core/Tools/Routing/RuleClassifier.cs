using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Tools.Routing
{
    /// <summary>What a request seems to need. <see cref="Found"/> is false when nothing in it says so.</summary>
    public sealed record Route(string Kind, IReadOnlyCollection<string> Groups, bool Found);

    /// <summary>
    /// Picks tool groups by the words of a request, Korean or English. Every sign adds groups; without any it is taken for a
    /// change, the widest common case, because a missing tool costs more than one too many.
    /// </summary>
    public static class RuleClassifier
    {
        public const string Ask = "ask";
        public const string Change = "change";
        public const string Run = "run";
        public const string Research = "research";

        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // "코드는 고치지 마세요", "without changing it": what is not to be done is not a sign for doing it.
        static readonly Regex Negated = new(
            @"(?:고치|수정하|바꾸|변경하|건드리|손대|만들|추가하|지우|삭제하)지\s*(?:는\s*)?(?:말|마|않)\S*|(?:수정|변경)\s*없이" +
            @"|\b(?:do not|don'?t|without|never)\s+(?:\w+\s+)?(?:chang|edit|modif|fix|touch|writ|add)\w*|\bno changes\b", Options);

        static readonly Regex Edits = new(
            "고쳐|고치|수정|추가|구현|바꿔|바꾸|변경|만들|작성|삭제|제거|지워|지우|넣어|넣는|버그|리팩|옮겨|옮기|적용|개선" +
            @"|\b(?:fix|add|implement|change|update|create|write|remove|delete|refactor|rename|move|make|replace|bug)\b", Options);

        static readonly Regex Bugs = new(@"버그|\bbug\b", Options);

        // An instruction, not a word that only comes up: "이 버그의 원인", "값을 바꿔 주는 클래스", "what does the change do". Without
        // "만들어", "작성해", "write", "make": what they ask for is often a table or a report.
        static readonly Regex Instruction = new(
            @"(?:(?:고쳐|바꿔|지워|옮겨|잡아|없애)|(?:수정|추가|구현|변경|삭제|제거|적용|개선|해결|교체|반영|보완|리팩토링|리팩터링)(?:을|를)?\s*해)\s*(?:줘(?!서|야)|주(?:세|십|시|실)|줄(?:래|\s*수)|라(?![가-힣])|봐|놔|둬|[.!]|$)" +
            @"|(?:고치|바꾸|지우|옮기|(?:수정|추가|구현|변경|삭제|제거|적용|개선|해결|교체|반영)하)(?:세요|십시오|시오|도록)|(?:수정|추가|구현|변경|삭제|제거|적용|개선|해결|교체|반영)\s*(?:부탁|바랍|바람|요청)" +
            @"|(?:^|[.!?:\n]\s*|\bplease\s+|\b(?:can|could|would|will)\s+you\s+|\b(?:and|then)\s+(?=fix))(?:fix|add|implement|change|update|remove|delete|refactor|rename|move|replace)\b", Options);

        // Narrow imperative design requests; do not turn explanations about design into edit requests.
        static readonly Regex DesignInstruction = new(@"^\s*(?:please\s+|(?:can|could|would|will)\s+you\s+)?(?:improve|redesign|restructure|revamp)\b.{0,60}\b(?:ui|ux|dashboard|screen|user interface|architecture|module boundaries)\b", Options);

        // "돌려" alone is mostly "돌려줍니다" (returns).
        static readonly Regex Runs = new(
            @"실행|커밋|명령|돌려\s*(?:봐|보)|(?:테스트|프로그램|스크립트|앱|빌드)[을를]?\s*돌려|\bgit\b|\b(?:run|execute|commit|launch)\b", Options);

        static readonly Regex Builds = new(@"빌드|컴파일|\bCS\d{4}\b|\b(?:build|compil\w*)\b", Options);
        static readonly Regex Webs = new(@"https?://|검색해|최신|문서\s*찾|\b(?:search the web|web search|latest|look up)\b", Options);
        static readonly Regex Notes = new(@"위키|기억해|\b(?:wiki|remember)\b", Options);
        static readonly Regex Questions = new(
            @"[?？]|(?:프로젝트|솔루션|폴더)[를을의]?\s*(?:서로\s*)?(?:비교|차이)|\bcompare\b.{0,60}\b(?:projects?|solutions?|folders?)\b|어디|왜|무엇|어떻게|설명|알려|요약|보여|찾아|\b(?:where|why|what|which|who|how|explain|describe|show|find|list|summari[sz]e)\b", Options);

        // Of two things that can be named, not "비교 연산자" or "compare strings ignoring case".
        static readonly Regex Comparison = new(
            @"비교|차이|다른\s*(?:점|부분|게|것)|달라|다릅|다른지|빠진|누락|\b(?:compar(?:e|es|ed|ing|ison)|differ(?:s|ent|ence|ences)?|diff|versus|vs|missing)\b", Options);

        /// <summary>
        /// Whether a request may ask for a comparison. The word alone does not say of what: use it only for a request that names
        /// two projects or folders.
        /// </summary>
        public static bool IsComparison(string request) => Comparison.IsMatch(request);

        /// <summary>The groups a kind of request usually gets; null for a name that is no kind.</summary>
        public static IReadOnlyList<string>? GroupsOf(string kind) => kind.ToLowerInvariant() switch
        {
            Ask => new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Knowledge },
            Change => new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Edit, ToolGroups.Verify },
            Run => new[] { ToolGroups.Core, ToolGroups.Refs, ToolGroups.Edit, ToolGroups.Verify, ToolGroups.Shell },
            Research => new[] { ToolGroups.Core, ToolGroups.Knowledge, ToolGroups.Web },
            _ => null,
        };

        /// <summary>
        /// Whether a request says in so many words to change code. <see cref="Classify"/> takes a request for a change when in
        /// doubt, which is right for offering tools; this is for what may push the model to change something.
        /// </summary>
        public static bool TellsToChange(string request)
        {
            var text = WithoutNegated(request);
            return Instruction.IsMatch(text) || (text.Length == request.Length && DesignInstruction.IsMatch(text));
        }

        /// <summary>The request without what it says not to do.</summary>
        public static string WithoutNegated(string request) => Negated.Replace(request, " ");

        /// <summary>An explicit no-edit exploration, not a request to run a build or modify only a subset of files.</summary>
        public static bool IsReadOnlyQuestion(string request)
        {
            var text = WithoutNegated(request);
            return text.Length != request.Length && Questions.IsMatch(text) && !TellsToChange(request) && !Runs.IsMatch(text) && !Builds.IsMatch(text);
        }

        public static Route Classify(string request)
        {
            var text = WithoutNegated(request);
            bool negated = text.Length != request.Length;


            // "버그 원인만 찾아 줘. 고치지는 마": the bug is the topic, and what to do with it is said.
            bool edit = Edits.IsMatch(negated ? Bugs.Replace(text, " ") : text) || Instruction.IsMatch(text) || (!negated && DesignInstruction.IsMatch(text)), run = Runs.IsMatch(text), build = Builds.IsMatch(text);
            bool web = Webs.IsMatch(text), notes = Notes.IsMatch(text), question = Questions.IsMatch(text);
            // "change in stock" and "how to change a setting" are subjects of explicit no-edit questions, not write requests.
            if (negated && question && !TellsToChange(request)) edit = false;
            bool found = edit || run || build || web || notes || question || negated;

            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ToolGroups.Core };
            if (web) groups.UnionWith(new[] { ToolGroups.Web, ToolGroups.Knowledge });
            if (notes) groups.UnionWith(new[] { ToolGroups.Refs, ToolGroups.Knowledge });
            if (run) groups.UnionWith(new[] { ToolGroups.Refs, ToolGroups.Verify, ToolGroups.Shell });
            if (build) groups.UnionWith(new[] { ToolGroups.Refs, ToolGroups.Verify });

            // Running or building something usually ends in fixing it, unless the user says not to.
            if (edit || ((run || build) && !negated) || !found) groups.UnionWith(new[] { ToolGroups.Refs, ToolGroups.Edit, ToolGroups.Verify });
            else if (!run && !build && !web) groups.UnionWith(new[] { ToolGroups.Refs, ToolGroups.Knowledge });

            var kind = run ? Run : groups.Contains(ToolGroups.Edit) ? Change : web ? Research : Ask;
            return new Route(kind, groups, found);
        }
    }
}
