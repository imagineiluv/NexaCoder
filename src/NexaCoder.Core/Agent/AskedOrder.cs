using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// "... 이름순으로 돌려줍니다", "sorted by date": the last part of a request, which small models leave out. The code builds, a list of
    /// two or three items in a test comes out in order by chance, and the model finds nothing when it looks at its change again.
    /// </summary>
    public static class AskedOrder
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // Not "순서대로" (one after the other), "우선순위", "단순", and not the alignment of a text or a column.
        static readonly Regex Asked = new(
            @"(?:이름|제목|날짜|일자|일시|시간|시각|번호|코드|금액|가격|수량|개수|크기|길이|점수|등록|생성|수정|최신|최근|오래된|가나다|알파벳|사전|오름차|내림차|높은|낮은|많은|적은|큰|작은|빠른|늦은|이른|비싼|싼|긴|짧은)\s?순(?![서위])" +
            @"|(?<!(?:왼쪽|오른쪽|가운데|중앙|양쪽|좌측|우측|수직|수평|세로|가로)(?:으로)?\s?)정렬(?:해|하여|한|된|되어|하고|합니다|됩니다)" +
            @"|\b(?:sort(?:ed)?|order(?:ed)?) (?:them |it |the \w+ )?(?:alphabetically|by \w+)\b|\bin (?:alphabetical|ascending|descending|chronological) order\b", Options);

        static readonly Regex Sorts = new(@"OrderBy|ThenBy|\bSort|Sorted|\bComparer?\b|\.CompareTo\(|\border\s+by\b|\borderby\b|\.Order\(|\.OrderDescending\(|\.Max(?:By)?\(|\.Min(?:By)?\(", Options);

        /// <summary>What to say when a request for something new asks for an order and none of the changed code sorts; else null.</summary>
        public static string? Missing(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            if (Asked.Match(request) is not { Success: true } asked || Recipes.KindOf(request) != Recipes.Feature) return null;
            var code = files.Where(f => f.Exists && f.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !BugReproduction.IsTestFile(display(f.Target))).ToList();
            if (code.Count == 0) return null;
            try
            {
                if (code.Any(f => Sorts.IsMatch(TextFile.Read(f.Target).Text))) return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null; // only a hint
            }

            return $"The request asks for an order (\"{asked.Value}\"), and nothing in {string.Join(", ", code.Take(3).Select(f => display(f.Target)))} sorts: no OrderBy and no Sort. " +
                   "Unless the order is made in another place, add it, and check it in the test with items that are not in order already.";
        }
    }
}
