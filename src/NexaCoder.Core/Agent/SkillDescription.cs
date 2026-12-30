using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Whether a request is about a skill that says so only in its name and description, as skills written for other agents do:
    /// "Use when exporting reports to PDF" and "청구서를 pdf로 내보내 주세요". One common word is not enough for that.
    /// </summary>
    static class SkillDescription
    {
        /// <summary>What the words of the request have to add up to.</summary>
        public const int Enough = 2;

        // Every request and every description may have them.
        static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
        {
            "use", "used", "using", "when", "whenever", "this", "that", "these", "those", "the", "and", "for", "with", "from", "into", "not", "are", "was", "has", "have", "how", "what", "any", "all",
            "user", "users", "ask", "want", "need", "should", "must", "also", "such", "like", "other", "skill", "guide", "guideline", "help", "helper", "tool", "task", "request", "trigger", "about",
            "add", "change", "create", "write", "make", "update", "fix", "edit", "remove", "delete", "implement", "new", "work", "code", "coding", "file", "class", "method", "function", "project",
            "repository", "repo", "app", "application", "program", "style", "pattern", "best", "practice", "rule", "standard", "review", "build", "run", "general", "common", "good", "please", "you", "your",
            "사용", "스킬", "안내", "경우", "요청", "작업", "추가", "수정", "변경", "작성", "삭제", "구현", "만들", "만드", "고치", "고쳐", "바꾸", "바꿔", "코드", "파일", "기능", "클래스", "메서드", "프로젝트", "저장소",
            "사용자", "규칙", "방법", "위한", "위해", "대한", "대해", "관련", "주세요", "합니다", "됩니다", "있습니다", "없습니다", "입니다", "하는", "되는", "있는", "없는", "해야", "하고", "할때", "새로", "모든", "다른", "우리",
        };

        static readonly Regex Word = new(@"[A-Za-z][A-Za-z0-9#]+|[가-힣]{2,}", RegexOptions.CultureInvariant);
        static readonly Regex Hump = new(@"(?<=[a-z0-9])(?=[A-Z])", RegexOptions.CultureInvariant);
        static readonly Regex Particle = new(@"(?<=[가-힣]{2})(?:으로부터|에서는|에서도|에게서|으로는|으로|에서|에게|에는|에도|까지|부터|처럼|마다|보다|이나|이란|과|와|을|를|이|가|은|는|의|에|도|로|만|나)$", RegexOptions.CultureInvariant);

        /// <summary>How much of the skill the request is about: 2 for a word of its name, 1 for one of its description.</summary>
        public static int Score(string name, string description, string request)
        {
            var asked = Words(request);
            var inName = Words(Hump.Replace(name, " "));
            var inDescription = Words(description).Where(w => !inName.Any(n => Same(n, w))).ToList();
            return 2 * inName.Count(w => asked.Any(a => Same(a, w))) + inDescription.Count(w => asked.Any(a => Same(a, w)));
        }

        static IReadOnlyList<string> Words(string text) =>
            Word.Matches(text).Cast<Match>().Select(m => Stem(m.Value)).Where(w => w.Length >= 2 && !IsCommon(w)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        static bool IsCommon(string word) => Common.Contains(word) || (IsHangul(word[0]) && word.Length > 2 && Common.Contains(word.Substring(0, 2)) && word.Length <= 4);

        /// <summary>"reports" and "exporting" as "report" and "export", "보고서를" as "보고서".</summary>
        static string Stem(string word)
        {
            if (IsHangul(word[0])) return Particle.Replace(word, "");
            word = word.ToLowerInvariant();
            foreach (var end in new[] { "ing", "ies", "ed", "es", "s" })
            {
                if (word.Length - end.Length < 3 || !word.EndsWith(end, StringComparison.Ordinal) || word.EndsWith("ss", StringComparison.Ordinal)) continue;
                word = word.Substring(0, word.Length - end.Length) + (end == "ies" ? "y" : "");
                break;
            }

            return word.Length > 4 && word.EndsWith("e", StringComparison.Ordinal) ? word.Substring(0, word.Length - 1) : word;
        }

        /// <summary>The same word; a Korean one may go on in another way: "내보낼" and "내보내는".</summary>
        static bool Same(string a, string b)
        {
            if (!IsHangul(a[0]) || !IsHangul(b[0])) return a.Equals(b, StringComparison.OrdinalIgnoreCase);
            int length = Math.Min(a.Length, b.Length);
            return string.CompareOrdinal(a, 0, b, 0, length - 1) == 0 && Open(a[length - 1]) == Open(b[length - 1]);
        }

        /// <summary>The syllable without its final consonant: 낼 and 내 are 내.</summary>
        static char Open(char syllable) => IsHangul(syllable) ? (char)(syllable - (syllable - '가') % 28) : syllable;

        static bool IsHangul(char c) => c is >= '가' and <= '힣';
    }
}
