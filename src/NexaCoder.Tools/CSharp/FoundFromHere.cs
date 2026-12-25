using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What gives the things that belong to an object when it has no member for them. A model writes customer.Orders as in a class library with
    /// navigation properties; this repository has a repository class with Of(string customerId), or one that the class uses already.
    /// The list of the members of Customer does not lead there, and a small model wrote customer.Orders until its steps were used up.
    /// </summary>
    static class FoundFromHere
    {
        const int MaxShown = 4;
        const int MaxTypes = 5000;

        /// <param name="owner">The type that has no member of this name.</param>
        /// <param name="name">The member that was asked for, such as Orders.</param>
        /// <returns>Null when nothing in the repository takes such an object or its id.</returns>
        public static string? Hint(SemanticModel model, int position, INamedTypeSymbol owner, string name, CancellationToken token)
        {
            if (owner.DeclaringSyntaxReferences.Length == 0) return null;
            var here = new List<string>();
            var holders = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var symbol in model.LookupSymbols(position).Where(s => !s.IsImplicitlyDeclared))
            {
                token.ThrowIfCancellationRequested();
                var type = symbol switch
                {
                    IFieldSymbol f => f.Type,
                    IPropertySymbol p => p.Type,
                    IParameterSymbol p => p.Type,
                    ILocalSymbol l when l.Locations[0].SourceSpan.Start < position => l.Type,
                    _ => null,
                };
                if (type is not INamedTypeSymbol holder || holder.DeclaringSyntaxReferences.Length == 0 || SymbolEqualityComparer.Default.Equals(holder, owner) || !holders.Add(holder)) continue;
                here.AddRange(Takers(holder, owner, model, position).Select(m => Text(symbol.Name, m)));
            }

            var text = here.Count == 0 ? null : $"What can be called here with a {owner.Name}: {Join(here)}.";
            var elsewhere = Types(model.Compilation, token).Take(MaxTypes)
                .Where(t => !holders.Contains(t) && !SymbolEqualityComparer.Default.Equals(t, owner) && !SymbolEqualityComparer.Default.Equals(t, model.GetEnclosingSymbol(position, token)?.ContainingType))
                .SelectMany(t => Takers(t, owner, model, position).Where(m => IsNamed(Element(m.ReturnType), name)).Select(m => Text(t.Name, m))).ToList();
            if (elsewhere.Count > 0) text = (text is null ? "" : text + " ") + $"{name} of a {owner.Name} come from {Join(elsewhere)}, which this code does not have yet.";
            return text;
        }

        /// <summary>The methods that take the object, or its id, and give something back.</summary>
        static IEnumerable<IMethodSymbol> Takers(INamedTypeSymbol holder, INamedTypeSymbol owner, SemanticModel model, int position)
        {
            var id = owner.Name + "Id";
            return holder.GetMembers().OfType<IMethodSymbol>().Where(m => m.MethodKind == MethodKind.Ordinary && !m.ReturnsVoid && m.DeclaringSyntaxReferences.Length > 0 &&
                m.ReturnType.SpecialType == SpecialType.None && !SymbolEqualityComparer.Default.Equals(Element(m.ReturnType), owner) && model.IsAccessible(position, m) &&
                m.Parameters.Any(p => SymbolEqualityComparer.Default.Equals(p.Type, owner) || p.Name.Equals(id, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Order in IEnumerable&lt;Order&gt;, Order[] and Task&lt;List&lt;Order&gt;&gt;.</summary>
        static ITypeSymbol Element(ITypeSymbol type)
        {
            while (true)
            {
                if (type is IArrayTypeSymbol array) type = array.ElementType;
                else if (type is INamedTypeSymbol { TypeArguments: { Length: 1 } arguments, DeclaringSyntaxReferences: { Length: 0 } }) type = arguments[0];
                else return type;
            }
        }

        static bool IsNamed(ITypeSymbol type, string name) =>
            name.Equals(type.Name, StringComparison.OrdinalIgnoreCase) || name.Equals(type.Name + "s", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(type.Name + "es", StringComparison.OrdinalIgnoreCase) || (type.Name.EndsWith("y", StringComparison.Ordinal) && name.Equals(type.Name.Substring(0, type.Name.Length - 1) + "ies", StringComparison.OrdinalIgnoreCase));

        static IEnumerable<INamedTypeSymbol> Types(Compilation compilation, CancellationToken token)
        {
            // This project and the ones it refers to; not the libraries.
            var projects = compilation.References.OfType<CompilationReference>().Select(r => r.Compilation.Assembly).Prepend(compilation.Assembly);
            var spaces = new Stack<INamespaceSymbol>(projects.Select(a => a.GlobalNamespace));
            while (spaces.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var space = spaces.Pop();
                foreach (var inner in space.GetNamespaceMembers()) spaces.Push(inner);
                foreach (var type in space.GetTypeMembers()) yield return type;
            }
        }

        static string Text(string on, IMethodSymbol m) =>
            $"{on}.{m.Name}({string.Join(", ", m.Parameters.Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) + " " + p.Name))}) -> {m.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}";

        static string Join(IReadOnlyCollection<string> found) => string.Join("; ", found.Take(MaxShown)) + (found.Count > MaxShown ? "; ..." : "");
    }
}
