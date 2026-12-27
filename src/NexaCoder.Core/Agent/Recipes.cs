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
            ("build", new Regex(@"(?:빌드|컴파일).{0,30}(?:오류|에러|실패|안\s*돼|안\s*되|깨)|\bCS\d{4}\b|\b(?:build|compil\w*)\b.{0,30}\b(?:errors?|fail\w*|broken)\b", Options),
                "1. Call build and take the first error; later ones often come from it.\n" +
                "2. Read the code around that line, and the declaration of the name it is about.\n" +
                "3. Fix the cause. Do not delete code to silence an error.\n" +
                "4. Build again and go on until there are no errors."),
            (Bug, new Regex(@"버그|고쳐|고치|안\s*(?:돼|되|됨|나와)|잘못|틀리|틀려|깨져|깨지|죽어|죽는|크래시|실패하|(?:오류|에러|오작동|오버플로(?:우)?|언더플로(?:우)?|교착(?:상태)?|데드락|타임\s*아웃|메모리\s*누수|널\s*참조)(?:[을를]|[이가]\s*발생하는\s*문제[을를]?)?\s*(?:수정|해결|복구)|\b(?:bugs?|fix(?:es|ed)?|broken|crash\w*|wrong(?:ly)?|fails?|failing)\b", Options),
                "1. Find the code that does it, and read it with what calls it.\n" +
                "2. Reproduce the bug before fixing it. If a test project exists, create and run the exact failing test; record its full identity and why it failed.\n" +
                "3. Fix the cause with the smallest safe change; check nearby paths for the same mistake.\n" +
                "4. Run the same case again, then related tests. Missing, skipped or ambiguous results mean not verified; report only the scope actually run."),
            ("tests", new Regex(@"테스트.{0,10}(?:추가|작성|만들|써\s*줘|짜)|\b(?:add|write|create)\b.{0,30}\btests?\b", Options),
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
            ("feature", new Regex(@"추가|구현|만들|넣어|\b(?:add|implement|create|support|introduce)\b", Options),
                "1. Find the most similar thing that exists, and read it: the new code follows its structure, names and place.\n" +
                "2. Use todo_write for types, registration and tests. If a test project exists, add a test before changing production code and verify it fails for the intended reason.\n" +
                "3. Implement the smallest change that makes it pass; preserve existing behavior and call build.\n" +
                "4. Rerun the new test and related tests. Report exactly what ran and any verification that was unavailable."),
        };

        // A question about a bug or refactoring is not itself permission to edit. Keep explicit change instructions
        // (including a question followed by an actual edit request) and existing project-specific edit recipes.
        static readonly Regex ReadOnlyQuestion = new(@"^\s*(?:why|how|what|where|which|who|explain|describe|show|find|list|summari[sz]e)\b|왜|어떻게|설명해|알려\s*줘|알려\s*주|어디", Options);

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
            return BuiltIn.Where(r => r.Signs.IsMatch(text)).Select(r => r.Kind).FirstOrDefault();
        }

        static bool CanApply(string request)
        {
            var route = RuleClassifier.Classify(request);
            return route.Found && route.Groups.Contains(ToolGroups.Edit) &&
                (!ReadOnlyQuestion.IsMatch(RuleClassifier.WithoutNegated(request)) || RuleClassifier.TellsToChange(request));
        }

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
