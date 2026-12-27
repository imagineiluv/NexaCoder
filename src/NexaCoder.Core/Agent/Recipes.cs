using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A few steps for a common kind of request ("fix a bug", "rename"), put just before it: small models do each step well and
    /// plan badly (agent.recipes). A repository adds its own in AGENTS.md, under "## Recipe: name (word, word)", or as wiki pages
    /// with the tag recipe.
    /// </summary>
    public sealed class Recipes
    {
        public const string Bug = "bug";
        internal const string Feature = "feature";
        const string Tests = "tests";

        const int MaxChars = 1500;
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // The first that fits is taken.
        static readonly (string Kind, Regex Signs, string Steps)[] BuiltIn =
        {
            ("rename", new Regex(@"이름[을를]?\s.{0,40}(?:바꿔|바꾸|변경|고쳐)|개명|\brenam(?:e|ing)\b", Options),
                "1. Find the symbol with find_symbol.\n" +
                "2. Rename it with rename_symbol: one call changes every use.\n" +
                "3. Change what its result lists as left over (comments, strings, XAML), if it means the same thing.\n" +
                "4. Call build."),
            ("build", new Regex(@"(?:빌드|컴파일).{0,30}(?:오류|에러|실패|안\s*(?:돼|되|됨|됩|된)|깨)|\bCS\d{4}\b|\b(?:build|compil\w*)\b.{0,30}\b(?:errors?|fail\w*|broken)\b", Options),
                "1. Call build and take the first error; later ones often come from it.\n" +
                "2. Read the code around that line, and the declaration of the name it is about.\n" +
                "3. Fix the cause. Do not delete code to silence an error.\n" +
                "4. Build again and go on until there are no errors."),
            (Bug, new Regex(@"버그|고쳐|고치|안\s*(?:돼|되|됨|됩|된|나와|나옵)|잘못|틀리|틀려|틀립|틀린|깨져|깨지|죽어|죽는|크래시|실패하|(?:오류|에러|오작동|오버플로(?:우)?|언더플로(?:우)?|교착(?:상태)?|데드락|타임\s*아웃|메모리\s*누수|널\s*참조)(?:[을를]|[이가]\s*발생하는\s*문제[을를]?)?\s*(?:수정|해결|복구)|\b(?:bugs?|fix(?:es|ed)?|broken|crash\w*|wrong(?:ly)?|fails?|failing)\b", Options),
                "1. Find the code that does it, and read it with what calls it.\n" +
                "2. Reproduce the bug before fixing it. If a test project exists, create and run the exact failing test; record its full identity and why it failed.\n" +
                "3. Fix the cause with the smallest safe change; check nearby paths for the same mistake.\n" +
                "4. Run the same case again, then related tests. Missing, skipped or ambiguous results mean not verified; report only the scope actually run."),
            (Tests, new Regex(@"테스트.{0,10}(?:추가|작성|만들|써\s*줘|짜)|\b(?:add|write|create)\b.{0,30}\btests?\b", Options),
                "1. Read the code under test, and one existing test class to copy its style, framework and names.\n" +
                "2. Cover the normal case, the limits (empty, zero, null) and each error the code reports.\n" +
                "3. Run them with test and the class name as filter.\n" +
                "4. When a test fails, find out whether the test or the code is wrong before changing either. Do not change the code to fit a test without saying so."),
            ("ui", new Regex(@"(?:UI|UX|화면|대시보드).{0,30}(?:디자인|레이아웃|접근성|사용성|시각화|UX|UI\s*개선)|\b(?:ui|ux|screen|dashboard|user interface)\b.{0,40}\b(?:design|layout|accessibility|usability|visual hierarchy)\b|\b(?:design|layout|accessibility|usability)\b.{0,40}\b(?:ui|ux|screen|dashboard)\b|\b(?:improve|redesign|revamp)\b.{0,50}\b(?:ui|ux|dashboard|screen|user interface)\b", Options),
                "1. Read the existing view, ViewModel and shared components; identify the workflow and existing design system.\n" +
                "2. Improve hierarchy, spacing, contrast and keyboard focus in the existing framework. Keep bindings, data, warnings and commands intact.\n" +
                "3. Cover loading, empty, error, disabled and long-text states at supported sizes. Avoid unnecessary visual effects.\n" +
                "4. Build, run available UI checks and inspect the actual screen if possible. Report unverified states; do not invent screenshots."),
            ("architecture", new Regex(@"(?:아키텍처|모듈\s*경계).{0,30}(?:개선|리팩|재설계|변경|정리)|\b(?:refactor|restructure|improve|redesign|update)\b.{0,60}\b(?:architecture|module boundaries)\b|\barchitecture\b.{0,35}\b(?:refactor|improvement|restructure|redesign)\b", Options),
                "1. Locate the pain point, callers and module boundary; identify public contracts and current behavior.\n" +
                "2. Compare small extraction versus larger redesign; choose the smallest change that improves cohesion. Record compatibility and rollback constraints.\n" +
                "3. Establish tests at the public boundary; migrate one slice at a time and keep existing callers working.\n" +
                "4. Rerun the same baseline and regression tests. Report actual scope, remaining migration risks and unavailable checks."),
            ("refactor", new Regex(@"리팩|정리해|분리|추출|나눠|옮겨|옮기|\b(?:refactor\w*|extract|split|clean\s?up|simplify|move)\b", Options),
                "1. Call find_references for what you will move or change, and read those places.\n" +
                "2. Record a baseline with relevant existing tests before the refactor; identify the behavior to preserve.\n" +
                "3. For moving a top-level C# class to a new file, use move_symbol once if offered, after reading the source; do not manually create the destination or delete the source first. If refused, inspect why. For other refactors change one thing at a time. Build after each step; preserve behavior and public contracts.\n" +
                "4. Run the same tests again. Related tests are not the full suite; report the tested scope and any unverified behavior."),
            (Feature, new Regex(@"추가|구현|만들|넣어|(?:보여|표시해|띄워)\s*(?:줘|주)|(?:보이|나오|뜨|사라지)게\s*(?:해|만들어)|\b(?:add|implement|create|support|introduce)\b", Options),
                "1. Find the most similar thing that exists, and read it: the new code follows its structure, names and place.\n" +
                "2. Use todo_write for types, registration and tests. If a test project exists, add a test before changing production code and verify it fails for the intended reason.\n" +
                "3. Implement the smallest change that makes it pass; preserve existing behavior and call build.\n" +
                "4. Rerun the new test and related tests. Report exactly what ran and any verification that was unavailable."),
        };

        // A question about a bug or refactoring is not itself permission to edit. Keep explicit change instructions
        // (including a question followed by an actual edit request) and existing project-specific edit recipes.
        static readonly Regex ReadOnlyQuestion = new(@"^\s*(?:why|how|what|where|which|who|explain|describe|show|find|list|summari[sz]e)\b|왜|어떻게|설명해|알려\s*줘|알려\s*주|어디", Options);

        // Words of a bug that a request for something else has too: "실패하면 다시 해 보는 도우미를 추가", "잘못된 줄은 건너뜁니다", "부르는 곳도 고치고".
        static readonly Regex WeakBugSigns = new(
            @"실패하(?:면|거나|더라도|여도|지)|(?:실패|잘못)(?:한|된|했을)(?=\s)|고쳐|고치|안\s*(?:돼|되|됨|됩|된)|\b(?:if|when|once|until|after|on)\b[^.\r\n]{0,40}?\bfail\w*|\b(?:broken|wrong|failing)\s+(?:lines?|rows?|values?|input|entr\w+|records?)\b|\bfix(?:es|ed)?\b", Options);

        // What is asked for is said by the verb: "... 추가해 주세요". The first one, for the rest is about details.
        static readonly Regex MainVerb = new(@"(?<verb>[^\s.,:;!?]+)\s*(?:주세요|주십시오|주시|주실|줘|주라)|(?:^|[.!?]\s+|\n)\s*(?:please\s+|can you\s+|could you\s+)?(?<verb>fix|repair|correct|find|add|implement|create|introduce|write|support|refactor|extract|split|move|simplify)\b", Options);
        static readonly Regex Adds = new(@"^(?:추가해|구현해|만들어|넣어|작성해|add|implement|create|introduce|write|support)$", Options);
        static readonly Regex Moves = new(@"^(?:옮겨|분리해|추출해|나눠|나누어|합쳐|정리해|리팩\w*|refactor|extract|split|move|simplify)$", Options);

        // "... 메서드를 추가하고 테스트도 작성해 주세요": what stands before the tests is asked for too, unless it is only to be looked at.
        static readonly Regex AskedBefore = new(@"(?:추가|구현|작성|분리|추출|정리|변경|수정|지원)하고\s|(?:만들|넣|옮기|나누|바꾸)고\s", Options);
        static readonly Regex Looks = new(@"^(?:읽어|봐|확인해|살펴|살펴봐|찾아|알려|설명해|분석해|검토해|find)$", Options);
        static readonly Regex CodeAndTests = new(@"\b(?:add|write|create)\b[^.\r\n]{0,30}(?<!\btests? )\b(?:method|class|property|function|option|service|form|window|screen)\b[^.\r\n]{0,20}\b(?:and|with|plus)\b[^.\r\n]{0,15}\btests?\b", Options);

        static readonly Regex Section = new(@"^#{2,6}[ \t]*(?:recipe|레시피)[ \t]*:[ \t]*(?<name>[^(\r\n]+?)[ \t]*(?:\((?<words>[^)\r\n]*)\))?[ \t]*\r?\n(?<text>.*?)(?=^#|\z)",
            Options | RegexOptions.Multiline | RegexOptions.Singleline);

        static readonly Regex FrontMatter = new(@"\A---\r?\n.*?\r?\n---\r?\n", RegexOptions.Singleline | RegexOptions.CultureInvariant);

        readonly ProjectInstructions? _instructions;
        readonly ProjectWiki? _wiki;

        public Recipes(ProjectInstructions? instructions = null, ProjectWiki? wiki = null)
        {
            _instructions = instructions;
            _wiki = wiki;
        }

        /// <summary>Whether the built-in recipes are used; those of the repository are, unless agent.recipes is "off".</summary>
        public static bool IsOn(NexaConfig config) => Setting(config) switch
        {
            "on" => true,
            "off" => false,
            _ => ModelProfile.For(config) == ModelProfile.Small,
        };

        static string Setting(NexaConfig config) => (config.Agent.Recipes ?? "").Trim().ToLowerInvariant();

        /// <summary>The kind of change a request asks for, or null when it asks for none or does not say.</summary>
        public static string? KindOf(string request)
        {
            if (!CanApply(request)) return null;
            var text = RuleClassifier.WithoutNegated(request);

            // "단위 테스트를 tests/Shop.Tests에 추가해 주세요": with a folder between the words the signs below take it for a feature, and the steps say to look for the most similar one.
            if (CodingAgent.AsksForTests(request) && RuleClassifier.KeepsCode(request)) return Tests;
            var kind = KindBySigns(text);
            if (kind == Tests) return KindBeforeTests(text) ?? Tests;
            if (kind != Bug || MainVerb.Match(text) is not { Success: true } ask) return kind;

            // A bug has a procedure of its own: a test that fails first, and several answers for the fix. For a new class both are in the way.
            var verb = ask.Groups["verb"].Value;
            if (!Adds.IsMatch(verb) && !Moves.IsMatch(verb)) return kind;
            var other = KindBySigns(WeakBugSigns.Replace(text, " "));
            return other == Bug ? kind : Moves.IsMatch(verb) ? "refactor" : other ?? Feature;
        }

        static bool CanApply(string request)
        {
            var route = RuleClassifier.Classify(request);
            return route.Found && route.Groups.Contains(ToolGroups.Edit) &&
                (!ReadOnlyQuestion.IsMatch(RuleClassifier.WithoutNegated(request)) || RuleClassifier.TellsToChange(request));
        }

        /// <summary>For a request for tests: the kind of the change that it asks for as well, or null when it is about tests only.</summary>
        static string? KindBeforeTests(string text)
        {
            var before = text.Substring(0, BuiltIn.First(r => r.Kind == Tests).Signs.Match(text).Index);
            bool asked = AskedBefore.IsMatch(before + " ") || MainVerb.Matches(before).Cast<Match>().Any(m => !Looks.IsMatch(m.Groups["verb"].Value));
            return asked ? KindBySigns(before) ?? Feature : CodeAndTests.IsMatch(text) ? Feature : null;
        }

        static string? KindBySigns(string text) => BuiltIn.Where(r => r.Signs.IsMatch(text)).Select(r => r.Kind).FirstOrDefault();

        /// <summary>The note for a request, or null when no recipe fits.</summary>
        public string? For(string request, NexaConfig config)
        {
            if (Setting(config) == "off" || !CanApply(request)) return null;
            var kind = KindOf(request);
            var text = RuleClassifier.WithoutNegated(request);
            foreach (var (name, words, steps) in Own())
            {
                bool fits = name.Equals(kind, StringComparison.OrdinalIgnoreCase) || words.Any(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
                if (fits) return Note(name, steps);
            }

            return kind is null || !IsOn(config) ? null : Note(kind, BuiltIn.First(r => r.Kind == kind).Steps);
        }

        static string Note(string name, string steps) =>
            $"Steps that work well for a request of this kind ({name}). Leave out what does not apply; the request itself comes first:\n{steps}";

        /// <summary>The repository's recipes: of AGENTS.md first, then of the wiki.</summary>
        IEnumerable<(string Name, IReadOnlyList<string> Words, string Steps)> Own()
        {
            foreach (Match m in Section.Matches((_instructions?.Text ?? "") + "\n"))
            {
                var steps = Clip(m.Groups["text"].Value);
                if (steps.Length > 0) yield return (m.Groups["name"].Value.Trim(), Words(m.Groups["words"].Value.Split(',')), steps);
            }

            if (_wiki is null) yield break;
            foreach (var page in _wiki.Pages.Where(p => p.Tags.Any(IsTag)))
            {
                var steps = Clip(FrontMatter.Replace(page.Text, ""));
                if (steps.Length > 0) yield return (page.Title, Words(page.Tags.Where(t => !IsTag(t))), steps);
            }
        }

        static bool IsTag(string tag) => tag.Trim().TrimStart('#').ToLowerInvariant() is "recipe" or "레시피";

        static IReadOnlyList<string> Words(IEnumerable<string> words) => words.Select(w => w.Trim().TrimStart('#')).Where(w => w.Length > 1).ToList();

        static string Clip(string text)
        {
            text = text.Trim();
            if (text.Length <= MaxChars) return text;
            int line = text.LastIndexOf('\n', MaxChars);
            return text.Substring(0, line > 0 ? line : MaxChars).TrimEnd();
        }
    }
}
