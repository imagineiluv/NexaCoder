using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// Small models often give replace_symbol more than the one declaration: the class or the file around it, or members next to it
    /// that the type has already, written from memory. Written as it is, that breaks the file. This takes what belongs there.
    /// </summary>
    internal static class SymbolCode
    {
        const string Holder = "__Holder";

        /// <summary>The code to put in place of <paramref name="target"/>, with what was left out of <paramref name="newCode"/>, or why it cannot be used.</summary>
        /// <param name="file">The declarations of the file.</param>
        public static (string Code, string? Note, string? Error) Take(string newCode, CodeSymbol target, IReadOnlyList<CodeSymbol> file)
        {
            var (given, around) = Given(ref newCode, target, file);
            if (given.Count == 0) return (newCode, null, null);

            var own = given.Where(s => s.Kind == target.Kind && s.Name == target.Name).ToList();
            if (own.Count == 0) return around is null ? (newCode, null, null) : (newCode, null, $"new_code is a whole {around} without {target.Name}. Nothing was written. Give only the complete new declaration of {target.Name}.");

            // Of several overloads the one with the same parameters, or else one that is new.
            var chosen = own.FirstOrDefault(s => Key(s) == Key(target)) ?? own.FirstOrDefault(s => Counterpart(s, target, file) is null) ?? own[0];
            var node = chosen.Node;
            var others = given.Where(s => s.Node != node).GroupBy(s => s.Node).Select(g => g.First()).ToList();
            var there = others.Where(o => Counterpart(o, target, file) is not null).ToList();
            if (around is null && there.Count == 0) return (newCode, null, null);

            var added = others.Except(there).ToList();
            var code = string.Join("\n\n", new[] { node }.Concat(added.Select(a => a.Node)).Select(Text));
            var note = around is null ? "" : $"new_code was a whole {around}; only {string.Join(", ", added.Select(a => a.Name).Prepend(target.Name))} was taken from it. ";
            var changed = there.Where(o => Plain(o.Node) != Plain(Counterpart(o, target, file)!.Node)).Select(o => o.Name).Distinct().ToList();
            if (changed.Count > 0 || around is null)
            {
                note += $"{string.Join(", ", (changed.Count > 0 ? changed : there.Select(o => o.Name).Distinct()).Take(10))}: declared in the file already, left as it is there. To change it, replace it in a call of its own.";
            }

            return (code, note.TrimEnd(), null);
        }

        /// <summary>
        /// What the new code has for the other types of the file, when it is a whole file. The constructors and methods that <paramref name="taken"/> calls and the file does not
        /// have are to be added; the rest is only named. An 8B model sent the file with the new constructor of the class below, got only its method written, without a word
        /// about the constructor, and sent the same file five more times.
        /// </summary>
        /// <param name="taken">The code that is written in the place of the target.</param>
        public static (List<(string Type, string Name, string Code)> Add, List<string> Left) ForOtherTypes(string newCode, CodeSymbol target, string taken, IReadOnlyList<CodeSymbol> file)
        {
            var add = new List<(string Type, string Name, string Code)>();
            var left = new List<string>();
            var given = CSharpStructure.Collect(CSharpStructure.Parse(newCode));
            var own = target.IsType ? target : file.FirstOrDefault(s => s.IsType && s.QualifiedName == target.Container);
            if (own is null || !given.Any(s => s.IsType && s.Name == own.Name)) return (add, left);
            var used = CSharpStructure.Parse(taken.Contains("class ") ? taken : $"class {Holder}\n{{\n{taken}\n}}").GetRoot().DescendantNodes().ToList();
            foreach (var type in given.Where(s => s.IsType && s.Name != own.Name && s.Node.Parent is not TypeDeclarationSyntax))
            {
                var there = file.Where(s => s.IsType && s.Name == type.Name && s.Node.Parent is not TypeDeclarationSyntax).ToList();
                if (there.Count == 0) left.Add($"{type.Kind} {type.Name} (the file has none)");
                if (there.Count != 1 || Plain(type.Node) == Plain(there[0].Node)) continue;
                var members = file.Where(s => s.Container == there[0].QualifiedName).ToList();
                foreach (var member in given.Where(s => s.Container == type.QualifiedName).GroupBy(s => s.Node).Select(g => g.First()))
                {
                    var same = members.FirstOrDefault(m => Key(m) == Key(member));
                    if (same is not null && Plain(same.Node) == Plain(member.Node)) continue;
                    var name = member.Node is ConstructorDeclarationSyntax ? "the constructor of " + type.Name : type.Name + "." + member.Name;
                    if (same is null && IsUsed(member, type.Name)) add.Add((there[0].QualifiedName, name, Text(member.Node)));
                    else left.Add(name);
                }
            }

            return (add, left);

            bool IsUsed(CodeSymbol member, string type) => member.Node switch
            {
                ConstructorDeclarationSyntax c => used.OfType<ObjectCreationExpressionSyntax>().Any(n => (n.Type as SimpleNameSyntax ?? (n.Type as QualifiedNameSyntax)?.Right)?.Identifier.ValueText == type && n.ArgumentList?.Arguments.Count == c.ParameterList.Parameters.Count),
                MethodDeclarationSyntax m => used.OfType<InvocationExpressionSyntax>().Any(n => (n.Expression as MemberAccessExpressionSyntax)?.Name.Identifier.ValueText == m.Identifier.ValueText && n.ArgumentList.Arguments.Count == m.ParameterList.Parameters.Count),
                _ => false,
            };
        }

        /// <summary>
        /// The code of a member that <paramref name="symbol"/> names and the file does not have, with the type it goes into. Null when it is not clear that it is a new one:
        /// the code declares something else, or a member of the type has nearly this name.
        /// </summary>
        /// <returns>IsPart: new_code has more than this member, all of it there already.</returns>
        public static (string Code, string Name, CodeSymbol Type, bool IsPart)? New(string newCode, string symbol, IReadOnlyList<CodeSymbol> file)
        {
            var (container, name) = CSharpStructure.SplitQuery(symbol);
            var types = file.Where(s => s.IsType && s.Kind is not ("enum" or "delegate" or "extension")).ToList();
            if (container is not null) types = CSharpStructure.FindSymbols(types, container);
            else if (types.Count > 1) types = types.Where(t => !types.Any(o => o.QualifiedName == t.Container)).ToList();
            if (name.Length == 0 || types.Count != 1) return null;
            var type = types[0];
            bool IsNear(string other) => Math.Min(other.Length, name.Length) >= 4 && (other.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(other, StringComparison.OrdinalIgnoreCase));
            var (given, _) = Given(ref newCode, new CodeSymbol("method", name, type.QualifiedName, "", 0, 0, 0, type.Node), file);
            var own = given.Where(s => s.Name == name && !s.IsType).ToList();
            var there = new HashSet<string>(file.Where(s => s.Container == type.QualifiedName).Select(s => s.Name), StringComparer.Ordinal);
            if (own.Count == 0 || given.Any(s => s.Name != name && !there.Contains(s.Name))) return null; // more than one new member: which of them is meant?
            if (file.Any(s => s.Container == type.QualifiedName && s.Kind == own[0].Kind && IsNear(s.Name))) return null;
            return (string.Join("\n\n", own.Select(s => Text(s.Node))), name, type, given.Count > own.Count);
        }

        /// <summary>The declarations in the new code on the level of the target, and what is written around them, when there is something.</summary>
        static (List<CodeSymbol> Symbols, string? Around) Given(ref string newCode, CodeSymbol target, IReadOnlyList<CodeSymbol> file)
        {
            var tree = CSharpStructure.Parse(newCode);
            var root = tree.GetCompilationUnitRoot();
            var symbols = CSharpStructure.Collect(tree);
            var parent = file.FirstOrDefault(s => s.IsType && s.QualifiedName == target.Container);
            if (parent is null)
            {
                // A type that is in no other: around it can only be a file.
                if (!target.IsType) return (new List<CodeSymbol>(), null);
                var types = new HashSet<string>(symbols.Where(s => s.IsType).Select(s => s.QualifiedName), StringComparer.Ordinal);
                bool isFile = root.Usings.Count > 0 || symbols.Any(s => s.Kind == "namespace");
                return (symbols.Where(s => s.IsType && !types.Contains(s.Container)).ToList(), isFile ? "file" : null);
            }

            if (symbols.FirstOrDefault(s => s.IsType && s.Name == parent.Name) is { } type)
            {
                return (symbols.Where(s => s.Container == type.QualifiedName).ToList(), $"{type.Kind} {type.Name}");
            }

            if (root.Usings.Count > 0) newCode = newCode.Substring(root.Usings.Last().FullSpan.End).Trim('\n');
            var held = CSharpStructure.Parse($"class {Holder}\n{{\n{newCode}\n}}");
            if (held.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return (new List<CodeSymbol>(), null);
            return (CSharpStructure.Collect(held).Where(s => s.Container == Holder).ToList(), null);
        }

        /// <summary>The member that the code is, all of it, when it is one member of a type and not a type itself.</summary>
        public static CodeSymbol? Single(string code)
        {
            var held = CSharpStructure.Parse($"class {Holder}\n{{\n{code}\n}}");
            if (held.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return null;
            var members = CSharpStructure.Collect(held).Where(s => s.Container == Holder).ToList();
            return members.Count == 1 && !members[0].IsType ? members[0] : null;
        }

        static CodeSymbol? Counterpart(CodeSymbol given, CodeSymbol target, IReadOnlyList<CodeSymbol> file) =>
            file.FirstOrDefault(s => s.Container == target.Container && s.Node != target.Node && Key(s) == Key(given));

        /// <summary>What two members of a type must not have in common: the name and the types of the parameters.</summary>
        static string Key(CodeSymbol symbol)
        {
            var parameters = symbol.IsType ? null : symbol.Node.ChildNodes().OfType<BaseParameterListSyntax>().FirstOrDefault();
            int generic = symbol.Node.ChildNodes().OfType<TypeParameterListSyntax>().FirstOrDefault()?.Parameters.Count ?? 0;
            return symbol.Name + (generic > 0 ? "`" + generic : "") + (parameters is null ? "" : "(" + string.Join(",", parameters.Parameters.Select(p => p.Type?.ToString().Replace(" ", ""))) + ")");
        }

        static string Plain(SyntaxNode node) => string.Join(" ", node.DescendantTokens().Select(t => t.Text));

        /// <summary>The declaration with its comments, moved to the left margin.</summary>
        static string Text(SyntaxNode node)
        {
            bool directives = node.GetLeadingTrivia().Any(t => t.IsDirective);
            var lines = (directives ? new string(' ', node.GetLocation().GetLineSpan().StartLinePosition.Character) + node : node.ToFullString()).TrimEnd().Split('\n').SkipWhile(l => l.Trim().Length == 0).ToList();
            int common = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
            return string.Join("\n", lines.Select(l => l.Trim().Length == 0 ? "" : l.Substring(common)));
        }
    }
}
