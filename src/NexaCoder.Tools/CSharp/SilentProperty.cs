using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A computed property that a window shows, and code that changes what it reads without telling the window. "public bool IsChanged => _quantity != _order.Quantity" is right,
    /// the binding to it is right, and the line in the list stays as it was: nothing raises PropertyChanged for IsChanged. It compiles, and nothing is thrown or logged.
    /// </summary>
    static class SilentProperty
    {
        const int MaxShown = 4;
        const int MaxFound = 3;
        const int MaxDepth = 4;

        static readonly Regex Binding = new(@"\{Binding\b(?<all>[^{}]*(?:\{[^{}]*\}[^{}]*)*)\}|<Binding\b(?<all>[^>]*)>", RegexOptions.CultureInvariant);
        static readonly Regex Path = new(@"\bPath\s*=\s*[""']?(?<path>[\p{L}_][\w.]*)|^\s*(?<path>[\p{L}_][\w.]*)\s*(?:,|$)", RegexOptions.CultureInvariant);
        static readonly Regex Raising = new("Raise|Notify|PropertyChanged", RegexOptions.CultureInvariant);
        static readonly HashSet<string> Mutators = new(StringComparer.Ordinal) { "Add", "AddRange", "Insert", "InsertRange", "Remove", "RemoveAt", "RemoveAll", "RemoveRange", "Clear", "Enqueue", "Dequeue", "Push", "Pop" };

        /// <summary>The properties that the bindings of a XAML text show: IsLate of "{Binding Selected.IsLate}".</summary>
        public static HashSet<string> Bound(string xaml) => new(Binding.Matches(xaml).Cast<Match>().Select(m => Path.Match(m.Groups["all"].Value)).Where(p => p.Success)
            .Select(p => p.Groups["path"].Value.Split('.').Last()), StringComparer.Ordinal);

        /// <summary>The names of the properties of a C# file that are made from other values: "Total => Orders.Sum(...)", "Total { get { return ...; } }".</summary>
        public static HashSet<string> Computed(string code) =>
            new(CSharpStructure.Parse(code).GetRoot().DescendantNodes().OfType<PropertyDeclarationSyntax>().Where(p => Getter(p) is not null).Select(p => p.Identifier.ValueText), StringComparer.Ordinal);

        /// <param name="names">Properties that a window shows, and that are new or shown for the first time.</param>
        public static string? Find(SemanticModel model, ISet<string> names, Func<string, string> display, CancellationToken token)
        {
            var found = new List<string>();
            foreach (var tree in model.Compilation.SyntaxTrees)
            {
                foreach (var property in tree.GetRoot(token).DescendantNodes().OfType<PropertyDeclarationSyntax>().Where(p => names.Contains(p.Identifier.ValueText) && Getter(p) is not null))
                {
                    if (model.Compilation.GetSemanticModel(tree).GetDeclaredSymbol(property, token) is not { ContainingType: { } type } symbol || !Announces(type)) continue;
                    if (Of(model.Compilation, symbol, type, token) is { } text) found.Add($"{display(tree.FilePath)}, line {LineOf(property)}: {text}");
                }
            }

            return found.Count == 0 ? null : string.Join("\n", found.Take(MaxFound));
        }

        static string? Of(Compilation compilation, IPropertySymbol property, INamedTypeSymbol type, CancellationToken token)
        {
            var name = property.Name;
            var members = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(token)).OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members).ToList();
            var raise = Raiser(type);

            // Without a method for it and without the event's arguments, something else writes the code that tells (Fody does).
            if (raise is null && !members.Any(m => m.ToString().Contains("PropertyChangedEventArgs("))) return null;

            // "Orders.CollectionChanged += (s, e) => Raise(nameof(Total))" in the constructor.
            if (members.OfType<ConstructorDeclarationSyntax>().Any(c => Names(c, name))) return null;

            var reads = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            Read(compilation, property, reads, 0, token);
            var writers = members.Where(m => NameOf(m) is { } n && n != name && Writes(compilation.GetSemanticModel(m.SyntaxTree), m, reads, token)).ToList();
            var silent = writers.Where(m => !Tells(compilation, m, name, type, 0, token) && !CallersTell(compilation, m, members, name, token)).ToList();
            var call = $"{raise ?? "OnPropertyChanged"}(nameof({name}))";
            if (silent.Count > 0)
            {
                return $"a window shows {name}, and {string.Join(", ", silent.Take(MaxShown).Select(m => $"{NameOf(m)} (line {LineOf(m)})"))} change{(silent.Count == 1 ? "s" : "")} what it reads without telling the window, " +
                       $"which keeps showing the old value. Add {call}; there, after the change.";
            }

            if (members.Any(m => Names(m, name))) return null;
            if (reads.FirstOrDefault(r => IsObservable(TypeOf(r)) && IsOf(type, r)) is { } list)
            {
                var item = reads.Select(r => r.ContainingType).FirstOrDefault(t => t is not null && !IsBase(type, t) && Announces(t));
                return $"a window shows {name}, and nothing tells the window when it changes: it keeps showing the first value. It reads {list.Name}: write in the constructor {list.Name}.CollectionChanged += (sender, e) => {call};" +
                       (item is null ? "" : $" It reads values of each {item.Name} too: do the same with PropertyChanged of each {item.Name} in {list.Name}, also of one that is added later.");
            }

            return null;
        }

        /// <summary>The fields and properties that a property is made from and that can change. A readonly field or a property without a setter cannot, except for what is in a list.</summary>
        static void Read(Compilation compilation, IPropertySymbol property, ISet<ISymbol> reads, int depth, CancellationToken token)
        {
            if (depth > MaxDepth || Declared(property, token) is not { } declared || Getter(declared) is not { } getter) return;
            var model = compilation.GetSemanticModel(declared.SyntaxTree);
            foreach (var name in getter.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
            {
                switch (model.GetSymbolInfo(name, token).Symbol)
                {
                    case IFieldSymbol { IsConst: false, IsStatic: false } field when field.DeclaringSyntaxReferences.Length > 0 && (!field.IsReadOnly || IsList(field.Type)):
                        reads.Add(field);
                        break;
                    case IPropertySymbol { IsStatic: false } other when !SymbolEqualityComparer.Default.Equals(other, property) && Declared(other, token) is { } syntax:
                        if (Getter(syntax) is not null) Read(compilation, other, reads, depth + 1, token);
                        else if (other.SetMethod is { IsInitOnly: false } || IsList(other.Type)) reads.Add(other);
                        break;
                }
            }
        }

        /// <summary>The member changes one of the values: "_quantity = value", "_count++", "Set(ref _name, value)", "_lines.Add(line)", or it is the setter of one.</summary>
        static bool Writes(SemanticModel model, MemberDeclarationSyntax member, ISet<ISymbol> reads, CancellationToken token)
        {
            if (member is PropertyDeclarationSyntax own && HasSetterCode(own) && model.GetDeclaredSymbol(own, token) is { } self && reads.Contains(self)) return true;
            foreach (var node in member.DescendantNodes())
            {
                var target = node switch
                {
                    AssignmentExpressionSyntax a when a.Parent is not InitializerExpressionSyntax => a.Left,
                    PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression) => p.Operand,
                    PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression) => p.Operand,
                    ArgumentSyntax a when a.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || a.RefKindKeyword.IsKind(SyntaxKind.OutKeyword) => a.Expression,
                    InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax list } when Mutators.Contains(list.Name.Identifier.ValueText) => list.Expression,
                    _ => null,
                };
                if (target is null || model.GetSymbolInfo(target, token).Symbol is not { } symbol || !reads.Contains(symbol)) continue;

                // A list that tells of its changes itself is for CollectionChanged, and a property with code in its setter is for that setter.
                if (node is InvocationExpressionSyntax ? !IsObservable(TypeOf(symbol)) : symbol is not IPropertySymbol written || Declared(written, token) is not { } syntax || !HasSetterCode(syntax)) return true;
            }

            return false;
        }

        /// <summary>The member names the property to the window, itself or in a method or property of the class that it uses.</summary>
        static bool Tells(Compilation compilation, SyntaxNode member, string name, INamedTypeSymbol type, int depth, CancellationToken token)
        {
            if (Names(member, name)) return true;
            if (depth > 2) return false;
            var model = compilation.GetSemanticModel(member.SyntaxTree);
            foreach (var used in member.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (model.GetSymbolInfo(used, token).Symbol is not { } symbol || !SymbolEqualityComparer.Default.Equals(symbol.ContainingType, type)) continue;
                if (symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is MemberDeclarationSyntax syntax && syntax != member && Tells(compilation, syntax, name, type, depth + 1, token)) return true;
            }

            return false;
        }

        /// <summary>A method that leaves it to the methods that call it.</summary>
        static bool CallersTell(Compilation compilation, MemberDeclarationSyntax member, IReadOnlyList<MemberDeclarationSyntax> members, string name, CancellationToken token)
        {
            if (member is not MethodDeclarationSyntax method || compilation.GetSemanticModel(method.SyntaxTree).GetDeclaredSymbol(method, token) is not { } symbol) return false;
            var callers = members.Where(m => m != member && m.DescendantNodes().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.ValueText == symbol.Name &&
                SymbolEqualityComparer.Default.Equals(compilation.GetSemanticModel(m.SyntaxTree).GetSymbolInfo(i, token).Symbol, symbol))).ToList();
            return callers.Count > 0 && callers.All(c => Names(c, name));
        }

        /// <summary>nameof(Total), "Total", or a call that is about all properties: Raise(null), Raise("").</summary>
        static bool Names(SyntaxNode member, string name) => member.DescendantNodes().Any(n => n switch
        {
            InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "nameof" } } } of => of.ArgumentList.Arguments.FirstOrDefault()?.Expression.GetLastToken().ValueText == name,
            LiteralExpressionSyntax text when text.IsKind(SyntaxKind.StringLiteralExpression) => text.Token.ValueText == name || text.Token.ValueText.Length == 0 && IsForAll(text),
            LiteralExpressionSyntax none when none.IsKind(SyntaxKind.NullLiteralExpression) => IsForAll(none),
            MemberAccessExpressionSyntax empty => empty.ToString() is "string.Empty" or "String.Empty" && IsForAll(empty),
            _ => false,
        });

        /// <summary>The value is the name in "Raise(null)" or "new PropertyChangedEventArgs(null)".</summary>
        static bool IsForAll(SyntaxNode value) => value.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Arguments: { Count: 1 }, Parent: { } call } } && call switch
        {
            InvocationExpressionSyntax raised => Raising.IsMatch(raised.Expression.GetLastToken().ValueText),
            ObjectCreationExpressionSyntax arguments => Raising.IsMatch(arguments.Type.ToString()),
            _ => false,
        };

        /// <summary>The method of the class or its bases that raises PropertyChanged: Raise, OnPropertyChanged. Null when none takes just the name.</summary>
        static string? Raiser(INamedTypeSymbol type)
        {
            for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType)
            {
                var method = t.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m => m.MethodKind == MethodKind.Ordinary && m.ReturnsVoid && m.Parameters.Length == 1 &&
                    m.Parameters[0].Type.SpecialType == SpecialType.System_String && Raising.IsMatch(m.Name));
                if (method is not null) return method.Name;
            }

            return null;
        }

        static bool Announces(INamedTypeSymbol type) => type.AllInterfaces.Any(i => i.Name == "INotifyPropertyChanged");

        static bool IsBase(INamedTypeSymbol type, INamedTypeSymbol other)
        {
            for (INamedTypeSymbol? t = type; t is not null; t = t.BaseType) if (SymbolEqualityComparer.Default.Equals(t, other)) return true;
            return false;
        }

        static bool IsOf(INamedTypeSymbol type, ISymbol member) => SymbolEqualityComparer.Default.Equals(member.ContainingType, type);

        static ITypeSymbol? TypeOf(ISymbol symbol) => symbol switch { IFieldSymbol f => f.Type, IPropertySymbol p => p.Type, _ => null };

        static bool IsList(ITypeSymbol? type) => type is not null && type.SpecialType != SpecialType.System_String && type is not IArrayTypeSymbol && type.AllInterfaces.Any(i => i.Name is "ICollection" or "INotifyCollectionChanged");

        static bool IsObservable(ITypeSymbol? type) => type is not null && type.AllInterfaces.Any(i => i.Name == "INotifyCollectionChanged");

        static PropertyDeclarationSyntax? Declared(IPropertySymbol property, CancellationToken token) => property.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) as PropertyDeclarationSyntax;

        /// <summary>The code of a property that is only made from other values. Null for "{ get; }" and for a property that can be set.</summary>
        static SyntaxNode? Getter(PropertyDeclarationSyntax property)
        {
            if (property.ExpressionBody is { } arrow) return arrow.Expression;
            if (property.AccessorList is not { Accessors: { Count: 1 } accessors } || !accessors[0].IsKind(SyntaxKind.GetAccessorDeclaration)) return null;
            return (SyntaxNode?)accessors[0].ExpressionBody?.Expression ?? accessors[0].Body;
        }

        static bool HasSetterCode(PropertyDeclarationSyntax property) =>
            property.AccessorList?.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration) && (a.Body is not null || a.ExpressionBody is not null)) == true;

        static string? NameOf(MemberDeclarationSyntax member) => member switch { MethodDeclarationSyntax m => m.Identifier.ValueText, PropertyDeclarationSyntax p => p.Identifier.ValueText, _ => null };

        static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
    }
}
