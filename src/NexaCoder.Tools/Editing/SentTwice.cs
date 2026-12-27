using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// An edit whose old_string is the new code too. An 8B model had a method in the file that did not compile, wrote the right method as old_string and as new_string, was told that
    /// both are identical, and sent the same three times more. The file has another body under this name, which does not compile, so it is clear what is to be put where.
    /// </summary>
    static class SentTwice
    {
        static readonly Regex ErrorLine = new(@"^\s*line (?<line>\d+): CS\d{4}", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>The result of putting the code in the place of the member of that name, or null when it is not one whole member, or the one in the file has no compile error.</summary>
        public static async Task<ToolResult?> ReplaceAsync(ToolContext context, string fullPath, string code, SemanticEditCheck? semantic, CancellationToken cancellationToken)
        {
            if (semantic is null || !SyntaxChecker.IsCSharp(fullPath) || !context.IsInsideRoot(fullPath) || !context.DoNotCompile.Contains(fullPath)) return null;
            if (context.Tracker.CheckBeforeWrite(fullPath, context.Display(fullPath)) is not null || SymbolCode.Single(code) is not { } given) return null;
            var text = TextFile.Read(fullPath).Text;
            if (EditMatcher.Find(text, code, code, replaceAll: true) is not { Error: not null, Spans: { Count: 0 } }) return null; // it is there: then something else is wrong
            var same = CSharpStructure.Collect(CSharpStructure.Parse(text)).Where(s => s.Kind == given.Kind && s.Name == given.Name).ToList();
            if (same.Count == 0 || await semantic.RunAsync(context.Root, context.Walker, fullPath, before: null, cancellationToken) is not { } errors) return null;
            var lines = ErrorLine.Matches(errors).Cast<Match>().Select(m => int.Parse(m.Groups["line"].Value)).ToList();
            var broken = same.Where(s => lines.Any(l => s.StartLine <= l && l <= s.EndLine)).ToList();
            if (broken.Count != 1 || Parameters(broken[0]) != Parameters(given)) return null;

            var target = broken[0];
            var call = new JsonObject { ["path"] = context.Display(fullPath), ["symbol"] = target.QualifiedName, ["new_code"] = code, ["line"] = target.StartLine };
            var result = await new ReplaceSymbolTool(semantic).ExecuteAsync(new ToolArgs(call), context, cancellationToken);
            if (result.IsError) return result;
            context.Stats.Count(AgentStats.EditSentTwice);
            return result with { Output = result.Output.TrimEnd('\n') + $"\n[note] old_string and new_string were the same code, and {target.Name} in the file was other code that did not compile. {target.Name} was replaced with the code you sent." };
        }

        /// <summary>The types of the parameters: another overload is not meant.</summary>
        static string Parameters(CodeSymbol symbol) =>
            string.Join(",", symbol.Node.ChildNodes().OfType<ParameterListSyntax>().SelectMany(p => p.Parameters).Select(p => p.Type?.ToString().Replace(" ", "").Replace("?", "")) ?? Enumerable.Empty<string>());
    }
}
