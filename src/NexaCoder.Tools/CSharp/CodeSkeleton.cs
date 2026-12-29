using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>A long method as its branches, loops and exits only, with their line numbers: enough to see which part to read.</summary>
    internal static class CodeSkeleton
    {
        const int MaxDepth = 6;

        /// <param name="wanted">Lines to show in any case: calls into the repository.</param>
        /// <returns>The lines of the text that matter, numbered as in the file.</returns>
        public static string Of(string text, int first, int last, IReadOnlyCollection<int> wanted, int maxLines, int maxLength)
        {
            var root = CSharpStructure.Parse(text).GetRoot();
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var branches = new List<(int Line, int Depth)>();
            foreach (var node in root.DescendantNodes().Where(IsBranch))
            {
                int line = LineOf(node);
                if (line < first || line > last) continue;
                branches.Add((line, node.Ancestors().Count(a => a is StatementSyntax and not BlockSyntax and not SwitchStatementSyntax || a is SwitchSectionSyntax)));
            }

            var kept = new SortedSet<int>();
            for (int depth = MaxDepth; depth >= 0; depth--)
            {
                // The deepest branches go first when there are too many, then the calls.
                kept = new SortedSet<int>(branches.Where(b => b.Depth <= depth).Select(b => b.Line).Concat(depth > 1 ? wanted.Where(l => l >= first && l <= last) : Enumerable.Empty<int>())) { first };
                if (kept.Count <= maxLines) break;
            }

            var sb = new StringBuilder();
            foreach (var line in kept.Take(maxLines).Where(l => l <= lines.Length))
            {
                var shown = lines[line - 1];
                sb.Append($"{line,5}| ").Append(shown.Length > maxLength ? shown.Substring(0, maxLength) + " ..." : shown).Append('\n');
            }

            return sb.ToString();
        }

        static bool IsBranch(SyntaxNode node) => node is IfStatementSyntax or ElseClauseSyntax { Statement: not IfStatementSyntax } or SwitchStatementSyntax or SwitchSectionSyntax or CommonForEachStatementSyntax or ForStatementSyntax or
            WhileStatementSyntax or DoStatementSyntax or CatchClauseSyntax or LockStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax or LocalFunctionStatementSyntax;

        static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
