using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NexaCoder.Core.Text
{
    public sealed record DiffResult(string Text, int Added, int Removed, int FirstChangedNewLine, int LastChangedNewLine);

    /// <summary>Line-based unified diff for permission previews and edit summaries.</summary>
    public static class LineDiff
    {
        const long MaxCells = 4_000_000;

        public static DiffResult Unified(string oldText, string newText, string path, int context = 2, int maxLines = 120)
        {
            var a = Split(oldText);
            var b = Split(newText);

            int prefix = 0;
            while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix]) prefix++;
            int suffix = 0;
            while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[a.Length - 1 - suffix] == b[b.Length - 1 - suffix]) suffix++;

            var ops = new List<(char Op, string Line)>(a.Length + b.Length);
            for (int i = 0; i < prefix; i++) ops.Add((' ', a[i]));
            var midA = a.SubArray(prefix, (a.Length - suffix));
            var midB = b.SubArray(prefix, (b.Length - suffix));
            if ((long)midA.Length * midB.Length <= MaxCells) ops.AddRange(Lcs(midA, midB));
            else
            {
                foreach (var l in midA) ops.Add(('-', l));
                foreach (var l in midB) ops.Add(('+', l));
            }

            for (int i = a.Length - suffix; i < a.Length; i++) ops.Add((' ', a[i]));

            int added = ops.Count(o => o.Op == '+');
            int removed = ops.Count(o => o.Op == '-');

            // New-file line range touched by the change (1-based), for showing the result to the model.
            int firstNew = prefix + 1;
            int lastNew = Math.Max(firstNew, b.Length - suffix);

            var sb = new StringBuilder();
            sb.Append("--- a/").Append(path).Append('\n').Append("+++ b/").Append(path).Append('\n');
            int written = 0;
            foreach (var (start, end) in Hunks(ops, context))
            {
                int oldStart = 1, newStart = 1;
                for (int i = 0; i < start; i++)
                {
                    if (ops[i].Op != '+') oldStart++;
                    if (ops[i].Op != '-') newStart++;
                }

                int oldCount = 0, newCount = 0;
                for (int i = start; i <= end; i++)
                {
                    if (ops[i].Op != '+') oldCount++;
                    if (ops[i].Op != '-') newCount++;
                }

                sb.Append($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@\n");
                for (int i = start; i <= end; i++)
                {
                    if (written++ >= maxLines)
                    {
                        sb.Append("... (diff truncated)\n");
                        return new DiffResult(sb.ToString(), added, removed, firstNew, lastNew);
                    }

                    sb.Append(ops[i].Op).Append(ops[i].Line).Append('\n');
                }
            }

            return new DiffResult(sb.ToString(), added, removed, firstNew, lastNew);
        }

        static string[] Split(string text) =>
            text.Length == 0 ? Array.Empty<string>() : (text.EndsWith('\n') ? text.Substring(0, text.Length - 1) : text).Split('\n');

        static IEnumerable<(int Start, int End)> Hunks(List<(char Op, string Line)> ops, int context)
        {
            int i = 0;
            while (i < ops.Count)
            {
                while (i < ops.Count && ops[i].Op == ' ') i++;
                if (i >= ops.Count) yield break;
                int start = Math.Max(0, i - context);
                int lastChange = i;
                int j = i;
                while (j < ops.Count)
                {
                    if (ops[j].Op != ' ') lastChange = j;
                    else if (j - lastChange > context * 2) break;
                    j++;
                }

                int end = Math.Min(ops.Count - 1, lastChange + context);
                yield return (start, end);
                i = end + 1;
            }
        }

        static List<(char, string)> Lcs(string[] a, string[] b)
        {
            var dp = new int[a.Length + 1, b.Length + 1];
            for (int i = a.Length - 1; i >= 0; i--)
            {
                for (int j = b.Length - 1; j >= 0; j--)
                {
                    dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            var result = new List<(char, string)>(a.Length + b.Length);
            int x = 0, y = 0;
            while (x < a.Length && y < b.Length)
            {
                if (a[x] == b[y])
                {
                    result.Add((' ', a[x]));
                    x++;
                    y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    result.Add(('-', a[x++]));
                }
                else
                {
                    result.Add(('+', b[y++]));
                }
            }

            while (x < a.Length) result.Add(('-', a[x++]));
            while (y < b.Length) result.Add(('+', b[y++]));
            return result;
        }
    }
}
