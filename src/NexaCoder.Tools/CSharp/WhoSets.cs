using System;
using System.Collections.Generic;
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
    /// What to call instead of "customer.TotalSpent = 5" when the property has no setter that can be used there. The compiler says only that the
    /// setter is inaccessible; a small model that writes a test sends the same line again, because nothing tells it how the value gets there.
    /// </summary>
    static class WhoSets
    {
        const int MaxShown = 3;
        const int MaxHits = 50;
        const int MaxSteps = 3; // from a private method that sets it to the public one that is called

        public static bool Explains(Diagnostic error) => error.Id is "CS0272" or "CS0200";

        /// <summary>The hint for one of these errors, or null: a property that is not of this repository, or nothing found.</summary>
        public static string? Hint(SemanticWorkspace.Snapshot snapshot, SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            var info = model.GetSymbolInfo(node, token);
            if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IPropertySymbol { IsIndexer: false } property) return null;
            property = property.OriginalDefinition;
            var declaration = property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) as PropertyDeclarationSyntax;
            if (declaration is null) return null;

            var type = property.ContainingType;
            var body = declaration.ExpressionBody?.Expression ?? declaration.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration))?.ExpressionBody?.Expression;
            if (property.SetMethod is null && body is not null) return $"{property.Name} is worked out from other values ({OneLine(body.ToString(), 100)}): give it those, not {property.Name} itself.";

            var ways = new List<string>();
            bool isSet = declaration.Initializer is not null;
            foreach (var hit in ReferenceFinder.Find(snapshot, new ISymbol[] { property }, MaxHits).References.Where(h => h.Kind is "write" or "read/write" && !h.Candidate))
            {
                token.ThrowIfCancellationRequested();
                isSet |= !(PathUtil.Comparer.Equals(hit.File, model.SyntaxTree.FilePath) && hit.Line == node.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
                if (Tree(hit.File) is not { } tree || hit.Line > tree.GetText(token).Lines.Count) continue;
                var at = tree.GetRoot(token).FindToken(tree.GetText(token).Lines[hit.Line - 1].Start + Math.Max(0, hit.Column - 1)).Parent;
                foreach (var way in Ways(at?.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>(), property.SetMethod is null, 0)) if (!ways.Contains(way)) ways.Add(way);
            }

            if (ways.Count == 0) return property.SetMethod is null && !isSet && declaration.Parent is TypeDeclarationSyntax owner ? ByConstructor(type, owner, property) : null;
            var who = property.SetMethod?.DeclaredAccessibility switch
            {
                null => $"{property.Name} has no setter",
                Accessibility.Private => $"Only {type.Name} itself can set {property.Name}",
                Accessibility.Internal => $"Only code of the project {type.ContainingAssembly?.Name} can set {property.Name}",
                _ => $"The setter of {property.Name} cannot be used here",
            };
            return $"{who}. Its value comes from: {string.Join("; ", ways.Take(MaxShown))}. Remove the assignment and use {(Math.Min(ways.Count, MaxShown) == 1 ? "that" : "one of them")}.";

            SyntaxTree? Tree(string file) => snapshot.ProjectsContaining(file).Select(snapshot.Compile).SelectMany(c => c.SyntaxTrees).FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file));
        }

        /// <summary>
        /// Read-only properties that nothing sets yet, as in a class the model has just written: it needs a constructor. An 8B model kept "new ProductSales { Product = ... }"
        /// and gave up the properties of the request instead.
        /// </summary>
        static string ByConstructor(INamedTypeSymbol type, TypeDeclarationSyntax owner, IPropertySymbol property)
        {
            if (HasConstructor(owner)) return $"{property.Name} has no setter, and no constructor of {type.Name} sets it: add a parameter for it to the constructor, and give the value there.";
            return $"{property.Name} has no setter, and {type.Name} has no constructor that sets it. Keep the properties as they are and add one: {NewConstructor(type, owner).Code}. " +
                   $"Then call new {type.Name}(...) here with the values instead of the braces.";
        }

        /// <summary>For "new ProductSales(a, b, c)" of a class that has no such constructor: the ones it has, or the one it needs.</summary>
        public static string? Constructors(SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            if (node.AncestorsAndSelf().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault() is not { } made || model.GetTypeInfo(made, token).Type is not INamedTypeSymbol type ||
                type.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is not TypeDeclarationSyntax owner) return null;
            var file = System.IO.Path.GetFileName(owner.SyntaxTree.FilePath);
            var has = type.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).Select(c => "new " + type.Name + OneLine("(" + string.Join(", ", c.Parameters.Select(p => p.Type.ToMinimalDisplayString(model, node.SpanStart) + " " + p.Name)) + ")", 200)).ToList();
            if (has.Count > 0) return $"{type.Name} ({file}) has: {string.Join("; ", has.Take(MaxShown))}.";
            var (code, count) = NewConstructor(type, owner);
            int given = made.ArgumentList?.Arguments.Count ?? 0;
            return $"{type.Name} ({file}, line {owner.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1}) has no constructor yet, only new {type.Name}(). " +
                   (count == given && count > 0 ? $"Add one to {type.Name}, in a call of its own: {code}." : $"Add one with {given} parameter{(given == 1 ? "" : "s")} to {type.Name}, or set its properties in braces.");
        }

        /// <summary>For a call of a method that cannot be called there, as a private one in a test: the public ones that call it.</summary>
        public static string? Reach(SemanticModel model, SyntaxNode node, CancellationToken token)
        {
            var info = model.GetSymbolInfo(node, token);
            if ((info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method ||
                method.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is not MethodDeclarationSyntax declaration || IsPublic(declaration)) return null;
            var ways = Ways(declaration, false, 0).Distinct(StringComparer.Ordinal).Take(MaxShown).ToList();
            if (ways.Count == 0) return null;
            var who = method.DeclaredAccessibility == Accessibility.Internal ? $"code of the project {method.ContainingAssembly?.Name}" : method.ContainingType.Name + " itself";
            return $"Only {who} can call {method.Name}. It is called by: {string.Join("; ", ways)}. Call {(ways.Count == 1 ? "that" : "one of them")} here, and leave {method.Name} as it is.";
        }

        static bool HasConstructor(TypeDeclarationSyntax owner) => owner.Members.OfType<ConstructorDeclarationSyntax>().Any(c => !c.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)));

        /// <summary>The constructor that sets all read-only properties of a type, and how many they are.</summary>
        static (string Code, int Count) NewConstructor(INamedTypeSymbol type, TypeDeclarationSyntax owner)
        {
            var set = owner.Members.OfType<PropertyDeclarationSyntax>().Where(p => p.Initializer is null && p.ExpressionBody is null && !p.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)) &&
                p.AccessorList?.Accessors is { Count: 1 } only && only[0].IsKind(SyntaxKind.GetAccessorDeclaration) && only[0].Body is null && only[0].ExpressionBody is null).ToList();
            var parameters = string.Join(", ", set.Select(p => OneLine(p.Type.ToString(), 60) + " " + Parameter(p.Identifier.ValueText)));
            var body = string.Join(" ", set.Select(p => $"{p.Identifier.ValueText} = {Parameter(p.Identifier.ValueText)};"));
            return ($"public {type.Name}({parameters}) {{ {body} }}", set.Count);
        }

        static string Parameter(string property)
        {
            var name = char.ToLowerInvariant(property[0]) + property.Substring(1);
            return SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;
        }

        /// <summary>The public member a caller uses to get to this one: itself, or the ones of its type that call it.</summary>
        static IEnumerable<string> Ways(BaseMethodDeclarationSyntax? member, bool onlyWhenMade, int step)
        {
            if (member?.Parent is not TypeDeclarationSyntax type || step > MaxSteps) yield break;
            var parameters = OneLine(member.ParameterList.ToString(), 200);
            if (member is ConstructorDeclarationSyntax)
            {
                if (IsPublic(member)) yield return $"new {type.Identifier.ValueText}{parameters}";
                yield break;
            }

            if (onlyWhenMade || member is not MethodDeclarationSyntax method) yield break;
            var name = method.Identifier.ValueText;
            if (IsPublic(member) || type is InterfaceDeclarationSyntax)
            {
                yield return $"{type.Identifier.ValueText}.{name}{parameters}";
                yield break;
            }

            foreach (var caller in type.Members.OfType<BaseMethodDeclarationSyntax>().Where(m => m != member && m.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(i => NameOf(i) == name)))
            {
                foreach (var way in Ways(caller, false, step + 1)) yield return way;
            }
        }

        static bool IsPublic(BaseMethodDeclarationSyntax member) => member.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword));

        static string? NameOf(InvocationExpressionSyntax call) => call.Expression switch
        {
            SimpleNameSyntax s => s.Identifier.ValueText,
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            _ => null,
        };

        static string OneLine(string text, int max)
        {
            text = Regex.Replace(Regex.Replace(text, @"\s+", " "), @"(?<=\() | (?=\))", "");
            return text.Length > max ? text.Substring(0, max) + "..." : text;
        }
    }
}
