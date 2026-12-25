using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A method that a request added to a class and that nothing calls. Asked that a quantity below one cannot be saved and that the window says so, an 8B model wrote
    /// GetError with the right condition and the right text, called it from nowhere, and answered that both are done. It compiles, and the tests pass.
    /// </summary>
    static class NeverCalled
    {
        const int MaxFiles = 5000;

        /// <summary>What can speak of a method: code, and what is bound to it or generated from it.</summary>
        static readonly string[] Speaking = { ".cs", ".xaml", ".cshtml", ".razor", ".aspx", ".ascx", ".vb" };

        /// <summary>What to tell the model, or null.</summary>
        /// <param name="before">The file before the request.</param>
        public static string? Find(SemanticModel model, string request, string before, IEnumerable<string> files, CancellationToken token)
        {
            var old = CSharpStructure.Collect(CSharpStructure.Parse(before)).ToList();
            var added = model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => IsNew(m) && !IsCalledByOthers(model, m, token)).ToList();
            if (added.Count == 0) return null;

            var left = added.ToDictionary(m => m.Identifier.ValueText, m => 0, StringComparer.Ordinal);
            foreach (var file in files.Where(f => Speaking.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).Take(MaxFiles))
            {
                token.ThrowIfCancellationRequested();
                var text = File.ReadAllText(file);
                foreach (var name in left.Keys.Where(n => text.Contains(n)).ToList())
                {
                    left[name] += Regex.Matches(text, $@"(?<!\w){Regex.Escape(name)}(?!\w)", RegexOptions.CultureInvariant).Count;
                    if (left[name] > 1) left.Remove(name);
                }

                if (left.Count == 0) return null;
            }

            var found = added.Where(m => left.ContainsKey(m.Identifier.ValueText)).Select(m => $"{m.Identifier.ValueText} (line {m.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1})").ToList();
            return found.Count == 0 ? null
                : $"{string.Join(" and ", found)} {(found.Count == 1 ? "is new, and nothing calls it" : "are new, and nothing calls them")}: the program does what it did before. " +
                  $"If the request needs {(found.Count == 1 ? "it, call it" : "them, call them")} from the code that has to change; else take {(found.Count == 1 ? "it" : "them")} out again.";

            bool IsNew(MethodDeclarationSyntax method)
            {
                var name = method.Identifier.ValueText;
                return method.Parent is TypeDeclarationSyntax type and not InterfaceDeclarationSyntax && old.Any(o => o.Name == type.Identifier.ValueText && o.Node is TypeDeclarationSyntax) && !old.Any(o => o.Name == name) &&
                       name != "Main" && method.AttributeLists.Count == 0 && method.ExplicitInterfaceSpecifier is null && !method.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword) || m.IsKind(SyntaxKind.PartialKeyword)) &&
                       request.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0;
            }
        }

        /// <summary>IComparable.CompareTo and the like: a library calls it.</summary>
        static bool IsCalledByOthers(SemanticModel model, MethodDeclarationSyntax method, CancellationToken token) =>
            model.GetDeclaredSymbol(method, token) is not { } symbol ||
            symbol.ContainingType.AllInterfaces.SelectMany(i => i.GetMembers(symbol.Name)).Any(m => SymbolEqualityComparer.Default.Equals(symbol.ContainingType.FindImplementationForInterfaceMember(m), symbol));
    }
}
