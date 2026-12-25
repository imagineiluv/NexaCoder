using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// "100,000 or more" and "more than 100,000" differ in one value only, and small models mix them up: they write
    /// <c>total &gt; 100000</c> for both and find nothing wrong when they look at it again. This compares the words of the
    /// request with the comparisons in the change.
    /// </summary>
    public static class Boundaries
    {
        const string Number = @"(?<n>\d[\d,]*(?:\.\d+)?)";
        const string Unit = @"\s*(?<u>백만|천만|만|천|억)?\s*(?:[^\s\d.,]{1,4}\s*)?";
        const string Before = @"\s+[$€₩]?";
        const string After = @"(?:\s*[a-z%]{1,8})?\s+or\s+";

        // Whether the number itself goes with the higher values ("100 or more", "less than 100") or with the lower ones.
        static readonly (Regex Words, bool WithHigher)[] Phrases =
        {
            (Words(Number + Unit + "(?:이상|미만)"), true),
            (Words(Number + Unit + "(?:이하|초과)"), false),
            (Words(Number + Unit + @"보다\s*(?:더\s*)?(?:작|적|낮|짧)(?!지\s*않)"), true),
            (Words(Number + Unit + @"보다\s*(?:더\s*)?(?:크|큰|클|많|높|길|긴)(?!지\s*않)"), false),
            (Words(@"\b(?:at least|no less than|not less than|(?<!\bno )(?<!\bnot )(?:less than|fewer than|smaller than|below|under))" + Before + Number), true),
            (Words(@"\b(?:at most|no more than|not more than|up to|(?<!\bno )(?<!\bnot )(?:more than|greater than|larger than|above|over))" + Before + Number), false),
            (Words(Number + After + "(?:more|higher|above|over)\\b"), true),
            (Words(Number + After + "(?:less|fewer|lower|below)\\b"), false),
        };

        // "capacity가 1보다 작으면", "if `capacity` is less than 1": the name before the words above.
        static readonly Regex NameBefore = new(@"(?<![\w.])`?(?<name>[A-Za-z_][A-Za-z0-9_]{2,})`?(?:\s*(?:가|이|은|는))?(?:\s+(?:is|are|must be|has to be|should be))?\s*$", RegexOptions.CultureInvariant);

        static readonly Regex Constant = new(@"\b(?<name>[A-Za-z_]\w*)\s*=\s*(?<n>\d[\d_]*(?:\.\d+)?)[mMdDfFlLuU]*\s*;", RegexOptions.CultureInvariant);
        static readonly Regex Comment = new(@"//.*$", RegexOptions.CultureInvariant);

        // Not "=>", "<<", or the brackets of a generic type: the number or the name stands next to the sign.
        static readonly Regex Comparison = new(
            @"(?<left>[\w.]+(?:\([^()]*\))?)\s*(?<![=<>-])(?<sign><=|>=|<|>)(?![<>=])\s*(?<right>[\w.]+)", RegexOptions.CultureInvariant);

        static Regex Words(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// What to tell the model about comparisons in the added lines of <paramref name="diff"/> that put a number of the
        /// request on the wrong side, or null when there is none or it is not clear.
        /// </summary>
        public static string? Wrong(string request, string diff) => Wrong(request, () => diff);

        /// <param name="diff">Asked for only when the request has a limit.</param>
        public static string? Wrong(string request, Func<string> diff)
        {
            var limits = new Dictionary<decimal, (string Words, bool WithHigher)>();
            var unclear = new HashSet<decimal>();
            var named = new List<(string Name, string Words, decimal Value, bool WithHigher)>();
            foreach (var (words, withHigher) in Phrases)
            {
                foreach (Match match in words.Matches(request))
                {
                    if (Value(match.Groups["n"].Value.Replace(",", ""), match.Groups["u"].Value) is not { } value) continue;
                    if (limits.TryGetValue(value, out var known) && known.WithHigher != withHigher) unclear.Add(value);
                    else limits[value] = (match.Value.Trim(), withHigher);
                    var before = request.Substring(Math.Max(0, match.Index - 60), Math.Min(60, match.Index));
                    if (NameBefore.Match(before) is { Success: true } name) named.Add((name.Groups["name"].Value.Trim('_'), before.Substring(name.Index) + match.Value.Trim(), value, withHigher));
                }
            }

            if (limits.Count == 0) return null;
            var added = diff().Split('\n').Where(l => l.StartsWith("+", StringComparison.Ordinal) && !l.StartsWith("+++", StringComparison.Ordinal))
                .Select(l => Comment.Replace(l.Substring(1), "").Trim()).ToList();
            var constants = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var line in added)
            {
                foreach (Match match in Constant.Matches(line))
                {
                    if (Value(match.Groups["n"].Value.Replace("_", ""), "") is { } value) constants[match.Groups["name"].Value] = value;
                }
            }

            var notes = new List<string>();
            foreach (var limit in limits.Where(l => !unclear.Contains(l.Key)))
            {
                var wrong = new List<string>();
                bool right = false;
                foreach (Match match in added.SelectMany(l => Comparison.Matches(l).Cast<Match>()))
                {
                    var sign = match.Groups["sign"].Value;
                    bool atRight = Is(match.Groups["right"].Value, limit.Key), atLeft = Is(match.Groups["left"].Value, limit.Key);
                    if (atRight == atLeft) continue;

                    // "x >= 100" and "x < 100" keep 100 with the higher values; "100 <= x" is the first of these the other way round.
                    bool higher = atRight ? sign is ">=" or "<" : sign is "<=" or ">";
                    if (higher == limit.Value.WithHigher) right = true;
                    else wrong.Add(match.Value.Trim());
                }

                // One right and one wrong: probably two rules that share the number.
                if (right || wrong.Count == 0) continue;
                var number = Shown(limit.Key);
                var signs = limit.Value.WithHigher ? "\">=\" or \"<\"" : "\">\" or \"<=\"";
                notes.Add($"The request says \"{limit.Value.Words}\", so exactly {number} goes with the {(limit.Value.WithHigher ? "higher" : "lower")} values, " +
                          $"but your change has `{string.Join("`, `", wrong.Distinct())}`, which puts it on the other side. A comparison with {number} on its right needs {signs} here.");
            }

            // The same name compared with another number: "capacity가 1보다 작으면" and "capacity < 0".
            foreach (var limit in named.GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).Select(g => g.Single()).Where(l => l.Value == decimal.Truncate(l.Value)))
            {
                var asked = FirstOfHigher(limit.Value, limit.WithHigher);
                var other = new List<(string Text, decimal First)>();
                bool right = false;
                foreach (Match match in added.SelectMany(l => Comparison.Matches(l).Cast<Match>()))
                {
                    var sign = match.Groups["sign"].Value;
                    bool atLeft = IsNamed(match.Groups["left"].Value, limit.Name);
                    if (atLeft == IsNamed(match.Groups["right"].Value, limit.Name)) continue;

                    // What it is compared with may be the number of the request, when that is not known. The right number with the wrong sign is said above.
                    var value = Number(match.Groups[atLeft ? "right" : "left"].Value) ?? limit.Value;
                    var first = FirstOfHigher(value, atLeft ? sign is ">=" or "<" : sign is "<=" or ">");
                    if (value == limit.Value || value != decimal.Truncate(value) || first == asked) right = true;
                    else other.Add((match.Value.Trim(), first));
                }

                if (right || other.Count == 0) continue;
                var wrong = other[0];
                notes.Add($"The request says \"{limit.Words}\", but your change has `{wrong.Text}`, which treats {Shown(Math.Min(wrong.First, asked))} the other way. Compare with {Shown(limit.Value)}, as the request says.");
            }

            return notes.Count == 0 ? null : string.Join("\n", notes);

            bool Is(string text, decimal value) => Number(text) == value;

            decimal? Number(string text)
            {
                var name = text.Substring(text.LastIndexOf('.') + 1);
                if (constants.TryGetValue(name, out var constant)) return constant;
                return text.Length > 0 && char.IsDigit(text[0]) ? Value(text.Replace("_", "").TrimEnd('m', 'M', 'd', 'D', 'f', 'F', 'l', 'L', 'u', 'U'), "") : null;
            }
        }

        static bool IsNamed(string code, string name) => code.Substring(code.LastIndexOf('.') + 1).Trim('_').Equals(name, StringComparison.OrdinalIgnoreCase);

        /// <summary>The first whole number of the higher values: 1 for "less than 1" as well as for "0 or less".</summary>
        static decimal FirstOfHigher(decimal number, bool withHigher) => withHigher ? number : number + 1;

        static string Shown(decimal number) => number.ToString("#,0.####", CultureInfo.InvariantCulture);

        static decimal? Value(string number, string unit)
        {
            if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return null;
            decimal times = unit switch { "천" => 1000m, "만" => 10000m, "백만" => 1000000m, "천만" => 10000000m, "억" => 100000000m, _ => 1m };
            return value > decimal.MaxValue / times ? null : value * times;
        }
    }
}
