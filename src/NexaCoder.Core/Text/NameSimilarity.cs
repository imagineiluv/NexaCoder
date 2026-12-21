using System;
using System.Collections.Generic;
using System.Linq;

namespace NexaCoder.Core.Text
{
    /// <summary>Finds the names closest to one that does not exist, for "did you mean" hints.</summary>
    public static class NameSimilarity
    {
        /// <summary>The candidates most like <paramref name="name"/>, best first; none when nothing is close.</summary>
        public static IReadOnlyList<string> Closest(string name, IEnumerable<string> candidates, int max = 3, double threshold = 0.55) =>
            candidates.Distinct(StringComparer.Ordinal)
                .Select(c => (Name: c, Score: Score(name, c)))
                .Where(x => x.Score >= threshold)
                .OrderByDescending(x => x.Score).ThenBy(x => x.Name, StringComparer.Ordinal)
                .Take(max).Select(x => x.Name).ToList();

        /// <summary>1 for the same name apart from case and underscores, 0 for nothing in common.</summary>
        public static double Score(string a, string b)
        {
            a = Fold(a);
            b = Fold(b);
            if (a.Length == 0 || b.Length == 0) return 0;
            if (a == b) return 1;
            int longest = Math.Max(a.Length, b.Length), shortest = Math.Min(a.Length, b.Length);
            double score = 1 - (double)Distance(a, b) / longest;

            // "Submit" for "SubmitAsync", "Total" for "GetTotal".
            if (shortest >= 3 && (a.Contains(b) || b.Contains(a))) score = Math.Max(score, 0.6 + 0.3 * shortest / longest);
            return score;
        }

        static string Fold(string s) => s.Replace("_", "").Replace("-", "").ToLowerInvariant();

        /// <summary>How many letters to add, remove, change or swap with the next to turn one name into the other.</summary>
        public static int Distance(string a, string b)
        {
            var beforePrevious = new int[b.Length + 1];
            var previous = Enumerable.Range(0, b.Length + 1).ToArray();
            var current = new int[b.Length + 1];
            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) current[j] = Math.Min(current[j], beforePrevious[j - 2] + 1);
                }

                var free = beforePrevious;
                beforePrevious = previous;
                previous = current;
                current = free;
            }

            return previous[b.Length];
        }
    }
}
