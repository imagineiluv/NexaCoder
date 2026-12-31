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

        // A file operation is not a request to modify program logic, but needs the native copy tool.
        static readonly Regex FileCopyInstruction = new(@"^\s*(?:please\s+|(?:can|could|would|will)\s+you\s+)?copy\b.+\bto\b|복사(?:해|하)\s*(?:줘|주세요|여\s*줘)", Options);
        static readonly Regex Bugs = new(@"버그|\bbug\b", Options);

        // An instruction, not a word that only comes up: "이 버그의 원인", "값을 바꿔 주는 클래스", "what does the change do". Without
        // "만들어", "작성해", "write", "make": what they ask for is often a table or a report.
        static readonly Regex Instruction = new(
            @"(?:(?:고쳐|바꿔|지워|옮겨|잡아|없애)|(?:수정|추가|구현|변경|삭제|제거|적용|개선|해결|교체|반영|보완|리팩토링|리팩터링)(?:을|를)?\s*해)\s*(?:줘(?!서|야)|주(?:세|십|시|실)|줄(?:래|\s*수)|라(?![가-힣])|봐|놔|둬|[.!]|$)" +
            @"|(?:고치|바꾸|지우|옮기|(?:수정|추가|구현|변경|삭제|제거|적용|개선|해결|교체|반영)하)(?:세요|십시오|시오|도록)|(?:수정|추가|구현|변경|삭제|제거|적용|개선|해결|교체|반영)\s*(?:부탁|바랍|바람|요청)" +
            @"|(?:^|[!?:\n]\s*|\.\s+|\bplease\s+|\b(?:can|could|would|will)\s+you\s+|\b(?:and|then)\s+(?=fix))(?:fix|add|implement|change|update|remove|delete|refactor|rename|move|replace)\b", Options);

        // "안내를 창에 보여 주세요", "굵은 글씨로 보여 주세요": what the window shall show, not something to show in the answer ("표로 보여 주세요",
        // "화면에 있는 버튼을 보여 주세요").
        static readonly Regex Shows = new(
            @"(?:(?:창|화면|폼|칸|목록|줄|위|아래|옆|가운데|제목|메뉴|표시줄|툴팁)에(?:도|만)?|(?:글씨|글자|글꼴|색|배경|아이콘)(?:\s*\([^)]*\))?으?로|굵게|흐리게|크게|작게)\s*(?:보여|표시해|띄워|나타내)\s*(?:줘(?!서|야)|주(?:세|십|시)|라(?![가-힣]))" +
            @"|(?:보이|나오|뜨|사라지|커지|움직이|눌리)게\s*(?:해|만들어)\s*(?:줘(?!서|야)|주(?:세|십|시))" +
            @"|\b(?:show|display)\b.{1,60}\b(?:in|on|under|above|below|next to)\s+(?:the|a)\s+(?:\w+\s+)?(?:window|screen|form|title bar|status bar|dialog|button|grid)\b|\b(?:show|display)\b.{1,60}\bin\s+(?:bold|red|grey|gray|green|yellow|italics)\b", Options);

        static readonly Regex Asks = new(@"[?？]|어디|왜|무엇|어떻게|설명|알려|\b(?:where|why|what|which|who|how|explain|describe|me)\b", Options);

        /// <summary>Whether a request says what a window has to show, and asks nothing.</summary>
        static bool ChangesTheScreen(string text) => Shows.IsMatch(text) && !Asks.IsMatch(text) && !Runs.IsMatch(text);
        // Narrow imperative design requests; do not turn explanations about design into edit requests.
        static readonly Regex DesignInstruction = new(@"^\s*(?:please\s+|(?:can|could|would|will)\s+you\s+)?(?:improve|redesign|restructure|revamp)\b.{0,60}\b(?:ui|ux|dashboard|screen|user interface|architecture|module boundaries)\b", Options);

        // "돌려" alone is mostly "돌려줍니다" (returns).
        static readonly Regex Runs = new(
            @"실행|커밋|명령|돌려\s*(?:봐|보)|(?:테스트|프로그램|스크립트|앱|빌드)[을를]?\s*돌려|\bgit\b|\b(?:run|execute|commit|launch)\b", Options);

        static readonly Regex Builds = new(@"빌드|컴파일|\bCS\d{4}\b|\b(?:build|compil\w*)\b", Options);
        static readonly Regex Webs = new(@"https?://|검색해|최신|문서\s*찾|\b(?:search the web|web search|latest|look up)\b", Options);
        static readonly Regex Notes = new(@"위키|기억해|\b(?:wiki|remember)\b", Options);

        // A database file, not every request about code that has to do with a database.
        static readonly Regex Databases = new(
            @"(?<![a-z0-9_])sqlite|\.(?:db3?|sqlite3?|s3db|sl3)(?![a-z0-9_])|(?:(?<![a-z0-9_])db|디비|데이터\s*베이스|database)\s*(?:파일|files?(?![a-z]))", Options);
        static readonly Regex Questions = new(
            @"[?？]|(?:프로젝트|솔루션|폴더)[를을의]?\s*(?:서로\s*)?(?:비교|차이)|\bcompare\b.{0,60}\b(?:projects?|solutions?|folders?)\b|어디|왜|무엇|어떻게|설명|알려|요약|보여|찾아|\b(?:where|why|what|which|who|how|explain|describe|show|find|list|summari[sz]e)\b", Options);

        // To explain how code works, not to look up one place in it.
        static readonly Regex Explains = new(
            @"분석|설명|원인|원리|파악|이해|리뷰|검토|\b(?:explain|describe|analy[sz]e|analysis|understand|walk\s+(?:me\s+)?through|trace|review)\b", Options);
        static readonly Regex Works = new(
            @"어떻게|왜|동작|작동|흐름|과정|순서|구조|역할|영향|하는\s*일|무슨\s*일|언제|이어지|호출|\b(?:how|why|what\s+(?:happens|does|do|did|is|are)|when|which\s+(?:class|method|code)\w*|flow|involved|calls?|called|callers?)\b", Options);

        // Of two things that can be named, not "비교 연산자" or "compare strings ignoring case".
        static readonly Regex Comparison = new(
            @"비교|차이|다른\s*(?:점|부분|게|것)|달라|다릅|다른지|빠진|누락|\b(?:compar(?:e|es|ed|ing|ison)|differ(?:s|ent|ence|ences)?|diff|versus|vs|missing)\b", Options);

        /// <summary>
        /// Whether a request may ask for a comparison. The word alone does not say of what: use it only for a request that names
        /// two projects or folders.
        /// </summary>
        public static bool IsComparison(string request) => Comparison.IsMatch(request);

        static readonly Regex Whole = new(
            @"(?:전체|전반)적?\S{0,3}\s*(?:구조|구성|코드|흐름|소스|프로젝트|시스템|솔루션|아키텍처)|(?:프로젝트|솔루션|프로그램|시스템|저장소|코드베이스)\S{0,2}\s*(?:전체|구조|구성|개요)|아키텍처|개요|어디서\s*시작|시작\s*(?:점|지점|순서)|진입점|기동|(?:켜질|켤|실행될|시작할|시작될)\s*때|초기화\s*(?:순서|과정)|" +
            @"\b(?:architecture|overview|overall|entry\s*points?|start-?up|starts?\s+up|codebase|(?:whole|entire)\s+(?:code|project|program|solution|repo\w*|system|thing)|(?:project|solution|repo\w*|program|code)\s+(?:structure|layout)|structure\s+of\s+(?:the|this)\s+(?:project|solution|repo\w*|program|code)|(?:program|application|app)\s+(?:starts?|begins?))\b", Options);

        static readonly Regex Threads = new(
            @"동시성|동시에|[스쓰]레드|교착|데드\s*락|경쟁\s*(?:상태|조건)|경합|레이스|성능|느려|느린|느리|병목|지연|멈추|멈춤|멈춘|잠금|(?<![가-힣])락(?=\s|을|이|\b)|비동기|" +
            @"\b(?:concurren\w*|threads?|threading|thread-safe\w*|dead-?locks?|locks?|locking|race\s+conditions?|races?|performance|slow\w*|bottlenecks?|hangs?|hanging|freez\w+|block(?:s|ed|ing)|async\w*|latency)\b", Options);

        // "설비가 응답하지 않으면", "답이 안 오면", "what happens when the server does not answer"
        static readonly Regex NoAnswer = new(
            @"(?:응답|답|회신|대답|답장|통신|연결)(?:이|가|을|를|은|는|도)?\s*(?:안\s|없|못|않|하지\s*(?:않|못)|오지\s*(?:않|못)|끊)|무응답|타임\s*아웃|시간\s*(?:초과|제한)|제한\s*시간|타이머|" +
            @"\b(?:time[\s-]?outs?|timed\s+out|times\s+out|time\s+limits?|timers?|(?:no|without\s+(?:an?\s+)?)\s*(?:answers?|responses?|repl(?:y|ies))|(?:not|never|\w+n't)\s+(?:answer|respond|repl(?:y|ies))\w*|unresponsive)\b", Options);

        // "동시성 문제가 될 수 있는 곳을 찾아 줘", "where may this deadlock": to look for something bad.
        static readonly Regex Faults = new(@"문제|위험|취약|버그|결함|누수|리스크|\b(?:problems?|issues?|risks?|risky|bugs?|leaks?|vulnerab\w*|unsafe)\b", Options);
        static readonly Regex Looks = new(@"찾아|찾을|알려|어디|있는지|있(?:나|니|을까)|확인|점검|체크|\b(?:find|where|list|show|tell|point\s+out|look\s+for|check|any)\b", Options);

        /// <summary>Whether a question is about a program as a whole: its structure, where it starts. Use it only for one that names no code.</summary>
        public static bool AsksAboutWhole(string request) => Whole.IsMatch(request);

        /// <summary>Whether a question is about threads, locks or speed.</summary>
        public static bool AsksAboutThreads(string request) => Threads.IsMatch(request);

        /// <summary>Whether a question is about an answer that does not come, or a time limit.</summary>
        public static bool AsksAboutNoAnswer(string request) => NoAnswer.IsMatch(request);

        /// <summary>"문제점을 찾아 줘", "any risks in this class?"</summary>
        public static bool AsksAboutFaults(string request) => Faults.IsMatch(request);

        /// <summary>Whether a request has a word for it: "분석", "설명", "explain", "analyze".</summary>
        public static bool SaysToExplain(string request) => Explains.IsMatch(request);

        /// <summary>
        /// Whether a request asks how code works, and not to change it: "OrderService 분석해 줘", "how does Submit work". A word like
        /// "버그" may be in it, as in "버그 원인 분석해 줘".
        /// </summary>
        public static bool AsksToExplain(string request)
        {
            if (TellsToChange(request)) return false;
            if (Explains.IsMatch(request)) return true;
            var route = Classify(request);
            return (route.Kind == Ask && Works.IsMatch(request)) || (route.Kind is Ask or Change && !Builds.IsMatch(request) && Looks.IsMatch(request) && (Faults.IsMatch(request) || Threads.IsMatch(request)));
        }

        // The question is about code in several places: "전체 흐름", "어디서 쓰는지", "who calls Submit".
        static readonly Regex Wide = new(
            @"전체|전부|모든|모두|곳곳|여러|흐름|구조|영향|분석|파악|호출|어디(?:서|에서|에|인지|야|지)|쓰는\s*(?:곳|데)|쓰이는|사용(?:하는|되는)\s*(?:곳|데|부분|코드)|찾아" +
            @"|\b(?:all|every(?:where|thing)?|whole|entire|across|throughout|where|usages?|call(?:s|ers?|ed)?|uses|flow|structure|architecture|overview|impact|affects?|depends?|dependencies|trace|analy[sz]e|analysis|find)\b", Options);

        // About what was said before, which someone else has not heard: "그건 왜 그래?", "why did you change that".
        static readonly Regex RefersBack = new(
            @"(?:^|[\s,.(])(?:그럼|그러면|그거|그건|그게|그걸|그것|이거|이건|이게|이걸|이것|저거|저건|방금|아까|위에|위의|위에서|앞에서|앞의|네가|니가|너가)(?=[\s,.?은는이가을를도만]|$)" +
            @"|(?:^|\s)[그이저]\s+(?:클래스|메서드|메소드|함수|코드|파일|부분|값|변수|로직|에러|오류|내용|결과)" +
            @"|\b(?:those|this(?!\s+(?:project|solution|repo|repository|code\s?base|folder|program|app))|above|earlier|previous(?:ly)?|you|your)\b|\b(?:that|it)\s*[?.!]?\s*$|^\s*(?:and|so|but|then)\b", Options);

        /// <summary>
        /// Whether a request is a question about code that takes many files to answer and can be understood without the conversation
        /// before it. In doubt it is not.
        /// </summary>
        public static bool TakesManyFiles(string request)
        {
            if (TellsToChange(request) || !Wide.IsMatch(request) || RefersBack.IsMatch(request)) return false;
            var route = Classify(request);
            return route.Found && route.Kind == Ask;
        }

        /// <summary>Whether a request names a SQLite file, or says that it is about a database file.</summary>
        public static bool NamesDatabase(string request) => Databases.IsMatch(request);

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
            return Instruction.IsMatch(text) || (text.Length == request.Length && DesignInstruction.IsMatch(text)) || ChangesTheScreen(text);
        }

        // "제품 코드는 고치지 마세요", "without changing the code". Not "테스트 코드는 고치지 말고".
        static readonly Regex CodeKept = new(
            @"(?<!테스트\s*)코드\s*(?:는|은|를|을|도)?\s*(?:절대로?\s*|전혀\s*)?(?:고치|수정하|바꾸|변경하|건드리|손대)지\s*(?:는\s*)?(?:말|마|않)|(?<!테스트\s*)코드(?:는|를)?\s*(?:수정|변경)\s*없이" +
            @"|\b(?:do not|don'?t|without|never)\s+(?:chang|edit|modif|fix|touch)\w*\s+(?:the\s+|any\s+|our\s+)?(?:(?!tests?\b)\w+\s+)?code\b", Options);

        // What else a request for tests can ask for: "기능을 만들고 테스트도", "a method with tests".
        static readonly Regex MoreThanTests = new(
            @"기능|버그|오류|메서드|함수|(?:와|과|및|하고|그리고|,)\s*(?:단위\s*)?테스트|테스트(?:\s*코드)?도|\b(?:feature|bug|method|function|class)\b|\b(?:and|with|plus)\s+(?:\w+\s+){0,3}tests?\b", Options);

        /// <summary>The request, one for tests, leaves the code as it is: it says so, or it asks for the tests alone.</summary>
        public static bool KeepsCode(string request)
        {
            if (CodeKept.IsMatch(request)) return true;
            var text = WithoutNegated(request);
            return Edits.Matches(text).Count == 1 && !MoreThanTests.IsMatch(text);
        }

        /// <summary>The request without what it says not to do.</summary>
        public static string WithoutNegated(string request) => Negated.Replace(request, " ");

        public static Route Classify(string request)
        {
            var text = WithoutNegated(request);
            bool negated = text.Length != request.Length;

            // "버그 원인만 찾아 줘. 고치지는 마": the bug is the topic, and what to do with it is said.
            bool edit = (!negated && FileCopyInstruction.IsMatch(text)) || Edits.IsMatch(negated ? Bugs.Replace(text, " ") : text) || Instruction.IsMatch(text) || (!negated && DesignInstruction.IsMatch(text)) || ChangesTheScreen(text), run = Runs.IsMatch(text), build = Builds.IsMatch(text);
            bool web = Webs.IsMatch(text), notes = Notes.IsMatch(text), question = Questions.IsMatch(text);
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
