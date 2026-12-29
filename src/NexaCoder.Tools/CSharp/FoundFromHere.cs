using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
            if (HaveIt(model, position, owner, name, token) is { } have) text = (text is null ? "" : text + " ") + have;
            return text;
        }

        /// <summary>
        /// The types that do have the property, and how to get from one to the other: "DueDate is a property of Invoice. An Order has InvoiceId." An 8B model wrote order.DueDate, was
        /// told what an Order has, and set out to add a DueDate to it, which nothing would ever have set.
        /// </summary>
        static string? HaveIt(SemanticModel model, int position, INamedTypeSymbol owner, string name, CancellationToken token)
        {
            var types = Types(model.Compilation, token).Take(MaxTypes).Where(t => t.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface && !t.IsStatic && !SymbolEqualityComparer.Default.Equals(t, owner))
                .Where(t => t.GetMembers(name).Any(m => !m.IsStatic && m is IPropertySymbol or IFieldSymbol && model.IsAccessible(position, m))).Take(MaxTypes).ToList();
            // A name that many have, such as Name, says nothing.
            if (types.Count is 0 or > 3) return null;
            var text = $"{name} is a property of {string.Join(", ", types.Select(t => $"{t.Name} ({System.IO.Path.GetFileName(t.DeclaringSyntaxReferences[0].SyntaxTree.FilePath)})"))}, not of {owner.Name}.";
            foreach (var type in types)
            {
                if (Link(owner, type) is { } there) return $"{text} {A(owner)} has {there}: get the {type.Name} with it.";
                if (Link(type, owner) is { } back) return $"{text} {A(type)} has {back}: look for the {type.Name} of the {owner.Name} with it.";
            }

            return text;
        }

        /// <summary>The property of one type that leads to another: order.Invoice or order.InvoiceId.</summary>
        static string? Link(INamedTypeSymbol from, INamedTypeSymbol to) => from.GetMembers().OfType<IPropertySymbol>()
            .FirstOrDefault(p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public && (SymbolEqualityComparer.Default.Equals(p.Type, to) || p.Name.Equals(to.Name + "Id", StringComparison.OrdinalIgnoreCase)))?.Name;

        static string A(INamedTypeSymbol type) => (IsVowel(type.Name) ? "An " : "A ") + type.Name;

        /// <summary>
        /// Another object in reach that has the member: "line.Customer" in a loop over the lines of an order, where order.Customer is meant. An 8B model was told what a
        /// line has, and wrote line.Customer and line.Order in turns until its steps were used up. "line.Order" is the variable order itself.
        /// </summary>
        /// <param name="on">The expression that has no such member, as it is written.</param>
        public static string? InReach(SemanticModel model, int position, ITypeSymbol owner, SyntaxNode on, string name, CancellationToken token)
        {
            var has = new List<(int Rank, string Text)>();
            foreach (var symbol in model.LookupSymbols(position).Where(s => !s.IsImplicitlyDeclared))
            {
                token.ThrowIfCancellationRequested();
                var (type, rank) = symbol switch
                {
                    ILocalSymbol l when l.Locations[0].SourceSpan.End <= position => (l.Type, 0),
                    IParameterSymbol p => (p.Type, 0),
                    IFieldSymbol f => (f.Type, 2),
                    IPropertySymbol { IsIndexer: false } p => (p.Type, 2),
                    _ => ((ITypeSymbol?)null, 0),
                };
                if (type is not INamedTypeSymbol { DeclaringSyntaxReferences: { Length: > 0 } } holder || SymbolEqualityComparer.Default.Equals(holder, owner) || symbol.Name == on.ToString()) continue;
                if (holder.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) has.Add((rank, $"{symbol.Name} is {(IsVowel(holder.Name) ? "an" : "a")} {holder.Name}: write {symbol.Name}, not {on}.{name}."));
                else if (Member(holder, name) is { } member && model.IsAccessible(position, member)) has.Add((rank + 1, $"{symbol.Name} has {member.Name}: write {symbol.Name}.{member.Name}, not {on}.{name}."));
            }

            if (has.Count == 0) return null;
            var best = has.Min(h => h.Rank);
            var found = has.Where(h => h.Rank == best).Select(h => h.Text).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        /// <summary>
        /// The object that the call itself is given has the member: "service.Total(order)" after Total became a property of Order. An 8B model was told that the service has
        /// Pay(order), wrote service.Pay(order).Total, then service.Pay(order).Customer.Total, and ended with a test that no longer checked the total.
        /// </summary>
        /// <param name="on">The expression that has no such member, as it is written.</param>
        public static string? Given(SemanticModel model, int position, SyntaxNode on, string name, CancellationToken token)
        {
            if (on.Parent is not MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax { ArgumentList: { Arguments: { Count: 1 } arguments } } call } access || access.Expression != on || call.Expression != access) return null;
            var argument = arguments[0].Expression;
            if (argument is not (IdentifierNameSyntax or MemberAccessExpressionSyntax) || model.GetTypeInfo(argument, token).Type is not INamedTypeSymbol { DeclaringSyntaxReferences: { Length: > 0 } } type) return null;
            return Member(type, name) is { } member && model.IsAccessible(position, member) ? $"{argument} has {member.Name} itself: write {argument}.{member.Name}, not {call}." : null;
        }

        /// <summary>
        /// The object keeps what it was given in a private field: "service.Inventory.StockOf(...)" in a test, where OrderService has a private _inventory. An 8B model read the same
        /// lines again until it gave up, and the tests it wrote never compiled.
        /// </summary>
        /// <param name="on">The expression that has no such member, as it is written.</param>
        public static string? Kept(SemanticModel model, int position, INamedTypeSymbol owner, SyntaxNode on, string name, CancellationToken token)
        {
            if (owner.DeclaringSyntaxReferences.Length == 0) return null;
            var kept = owner.GetMembers().FirstOrDefault(m => !m.IsStatic && !m.IsImplicitlyDeclared && m is IFieldSymbol or IPropertySymbol && !model.IsAccessible(position, m) &&
                Bare(m.Name).Equals(Bare(name), StringComparison.OrdinalIgnoreCase));
            var type = kept is IFieldSymbol field ? field.Type : (kept as IPropertySymbol)?.Type;
            if (type is not INamedTypeSymbol { DeclaringSyntaxReferences: { Length: > 0 } }) return null;
            if (!owner.InstanceConstructors.Any(c => model.IsAccessible(position, c) && c.Parameters.Any(p => SymbolEqualityComparer.Default.Equals(p.Type, type)))) return null;

            var text = $"{owner.Name} keeps its {type.Name} to itself ({kept!.Name} is private); it is the one that {owner.Name} was given.";
            var made = model.GetSymbolInfo(on, token).Symbol is ILocalSymbol { DeclaringSyntaxReferences: { Length: 1 } } local ? (local.DeclaringSyntaxReferences[0].GetSyntax(token) as VariableDeclaratorSyntax)?.Initializer?.Value : null;
            var given = (made switch
            {
                InvocationExpressionSyntax call => call.ArgumentList,
                BaseObjectCreationExpressionSyntax creation => creation.ArgumentList,
                _ => null,
            })?.Arguments.Select(a => a.Expression).Where(a => SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(a, token).Type, type)).ToList();
            if (given is not { Count: 1 } && on is IdentifierNameSyntax && InReach(model, position, owner, on, name, token) is { } near) return near;
            if (given is not { Count: 1 }) return $"{text} Keep that {type.Name} in a variable before you give it, and use the variable, not {on}.{name}.";
            if (given[0] is IdentifierNameSyntax) return $"{text} Here that is {given[0]}: write {given[0]}, not {on}.{name}.";

            var variable = char.ToLowerInvariant(type.Name[0]) + type.Name.Substring(1);
            if (model.LookupSymbols(position, name: variable).Length > 0) variable = "given" + type.Name;
            int line = given[0].GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            return $"{text} Before line {line} add: var {variable} = {given[0]}; then in line {line} write {variable} for {given[0]}, and here {variable}, not {on}.{name}.";
        }

        /// <summary>"inventory" for _inventory, m_inventory and Inventory.</summary>
        static string Bare(string name) => (name.StartsWith("m_", StringComparison.Ordinal) ? name.Substring(2) : name).TrimStart('_');

        static ISymbol? Member(INamedTypeSymbol type, string name)
        {
            for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
            {
                if (t.GetMembers(name).FirstOrDefault(m => !m.IsStatic && m is IPropertySymbol or IFieldSymbol) is { } member) return member;
            }

            return null;
        }

        static bool IsVowel(string name) => "AEIOU".IndexOf(char.ToUpperInvariant(name[0])) >= 0;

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
