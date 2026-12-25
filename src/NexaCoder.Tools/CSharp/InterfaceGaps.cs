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
    /// A new interface that does not fit the class it is made from. An 8B model wrote IInventory with Add(string product) before it had read Inventory, which has
    /// Add(string product, int quantity). Told that Inventory does not implement IInventory.Add(string), it changed Inventory, and then all that uses it.
    /// </summary>
    static class InterfaceGaps
    {
        const int MaxShown = 8;

        static readonly SymbolDisplayFormat Types = SymbolDisplayFormat.MinimallyQualifiedFormat;

        /// <summary>For a file with a new interface IName: the members that the class Name has otherwise. Null when there are none.</summary>
        public static string? OfNew(SemanticModel model, CancellationToken token)
        {
            foreach (var declared in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<InterfaceDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(declared, token) is not { } made || made.Name.Length < 3 || made.Name[0] != 'I' || !char.IsUpper(made.Name[1])) continue;
                var types = model.Compilation.GetSymbolsWithName(made.Name.Substring(1), SymbolFilter.Type, token).OfType<INamedTypeSymbol>().Where(t => t.TypeKind is TypeKind.Class or TypeKind.Struct && t.Arity == made.Arity).ToList();
                if (types.Count != 1) continue;
                var other = made.GetMembers().Where(IsMember).Select(m => (Member: m, Has: Same(types[0], m))).Where(m => m.Has.Count > 0 && !m.Has.Any(h => Fits(h, m.Member))).ToList();
                if (other.Count == 0) continue;
                return $"{types[0].Name} has these members in another form than {made.Name}. If {types[0].Name} is to implement {made.Name}, change them in {made.Name} now:\n" +
                       string.Join("\n", other.Take(MaxShown).Select(m => $"  line {Line(m.Member)}: {Declare(m.Member)} has to be {string.Join(" or ", m.Has.Select(Declare))}")) +
                       $"\nLeave the members of {types[0].Name} as they are: other code uses them.";

                static int Line(ISymbol member) => member.Locations[0].GetLineSpan().StartLinePosition.Line + 1;
            }

            return null;
        }

        /// <summary>The class does not implement a member, or not with its return type.</summary>
        public static bool Explains(Diagnostic error) => error.Id is "CS0535" or "CS0738";

        /// <summary>For a class that does not implement a member of an interface: which of the two has to be changed, and to what. Null when it cannot tell.</summary>
        /// <param name="isNew">Whether a file was created by this request.</param>
        public static string? Hint(SemanticModel model, Diagnostic error, SyntaxNode node, Func<string, bool>? isNew, CancellationToken token)
        {
            if (node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { } declared || model.GetDeclaredSymbol(declared, token) is not INamedTypeSymbol type) return null;
            var message = error.GetMessage();
            var member = type.AllInterfaces.SelectMany(i => i.GetMembers()).Where(IsMember)
                .FirstOrDefault(m => type.FindImplementationForInterfaceMember(m) is null && (message.Contains("'" + m.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat) + "'") || message.Contains("'" + m.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) + "'")));
            if (member is null) return null;
            var has = Same(type, member);
            var file = member.ContainingType.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree?.FilePath;
            if (has.Count > 0 && file is not null && isNew?.Invoke(file) == true && type.Locations.All(l => !l.IsInSource || isNew(l.SourceTree!.FilePath) == false))
            {
                return $"{member.ContainingType.Name} is new, {type.Name} is not, and other code uses it: leave {type.Name} as it is, and correct {member.ContainingType.Name}. " +
                       $"There, write {string.Join(" ", has.Select(Declare))} instead of {Declare(member)}";
            }

            return has.Count > 0 ? $"{type.Name} has {string.Join(" and ", has.Select(Show))}, and {member.ContainingType.Name} asks for {Show(member)}."
                : $"Add it to {type.Name}: public {Show(member)}";
        }

        static bool IsMember(ISymbol member) => member is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol { IsIndexer: false };

        /// <summary>The public members of a type with the name of this one.</summary>
        static List<ISymbol> Same(INamedTypeSymbol type, ISymbol member) =>
            type.GetMembers(member.Name).Where(m => m.Kind == member.Kind && IsMember(m) && !m.IsStatic && m.DeclaredAccessibility == Accessibility.Public).ToList();

        static bool Fits(ISymbol has, ISymbol wanted) => (has, wanted) switch
        {
            (IMethodSymbol a, IMethodSymbol b) => a.Arity == b.Arity && a.Parameters.Length == b.Parameters.Length && Equal(a.ReturnType, b.ReturnType) &&
                                                  a.Parameters.Zip(b.Parameters, (x, y) => x.RefKind == y.RefKind && Equal(x.Type, y.Type)).All(same => same),
            (IPropertySymbol a, IPropertySymbol b) => Equal(a.Type, b.Type) && (b.SetMethod is null || a.SetMethod is { DeclaredAccessibility: Accessibility.Public }) && (b.GetMethod is null || a.GetMethod is not null),
            _ => true,
        };

        /// <summary>Compared as text: the parameter T of a generic type is another one in its interface.</summary>
        static bool Equal(ITypeSymbol a, ITypeSymbol b) => SymbolEqualityComparer.Default.Equals(a, b) || a.ToDisplayString() == b.ToDisplayString();

        static string Declare(ISymbol member) => member is IMethodSymbol ? Show(member) + ";" : Show(member);

        static string Show(ISymbol member) => member switch
        {
            IPropertySymbol p => $"{p.Type.ToDisplayString(Types)} {p.Name} {{ {(p.GetMethod is null ? "" : "get; ")}{(p.SetMethod is { DeclaredAccessibility: Accessibility.Public } set ? set.IsInitOnly ? "init; " : "set; " : "")}}}",
            IMethodSymbol m => $"{(m.ReturnsVoid ? "void" : m.ReturnType.ToDisplayString(Types))} {m.Name}{(m.Arity == 0 ? "" : $"<{string.Join(", ", m.TypeParameters.Select(t => t.Name))}>")}" +
                               $"({string.Join(", ", m.Parameters.Select(p => p.ToDisplayString(Types)))})",
            _ => member.Name,
        };
    }
}
