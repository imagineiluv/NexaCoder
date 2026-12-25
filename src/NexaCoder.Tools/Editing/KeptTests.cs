using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// A test written over another one. Asked to add tests, an 8B model gave the test that was there as old_string and a new one as new_string, then the next one over that, and said that
    /// three tests were added: there was one, and one from before was gone. Tests look alike, so nothing else notices it. The test stays, and the new one goes after it.
    /// </summary>
    static class KeptTests
    {
        /// <summary>The text with the old test before the new one, and what to say about it; null when no test is written over another one, or when that may be meant.</summary>
        public static (string Text, string Note)? Keep(ToolContext context, string path, string original, string updated)
        {
            if (!SyntaxChecker.IsCSharp(path) || !Applies(context) || context.DoNotCompile.Contains(path)) return null;
            var before = Tests(original);
            var after = Tests(updated);
            var gone = before.Where(a => !after.Any(b => b.Name == a.Name)).ToList();
            var added = after.Where(b => !before.Any(a => a.Name == b.Name)).ToList();
            if (gone.Count != 1 || added.Count == 0 || gone[0].Container != added[0].Container || !IsOther(gone[0], added[0])) return null;

            // A test that fails is corrected, and may get a better name with that.
            var old = gone[0];
            if (context.Verification.TestsFail(context.Backups)?.Tests is { } run && run.Failures.Any(f => f.Name.Split('(')[0].EndsWith("." + old.Name, StringComparison.Ordinal))) return null;

            int at = added[0].Node.FullSpan.Start;
            var text = updated.Substring(0, at) + old.Node.ToFullString().TrimEnd() + "\n\n" + updated.Substring(at).TrimStart('\n');
            if (SyntaxChecker.NewErrors(original, text).Count > 0) return null;
            if (context.Previews is null) context.Stats.Count(AgentStats.EditTestKept);
            var names = string.Join(" and ", added.Select(a => a.Name));
            return (text, $"\n[note] This edit would have written {names} over the test {old.Name}, and the request asks to add tests. So {old.Name} stays as it was, and {names} stands after it. " +
                          $"If {old.Name} is wrong, change it with another edit.");
        }

        /// <summary>The request asks for tests and does not speak of removing or replacing something.</summary>
        static bool Applies(ToolContext context) => context.Request.Length > 0 && CodingAgent.AsksForTests(context.Request) && !WeakenedChecks.MayRemove(context.Request);

        /// <summary>Whether one test would be written over another one, for a request that asks to add tests.</summary>
        public static bool IsOther(ToolContext context, CodeSymbol a, CodeSymbol b) => Applies(context) && IsTest(a) && IsTest(b) && IsOther(a, b);

        /// <summary>More than the name is different.</summary>
        static bool IsOther(CodeSymbol a, CodeSymbol b) => !Body(a).SequenceEqual(Body(b));

        static IEnumerable<string> Body(CodeSymbol test)
        {
            var method = (MethodDeclarationSyntax)test.Node;
            var body = method.Body?.ToString() ?? method.ExpressionBody?.ToString() ?? "";
            return (method.AttributeLists + "\n" + body).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);
        }

        static bool IsTest(CodeSymbol symbol) => symbol.Node is MethodDeclarationSyntax method && RelatedTests.IsTest(method);

        static List<CodeSymbol> Tests(string text) => CSharpStructure.Collect(CSharpStructure.Parse(text)).Where(IsTest).ToList();
    }
}
