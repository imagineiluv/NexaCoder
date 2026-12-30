using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A new file whose last "}" is missing, or that has one too many: a small model counts the braces wrong, is told so, and sends the
    /// same text again until it is stopped. Nothing else can be meant when the layout agrees, so the end of the file is put right.
    /// </summary>
    internal static class ClosingBraces
    {
        const int Most = 3;

        /// <summary>
        /// The text with the braces at its end put right, and what was done; null when something else is wrong too, or when the layout says that
        /// the brace is missing further up.
        /// </summary>
        public static (string Text, string What)? Repair(string text)
        {
            var errors = SyntaxChecker.Errors(text);
            if (errors.Count == 0 || errors.Count > Most || errors.Any(e => e.Id is not ("CS1513" or "CS1022"))) return null;
            var repaired = errors.All(e => e.Id == "CS1513") ? WithMissing(text) : errors.All(e => e.Id == "CS1022") ? WithoutSpare(text) : null;
            if (repaired is not { } done || SyntaxChecker.Errors(done.Text).Count > 0 || !IsLaidOut(done.Text)) return null;
            return done;
        }

        /// <summary>
        /// Where a brace is missing or too many, by the layout: the first one that closes a line it does not stand under. Null when the layout does not tell.
        /// </summary>
        public static string? Where(string text)
        {
            var lines = TextFile.SplitLines(text);
            var root = CSharpStructure.Parse(text).GetRoot();
            foreach (var (open, close) in Pairs(root).Where(p => !p.Close.IsMissing).OrderBy(p => p.Close.SpanStart))
            {
                int from = LineOf(open), to = LineOf(close);
                if (from == to || !lines[to].TrimStart().StartsWith("}", StringComparison.Ordinal)) continue;
                int outer = Width(Indent(lines[to])), inner = Width(Indent(lines[from]));
                if (outer == inner) continue;
                var opens = from > 0 && lines[from].Trim() == "{" ? from - 1 : from;
                return outer < inner
                    ? $"The block that begins at line {opens + 1}, `{lines[opens].Trim()}`, is not closed: the }} at line {to + 1} stands further left."
                    : $"The }} at line {to + 1} closes the block of line {opens + 1}, `{lines[opens].Trim()}`, too early: there is one }} too many before it or here.";
            }

            return null;
        }

        static (string Text, string What)? WithMissing(string text)
        {
            var root = CSharpStructure.Parse(text).GetRoot();
            var lines = TextFile.SplitLines(text);
            var open = Pairs(root).Where(p => p.Close.IsMissing).Select(p => p.Open).OrderByDescending(t => t.SpanStart).ToList();
            if (open.Count == 0 || open.Count > Most) return null;
            var newLine = text.Contains("\r\n") ? "\r\n" : "\n";
            var added = open.Select(t => Indent(lines[LineOf(t)]) + "}").ToList();
            var end = text.TrimEnd();
            if (!end.EndsWith("}", StringComparison.Ordinal)) return null; // cut off in the middle: more than braces may be missing
            return (end + newLine + string.Join(newLine, added) + newLine, open.Count == 1 ? "the last } was missing and is added" : $"the last {open.Count} }} were missing and are added");
        }

        static (string Text, string What)? WithoutSpare(string text)
        {
            var newLine = text.Contains("\r\n") ? "\r\n" : "\n";
            var end = text.TrimEnd();
            for (int n = 1; n <= Most && end.EndsWith("}", StringComparison.Ordinal); n++)
            {
                end = end.Substring(0, end.Length - 1).TrimEnd();
                if (SyntaxChecker.Errors(end).Count == 0) return (end + newLine, n == 1 ? "it had one } too many at its end, which is taken away" : $"it had {n} }} too many at its end, which are taken away");
            }

            return null;
        }

        static IEnumerable<(SyntaxToken Open, SyntaxToken Close)> Pairs(SyntaxNode root)
        {
            foreach (var node in root.DescendantNodesAndSelf())
            {
                SyntaxToken open = default, close = default;
                foreach (var token in node.ChildTokens())
                {
                    if (token.IsKind(SyntaxKind.OpenBraceToken)) open = token;
                    else if (token.IsKind(SyntaxKind.CloseBraceToken)) close = token;
                }

                if (open.IsKind(SyntaxKind.OpenBraceToken) && !open.IsMissing && close.IsKind(SyntaxKind.CloseBraceToken)) yield return (open, close);
            }
        }

        /// <summary>
        /// Every brace that closes a block on a line of its own stands under the line that opens it. A brace that is missing further up moves
        /// those after it one level: the text compiles with one more at the end, but a method is then in another method, a class in another class.
        /// </summary>
        public static bool IsLaidOut(string text)
        {
            var lines = TextFile.SplitLines(text);
            foreach (var (open, close) in Pairs(CSharpStructure.Parse(text).GetRoot()))
            {
                int from = LineOf(open), to = LineOf(close);
                if (from == to || !lines[to].TrimStart().StartsWith("}", StringComparison.Ordinal)) continue;
                if (Width(Indent(lines[to])) != Width(Indent(lines[from]))) return false;
            }

            return true;
        }

        static int LineOf(SyntaxToken token) => token.GetLocation().GetLineSpan().StartLinePosition.Line;

        static string Indent(string line) => line.Substring(0, line.Length - line.TrimStart().Length);

        static int Width(string indent) => indent.Sum(c => c == '\t' ? 4 : 1);
    }
}
