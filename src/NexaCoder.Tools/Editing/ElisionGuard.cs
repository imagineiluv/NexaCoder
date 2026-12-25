using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// Stops the most expensive mistake of small models: writing a file or a class with "// ... existing code ..." where
    /// the code was, or simply leaving members out. Nothing is written; the model gets told what would be lost.
    /// </summary>
    internal static class ElisionGuard
    {
        /// <summary>The argument that confirms a removal, on write and replace_symbol.</summary>
        public const string ConfirmArgument = "delete_members";

        const double MaxShrink = 0.3;
        const int MinLinesForShrink = 20;
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // A line that is only a comment, or a body that holds only one: "// ...", "# ...", "<!-- ... -->", "{ /* ... */ }".
        static readonly Regex CommentLine = new(@"^\s*(?:\{\s*)?(?://+|/\*+|\*|#+|--|;+|'|<!--)\s*(?<text>.*?)\s*(?:\*/|-->)?\s*\}?\s*$", Options);

        static readonly Regex OnlyDots = new(@"^[\s\[(<{]*(?:\.{3,}|…)[\s\])>}]*$", Options);

        // With dots at either end, a hint that code was left out is enough: "... existing code ...", "나머지 메서드 ...".
        static readonly Regex DotsAtAnEnd = new(@"^\W*(?:\.{3,}|…)|(?:\.{3,}|…)\W*$", Options);
        static readonly Regex Hint = new(
            @"\b(?:existing|rest|remaining|unchanged|omitted|same as|as before|previous|original|other (?:code|methods|members|properties|fields|usings|cases))\b|기존|나머지|생략|이하|동일|그대로|이전과|변경 ?없",
            Options);

        // Without dots the whole comment has to say it, so "keep the total unchanged" stays an ordinary comment.
        const string Code = @"(?:code|file|class|methods?|members?|implementation|logic|body|content|properties|fields|usings|functions?)";
        static readonly Regex Phrase = new(
            @"^(?:the )?(?:" +
            @"rest of (?:the |this )?(?:existing |original )?" + Code + @"(?: (?:remains?|stays?|is|are)\b.*| (?:unchanged|here|goes here|as before|omitted).*)?" +
            @"|(?:your )?(?:existing|remaining|other|original|previous) (?:\w+ )?" + Code + @"(?: (?:remains?|stays?|is|are|unchanged|here|goes here|as before|omitted)\b.*)?" +
            @"|unchanged(?: " + Code + @")?|(?:" + Code + @" )?(?:omitted|unchanged)(?: for brevity)?|no changes?(?: here)?|same as (?:before|above|the original)" +
            @")[.!]?$" +
            @"|^(?:기존|나머지|이전|원래)(?:의)? ?(?:코드|메서드|메소드|내용|구현|부분|멤버|로직|함수|속성)(?:는|은|를|을|와|과)?(?: ?(?:여기에?|모두|전부))?(?: ?(?:그대로|동일|생략|유지|같음|변경 ?없음).{0,6})?$" +
            @"|^(?:중간|이하|이후|나머지|코드)?(?: ?(?:코드|내용|부분))?(?:는|은)? ?(?:생략|동일|그대로|변경 ?없음).{0,5}$",
            Options);

        static readonly HashSet<string> ProseFiles = new(StringComparer.OrdinalIgnoreCase) { ".md", ".txt", ".rst", ".adoc", ".markdown" };

        internal static bool IsElision(string line)
        {
            var m = CommentLine.Match(line);
            if (!m.Success) return false;
            var text = m.Groups["text"].Value.Trim();
            if (text.Length == 0 || text.Length > 120) return false;
            return OnlyDots.IsMatch(text) || (DotsAtAnEnd.IsMatch(text) && Hint.IsMatch(text)) || Phrase.IsMatch(text);
        }

        /// <summary>An error when the new text has a comment that stands in for code and was not in the file before, else null.</summary>
        public static string? CheckMarkers(ToolContext context, string path, string original, string updated)
        {
            if (ProseFiles.Contains(Path.GetExtension(path))) return null;
            var known = new HashSet<string>(original.Split('\n').Where(IsElision).Select(l => l.Trim()), StringComparer.Ordinal);
            var lines = updated.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!IsElision(lines[i]) || known.Contains(lines[i].Trim())) continue;
                context.Stats.Count(AgentStats.EditElided);
                return $"The new text has a placeholder comment instead of code (\"{lines[i].Trim()}\"), so the code it stands for would be deleted. " +
                       "Nothing was written. Write the complete code, or change only the part you need with edit" +
                       (SyntaxChecker.IsCSharp(path) ? " or one member with replace_symbol." : ".");
            }

            return null;
        }

        /// <summary>
        /// An error when C# declarations would disappear, or (for a whole file) when it gets much shorter, unless the model
        /// confirmed it. <paramref name="replaced"/> is the declaration replace_symbol was asked to replace: it may get a new name.
        /// </summary>
        public static string? CheckRemoval(ToolContext context, ToolArgs args, string path, string original, string updated, CodeSymbol? replaced = null)
        {
            if (args.GetBool(ConfirmArgument)) return null;
            if (SyntaxChecker.IsCSharp(path))
            {
                var gone = RemovedMembers(original, updated, replaced);
                if (gone.Count > 0)
                {
                    context.Stats.Count(AgentStats.EditWouldDelete);
                    var shown = string.Join(", ", gone.Take(15)) + (gone.Count > 15 ? $" and {gone.Count - 15} more" : "");
                    return $"These members would disappear from {context.Display(path)}: {shown}. Nothing was written. " +
                           $"If they must stay, send the complete code again, or change one member with replace_symbol. If removing them is part of the task, repeat the call with {ConfirmArgument}=true.";
                }
            }

            if (replaced is not null) return null;
            int before = CodeLines(original), after = CodeLines(updated);
            if (before < MinLinesForShrink || after > before * (1 - MaxShrink)) return null;
            context.Stats.Count(AgentStats.EditWouldDelete);
            return $"{context.Display(path)} would shrink from {before} to {after} non-empty lines. Nothing was written. If you left code out, use edit to change only the part you need. " +
                   $"If the removed lines must go, repeat the call with {ConfirmArgument}=true.";
        }

        static int CodeLines(string text) => text.Split('\n').Count(l => l.Trim().Length > 0);

        /// <summary>
        /// An error when an edit takes a member out of a file that another file uses, unless the model sends the same call again. Asked to add a
        /// method, a model gives an existing one as old_string and the new one as new_string; the file still compiles, and the error shows up
        /// later in a file it did not touch.
        /// </summary>
        public static async Task<string?> CheckUsesAsync(ToolContext context, ToolArgs args, SemanticEditCheck? semantic, string path, string original, string updated, string call, CancellationToken cancellationToken)
        {
            if (semantic is null || !SyntaxChecker.IsCSharp(path) || !context.IsInsideRoot(path) || args.GetBool(ConfirmArgument)) return null;
            if (SyntaxChecker.NewErrors(original, updated).Count > 0) return null; // what is still there is not known
            var (gone, added) = Unmatched(original, updated);
            if (gone.Count == 0) return await OtherParametersAsync(context, semantic, path, original, updated, path + "\n" + call, cancellationToken);
            var uses = await semantic.UsesElsewhereAsync(context.Root, context.Walker, path, gone, cancellationToken);
            var key = path + "\n" + call;
            if (uses.Count == 0) return Overwritten(context, semantic, path, gone, added, key);
            if (context.Previews is null)
            {
                if (!semantic.Refused.Add(key)) return null;
                context.Stats.Count(AgentStats.EditStillUsed);
            }

            var (symbol, hits) = uses[0];
            var places = string.Join(" and ", hits.GroupBy(h => h.File, PathUtil.Comparer).Take(3).Select(f => $"{context.Display(f.Key)} (line {string.Join(", ", f.Select(h => h.Line).Distinct().OrderBy(l => l).Take(3))})"));
            var others = uses.Count == 1 ? "" : $" The same goes for {string.Join(", ", uses.Skip(1).Take(5).Select(u => u.Symbol.Name))}.";
            var instead = added.FirstOrDefault(b => b.Kind == symbol.Kind);
            var keep = instead is null
                ? $"If {symbol.Name} must stay, leave it in the new code."
                : $"To add {instead.Name}, keep {symbol.Name}: the new code has to have both, {symbol.Name} as it is now and {instead.Name} after it." +
                  (IsRename(symbol, instead) ? $" To give {symbol.Name} another name, call rename_symbol: it changes every use." : "");
            return $"This would take {symbol.Kind} {symbol.Name} out of {context.Display(path)}, but {places} still uses it.{others} Nothing was written. {keep} " +
                   $"If {symbol.Name} has to go, send the same call again and then change those places.";
        }

        static readonly Regex SpeaksOfParameters = new(@"매개\s?변수|파라미터|인자|인수|시그니처|오버로드|\b(?:parameters?|params?|arguments?|signatures?|overloads?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// A method that stays, but no longer takes what other files give it. Asked for an interface of Inventory, an 8B model wrote the class again from its own interface:
        /// Add(string product, int quantity) became Add(string product), with a body to match, and the calls failed in files it had not touched. Not when the request speaks of parameters.
        /// </summary>
        static async Task<string?> OtherParametersAsync(ToolContext context, SemanticEditCheck semantic, string path, string original, string updated, string key, CancellationToken cancellationToken)
        {
            if (SpeaksOfParameters.IsMatch(context.Request)) return null;
            var after = CSharpStructure.Collect(CSharpStructure.Parse(updated)).Where(s => s.Node is BaseMethodDeclarationSyntax).ToLookup(s => s.QualifiedName);
            var changed = CSharpStructure.Collect(CSharpStructure.Parse(original))
                .Where(s => s.Node is BaseMethodDeclarationSyntax && !IsPrivate(s) && after[s.QualifiedName].Any() && !after[s.QualifiedName].Any(b => Types(b) == Types(s)) && WasThere(context, path, s)).ToList();
            if (changed.Count == 0) return null;
            var failing = await semantic.CallsElsewhereAsync(context.Root, context.Walker, path, changed, (symbol, given) => after[symbol.QualifiedName].Any(b => Takes(b, given)), cancellationToken);
            if (failing.Count == 0) return null;
            if (context.Previews is null)
            {
                if (!semantic.Refused.Add(key)) return null;
                context.Stats.Count(AgentStats.EditOtherParameters);
            }

            var lines = failing.Take(4).Select(f => $"  {Head(f.Symbol)} would become {Head(after[f.Symbol.QualifiedName].First())}, but {string.Join(" and ", f.Hits.GroupBy(h => h.File, PathUtil.Comparer).Take(3).Select(g => $"{context.Display(g.Key)} (line {string.Join(", ", g.Select(h => h.Line).Distinct().OrderBy(l => l).Take(3))})"))} calls it as it is now.");
            var names = string.Join(" and ", failing.Take(4).Select(f => f.Symbol.Name).Distinct());
            return $"This would change what {names} in {context.Display(path)} takes, and the request does not ask for that:\n{string.Join("\n", lines)}\nNothing was written. Send the code again with {names} exactly as in the file now, parameters and body. " +
                   "If the change is needed, send the same call again and then change those places.";

            static string Types(CodeSymbol s) => string.Join(",", ((BaseMethodDeclarationSyntax)s.Node).ParameterList.Parameters.Select(p => p.Type?.ToString().Replace(" ", "")));

            static string Head(CodeSymbol s) => s.Name + Regex.Replace(((BaseMethodDeclarationSyntax)s.Node).ParameterList.ToString(), @"\s+", " ");

            static bool Takes(CodeSymbol s, int given)
            {
                var parameters = ((BaseMethodDeclarationSyntax)s.Node).ParameterList.Parameters;
                bool open = parameters.Any(p => p.Modifiers.Any(m => m.Kind() == SyntaxKind.ParamsKeyword));
                int least = parameters.Count(p => p.Default is null && !p.Modifiers.Any(m => m.Kind() is SyntaxKind.ParamsKeyword or SyntaxKind.ThisKeyword));
                return given >= least && (open || given <= parameters.Count);
            }
        }

        /// <summary>
        /// The same with a member that nothing uses yet, such as one of a library: asked to add Temperature, an 8B model wrote it over Pressure. Nothing
        /// fails then, now or later. Not when the request names the member or speaks of removing, or when this request has added it.
        /// </summary>
        static string? Overwritten(ToolContext context, SemanticEditCheck semantic, string path, List<CodeSymbol> gone, List<CodeSymbol> added, string key)
        {
            if (context.Request.Length == 0 || WeakenedChecks.MayRemove(context.Request)) return null;
            var symbol = gone.FirstOrDefault(s => !IsPrivate(s) && context.Request.IndexOf(s.Name, StringComparison.Ordinal) < 0 && added.Any(b => Instead(s, b)));
            if (symbol is null || !WasThere(context, path, symbol)) return null;
            if (context.Previews is null)
            {
                if (!semantic.Refused.Add(key)) return null;
                context.Stats.Count(AgentStats.EditOverwritten);
            }

            var instead = added.First(b => Instead(symbol, b));
            return $"This would write {instead.Name} over {symbol.Kind} {symbol.Name} in {context.Display(path)}, and the request does not say that {symbol.Name} goes. Nothing was written. " +
                   $"To add {instead.Name}, keep {symbol.Name}: the new code has to have both, {symbol.Name} as it is now and {instead.Name} after it. If {symbol.Name} has to go, send the same call again.";

            // Half of the lines of two tests are often the same.
            bool Instead(CodeSymbol a, CodeSymbol b) => a.Kind == b.Kind && (!IsRename(a, b) || KeptTests.IsOther(context, a, b));
        }

        static bool IsPrivate(CodeSymbol symbol) =>
            symbol.Node is MemberDeclarationSyntax member && member.Parent is not InterfaceDeclarationSyntax &&
            !member.Modifiers.Any(m => m.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.ProtectedKeyword);

        /// <summary>Whether a declaration is older than the request.</summary>
        static bool WasThere(ToolContext context, string path, CodeSymbol symbol)
        {
            var first = context.Backups.Changes.FirstOrDefault(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, path));
            if (first is null) return true;
            if (first.Backup is null || !File.Exists(first.Backup)) return false;
            try
            {
                return CSharpStructure.Collect(CSharpStructure.Parse(TextFile.Read(first.Backup).Text)).Any(s => s.Kind == symbol.Kind && s.Name == symbol.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Declarations of the old text that the new one does not have, there or in another type of the file, and the new ones.</summary>
        static (List<CodeSymbol> Gone, List<CodeSymbol> Added) Unmatched(string original, string updated)
        {
            var before = CSharpStructure.Collect(CSharpStructure.Parse(original)).Where(s => s.Kind != "namespace").ToList();
            var after = CSharpStructure.Collect(CSharpStructure.Parse(updated)).Where(s => s.Kind != "namespace").ToList();

            // The closest counterpart first, so that of two overloads the one that is really gone is named.
            var rules = new Func<CodeSymbol, CodeSymbol, bool>[]
            {
                (a, b) => a.QualifiedName == b.QualifiedName && a.Signature == b.Signature,
                (a, b) => a.QualifiedName == b.QualifiedName,
                (a, b) => a.Name == b.Name || (a.Kind == "ctor" && b.Kind == "ctor"),
            };
            foreach (var same in rules)
            {
                foreach (var symbol in before.ToList())
                {
                    int i = after.FindIndex(b => same(symbol, b));
                    if (i < 0) continue;
                    after.RemoveAt(i);
                    before.Remove(symbol);
                }
            }

            return (before, after);
        }

        /// <summary>Declarations of the old text without a counterpart in the new one: same name, moved to another type, or renamed.</summary>
        internal static List<string> RemovedMembers(string original, string updated, CodeSymbol? replaced = null)
        {
            var (before, after) = Unmatched(original, updated);
            foreach (var symbol in before.ToList())
            {
                int i = after.FindIndex(b => symbol.Kind == b.Kind && IsRename(symbol, b));
                if (i < 0) continue;
                after.RemoveAt(i);
                before.Remove(symbol);
            }

            if (replaced is not null && after.Count > 0)
            {
                before.RemoveAll(s => s.Kind == replaced.Kind && s.QualifiedName == replaced.QualifiedName && s.StartLine == replaced.StartLine);
            }

            // A type that is gone takes its members with it: name the type only.
            var types = before.Where(s => s.IsType).Select(s => s.QualifiedName + ".").ToList();
            return before
                .Where(s => !types.Any(t => (s.Container + ".").StartsWith(t, StringComparison.Ordinal)))
                .Select(s => s.Kind is "method" or "ctor" or "operator" or "indexer" && s.Node.ChildNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ParameterListSyntax>().FirstOrDefault() is { } p
                    ? s.QualifiedName + Regex.Replace(p.ToString(), @"\s+", " ")
                    : s.QualifiedName)
                .Select(n => n.Substring(NamespaceLength(n, original)))
                .ToList();
        }

        /// <summary>At least half of the lines are the same once the name is left out.</summary>
        static bool IsRename(CodeSymbol a, CodeSymbol b)
        {
            var x = Lines(a);
            var y = Lines(b);
            int common = x.Count(y.Contains);
            return common * 2 >= Math.Max(x.Count, y.Count);

            static HashSet<string> Lines(CodeSymbol s) => new(
                Regex.Replace(s.Node.ToString(), @"\b" + Regex.Escape(s.Name) + @"\b", "?").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 1),
                StringComparer.Ordinal);
        }

        /// <summary>Length of the "Namespace." in front of a qualified name, which would only make the message longer.</summary>
        static int NamespaceLength(string name, string text)
        {
            foreach (Match m in Regex.Matches(text, @"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline))
            {
                var prefix = m.Groups[1].Value + ".";
                if (name.StartsWith(prefix, StringComparison.Ordinal)) return prefix.Length;
            }

            return 0;
        }
    }
}
