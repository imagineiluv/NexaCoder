using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Three mistakes of code that reads lines and takes them apart, which can be seen without running it. An 8B model read "product;count" lines: it looked for the # before
    /// it took the spaces off, let RemoveEmptyEntries drop the empty column it then counted, and kept the spaces around the product. Build and tests passed, and shown
    /// the change once more it said OK.
    /// </summary>
    static class TextParts
    {
        const RegexOptions Options = RegexOptions.CultureInvariant;

        /// <summary>Up to the end of the statement; the separator itself may be a semicolon.</summary>
        const string Rest = @"(?:[^;]|(?<=['""]);(?=['""]))*?";

        static readonly Regex Splits = new(@"(?:\bvar|\bstring\[\]\??)\s+(?<v>\w+)\s*=\s*(?<call>" + Rest + @"\.Split\s*\(" + Rest + @"\))\s*;(?!['""])", Options);

        /// <summary>What parts the columns of data. An empty part of a path or between words means nothing, and a version has no spaces.</summary>
        static readonly Regex Separator = new(@"(?<q>['""])(?<c>[;,|:=]|\\t)\k<q>", Options);

        static readonly Regex Checks = new(@"(?<![.\w])(?<v>[a-z_]\w*)(?:\.StartsWith\(\s*(?:""(?<start>[^""\s\\][^""\n]*)""|'(?<start>[^'\s\\])')|\.Length\s*==\s*0\b|\s*==\s*(?:""""|string\.Empty\b))|\bstring\.IsNullOrEmpty\(\s*(?<v>[a-z_]\w*)\s*\)", Options | RegexOptions.IgnoreCase);

        /// <summary>Another member begins: a variable of the same name there is another one.</summary>
        static readonly Regex NextMember = new(@"^\s*(?:public|private|internal|protected|static)\b", Options | RegexOptions.Multiline);

        static readonly Regex SpacesDoNotCount = new(
            @"(?:공백|여백|스페이스)[^.\n]{0,12}(?:무시|제거|떼|없애|빼|뺀|뺍|잘라|지우|지웁)|\btrim|\b(?:ignor|strip|remov|without)\w*[^.\n]{0,25}\b(?:spaces?|white\s?space|blanks)\b|\b(?:spaces?|white\s?space|blanks)\b[^.\n]{0,40}\b(?:ignored|removed|stripped|trimmed)\b",
            Options | RegexOptions.IgnoreCase);

        /// <summary>What is wrong with the way the changed code takes a text apart, a line for each.</summary>
        public static List<string> Wrong(string request, IEnumerable<ChangedFile> files, Func<string, string> display)
        {
            var found = new List<string>();
            foreach (var (name, text, before) in AskedCharacters.Code(files, display))
            {
                bool isNew(int at) => !before.Contains(LineOf(text, at));
                int line(int at) => text.Take(at).Count(c => c == '\n') + 1;

                foreach (var split in Splits.Matches(text).Cast<Match>().Where(m => isNew(m.Index)))
                {
                    var (parts, call) = (split.Groups["v"].Value, split.Groups["call"].Value);
                    var after = Member(text, split.Index + split.Length);
                    if (Separator.Match(call.Substring(call.LastIndexOf(".Split", StringComparison.Ordinal))) is not { Success: true } data) continue;
                    var separator = data.Groups["c"].Value;
                    if (call.Contains("RemoveEmptyEntries") && Regex.Match(after, $@"\b{parts}\.Length\s*(?:[!=<>]=|[<>])\s*(?:[2-9]|\d\d)") is { Success: true } count)
                    {
                        found.Add($"{name}: RemoveEmptyEntries in line {line(split.Index)} drops empty parts before line {line(split.Index + split.Length + count.Index)} counts them: \"a{separator}{separator}b\" has 2 parts then, and \"{separator}b\" only 1. " +
                                  "Split without RemoveEmptyEntries, so that an empty part is seen.");
                    }

                    if (!SpacesDoNotCount.IsMatch(request) || call.Contains("Trim(") && call.IndexOf("Trim(", StringComparison.Ordinal) > call.IndexOf(".Split", StringComparison.Ordinal) || call.Contains("TrimEntries")) continue;
                    if (Regex.Matches(after, $@"(?<by>\w+)?(?<open>\s*\(\s*|\s*=\s*)?(?<![\w.]){parts}\[(?<n>\d+)\](?!\s*\.Trim\()").Cast<Match>().FirstOrDefault(u => KeepsSpaces(u, after)) is { } used)
                    {
                        var part = $"{parts}[{used.Groups["n"].Value}]";
                        found.Add($"{name}: the request says that spaces around a value do not count, and line {line(split.Index + split.Length + used.Index + used.Length - 1)} takes {part} with its spaces: \"a {separator} b\" gives \"a \". Write {part}.Trim().");
                    }
                }

                foreach (var check in Checks.Matches(text).Cast<Match>().Where(m => isNew(m.Index)))
                {
                    var v = check.Groups["v"].Value;
                    var example = check.Groups["start"].Value;
                    bool asked = SpacesDoNotCount.IsMatch(request);
                    if (example.Length == 0 && !asked) continue; // often only a guard against null
                    var trims = new Regex($@"(?<![.\w]){v}\s*=\s*{v}\.Trim(?:Start)?\(\)\s*;" + (asked ? $@"|=\s*{v}\.Trim(?:Start)?\(\)\s*;" : ""), Options);
                    int start = NextMember.Matches(text.Substring(0, check.Index)).Cast<Match>().LastOrDefault()?.Index ?? 0;
                    if (trims.IsMatch(text.Substring(start, check.Index - start)) || trims.Match(Member(text, check.Index + check.Length)) is not { Success: true } trim) continue;
                    if (line(check.Index) == line(check.Index + check.Length + trim.Index)) continue;
                    found.Add($"{name}: line {line(check.Index)} checks {v}{(example.Length > 0 ? $".StartsWith(\"{example}\")" : " for an empty text")} before line {line(check.Index + check.Length + trim.Index)} takes the spaces off: " +
                              $"{(example.Length > 0 ? $"\"  {example}\" does not start with \"{example}\"" : "a text of spaces is not empty yet")}. Trim first, then check.");
                    break;
                }
            }

            return found;
        }

        /// <summary>Not a part that is only read as a number, or that is trimmed later.</summary>
        static bool KeepsSpaces(Match use, string code)
        {
            var (by, open) = (use.Groups["by"].Value, use.Groups["open"].Value.Trim());
            if (open == "(") return !by.EndsWith("Parse", StringComparison.Ordinal) && by is not ("IsNullOrEmpty" or "IsNullOrWhiteSpace" or "if" or "ToInt32" or "ToDecimal" or "ToDouble");
            return open != "=" || !Regex.IsMatch(code, $@"\b{by}\.Trim\(|Parse\(\s*{by}\b");
        }

        /// <summary>The code from a place to the end of its member.</summary>
        static string Member(string text, int from)
        {
            var rest = text.Substring(from);
            return NextMember.Match(rest) is { Success: true } next ? rest.Substring(0, next.Index) : rest;
        }

        static string LineOf(string text, int at)
        {
            int start = at == 0 ? 0 : text.LastIndexOf('\n', at - 1) + 1, end = text.IndexOf('\n', at);
            return text.Substring(start, (end < 0 ? text.Length : end) - start).Trim();
        }
    }
}
