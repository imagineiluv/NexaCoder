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
    /// "Raise()" outside of the property that changed. Its parameter has [CallerMemberName], so in a constructor it tells the window that ".ctor" changed, and a
    /// total that had to follow its rows stays as it is. It compiles, and an 8B model wrote that the window is told about the total.
    /// </summary>
    static class RaisedName
    {
        /// <summary>What to tell the model about calls that are new in a file, or null.</summary>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            var known = new HashSet<string>(CSharpStructure.Parse(before).GetRoot(token).DescendantNodes().OfType<InvocationExpressionSyntax>().Select(Key).OfType<string>());
            foreach (var call in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (Member(call) is not { } member || Key(call) is not { } key || known.Contains(key)) continue;
                if (model.GetSymbolInfo(call, token).Symbol is not IMethodSymbol method || Omitted(method, call) is not { } parameter) continue;
                if (model.GetDeclaredSymbol(member, token) is not IMethodSymbol { ContainingType: var type } caller || !Tells(method.ContainingType) || caller.AssociatedSymbol is not null) continue;
                if (type.GetMembers(caller.Name).OfType<IPropertySymbol>().Any()) continue;

                var place = caller.MethodKind == MethodKind.Constructor ? $"the constructor of {type.Name}" : caller.Name;
                var name = Meant(model, call, member, type, token);
                var arguments = call.ArgumentList.Arguments.Select(a => a.ToString()).ToList();
                bool isNext = parameter.Ordinal == arguments.Count;
                string With(string property) => $"{call.Expression}({string.Join(", ", arguments.Concat(new[] { (isNext ? "" : parameter.Name + ": ") + property }))})";
                return $"line {call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {call} in {place} says that \"{caller.Name}\" changed, and nothing on the screen is updated: " +
                       $"without a name it takes the member it is written in. Give it the property that changed: {With(name is null ? "nameof(TheProperty)" : $"nameof({name})")}.";
            }

            return null;
        }

        /// <summary>The method or constructor a call is written in, also when it is in a lambda there. Null in a property.</summary>
        static BaseMethodDeclarationSyntax? Member(SyntaxNode call) => call.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault() as BaseMethodDeclarationSyntax;

        static string? Key(InvocationExpressionSyntax call) => Member(call) switch
        {
            MethodDeclarationSyntax method => $"{method.Identifier.ValueText}: {call}",
            ConstructorDeclarationSyntax => $".ctor: {call}",
            _ => null,
        };

        static IParameterSymbol? Omitted(IMethodSymbol method, InvocationExpressionSyntax call)
        {
            var parameter = method.Parameters.FirstOrDefault(p => p.GetAttributes().Any(a => a.AttributeClass?.Name == "CallerMemberNameAttribute"));
            if (parameter is null) return null;
            var arguments = call.ArgumentList.Arguments;
            return arguments.Count > parameter.Ordinal || arguments.Any(a => a.NameColon?.Name.Identifier.ValueText == parameter.Name) ? null : parameter;
        }

        /// <summary>A class that a window listens to. A log method takes the name of its caller as well, and that is right there.</summary>
        static bool Tells(INamedTypeSymbol type) => type.AllInterfaces.Any(i => i.Name == "INotifyPropertyChanged");

        /// <summary>The property of this class that the code around the call speaks of: "if (args.PropertyName == nameof(OrderRow.Total)) Raise();" is about Total.</summary>
        static string? Meant(SemanticModel model, SyntaxNode call, SyntaxNode member, INamedTypeSymbol type, CancellationToken token)
        {
            var properties = new HashSet<string>(type.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsIndexer).Select(p => p.Name), StringComparer.Ordinal);
            foreach (var around in call.Ancestors().TakeWhile(a => a != member.Parent).Where(a => a is IfStatementSyntax or LambdaExpressionSyntax or BaseMethodDeclarationSyntax))
            {
                var named = around.DescendantNodes().Select(n => n switch
                {
                    LiteralExpressionSyntax text when text.IsKind(SyntaxKind.StringLiteralExpression) => text.Token.ValueText,
                    InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier: { ValueText: "nameof" } } } name => model.GetConstantValue(name, token).Value as string,
                    _ => null,
                }).OfType<string>().Where(properties.Contains).Distinct().ToList();
                if (named.Count > 0) return named.Count == 1 ? named[0] : null;
            }

            return null;
        }
    }
}
