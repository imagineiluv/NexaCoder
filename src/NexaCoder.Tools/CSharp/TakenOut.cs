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
    /// "고른 주문을 목록과 OrderBook에서 모두 지우고": an 8B model took the order out of the list on the screen and never called OrderBook.Remove. The window looks right, and
    /// the order is back when it opens again. This looks whether the changed code takes anything out of the class that the request names.
    /// </summary>
    static class TakenOut
    {
        const string Type = @"(?<![A-Za-z0-9_.])`?(?<type>[A-Z][A-Za-z0-9_]*)`?";

        // Only what tells to do it: "지우지 마세요", "지우면" and "지워지는" speak of something else.
        static readonly Regex Korean = new(
            @"(?<words>[^.,!?\n]*?" + Type + @"\s?(?:클래스|객체)?에서(?:도|는)?\s+(?:[^.,!?\n]{0,30}?\s)?(?:지우(?:고|며|세요|십시오|는|게|도록)|지워(?!지)|(?:삭제|제거)(?!하지|하면|된|되)|빼(?!지|면|기))[^\s.,!?]*)",
            RegexOptions.CultureInvariant);

        static readonly Regex English = new(
            @"(?<!\b(?:not|never|n't)\s+)(?<words>\b(?i:remove|delete|erase)s?\b[^.!?\n]{0,60}?\bfrom\b[^.!?\n]{0,40}?" + Type + @"(?![A-Za-z0-9_(.]*[(.][A-Za-z]))", RegexOptions.CultureInvariant);

        /// <summary>"Total 메서드를 OrderService에서 지우고" is about code (see AskedRemoval).</summary>
        static readonly Regex Code = new(
            @"메서드|메소드|함수|속성|프로퍼티|필드|클래스를|코드|주석|using|생성자|매개변수|인자|변수|이벤트|중복|참조|호출|상속|의존|테스트" +
            @"|\b(?:method|function|property|field|class|comment|constructor|parameter|argument|variable|event|duplicat\w*|reference|call|dependency|code|test)s?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex Takes = new("^(?:Remove|Delete|Erase|Discard|Clear)", RegexOptions.CultureInvariant);

        /// <summary>The names that a request tells to take something out of, with its words.</summary>
        internal static IReadOnlyList<(string Type, string Words)> Names(string request) =>
            new[] { Korean, English }.SelectMany(r => r.Matches(request).Cast<Match>()).Select(m => (m.Groups["type"].Value, Words: m.Groups["words"].Value.Trim()))
                .Where(m => !Code.IsMatch(m.Words)).GroupBy(m => m.Value).Select(g => g.First()).ToList();

        /// <summary>Whether the code of a file takes something out of a type: "" when it does, null when the type is not known there or has no method for it, else what to tell the model.</summary>
        public static string? Look(SemanticModel model, string type, Func<string, string> display, CancellationToken token)
        {
            var methods = Compilations(model.Compilation).SelectMany(c => c.GetSymbolsWithName(type, SymbolFilter.Type, token)).OfType<INamedTypeSymbol>()
                .SelectMany(t => t.GetMembers().OfType<IMethodSymbol>()).Where(m => m.MethodKind == MethodKind.Ordinary && m.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal && Takes.IsMatch(m.Name)).ToList();
            if (methods.Count == 0) return null;
            var root = model.SyntaxTree.GetRoot(token);
            if (Calls(model, root, type, 2, new HashSet<SyntaxNode>(), token)) return "";

            var place = methods[0].Locations[0].GetLineSpan();
            var text = $"It has {methods[0].ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} ({display(place.Path)}:{place.StartLinePosition.Line + 1}).";
            foreach (var declared in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(declared, token) is not { } symbol) continue;
                if (symbol.GetMembers().FirstOrDefault(m => m.CanBeReferencedByName && (m as IFieldSymbol)?.Type.Name == type || (m as IPropertySymbol)?.Type.Name == type) is { } kept)
                {
                    return $"{text} {symbol.Name} has one: {kept.Name}.";
                }

                if (symbol.InstanceConstructors.SelectMany(c => c.Parameters).FirstOrDefault(p => p.Type.Name == type) is { } given)
                {
                    return $"{text} The constructor of {symbol.Name} gets one as {given.Name} and does not keep it: keep it in a field.";
                }
            }

            return text;
        }

        /// <summary>A call that takes something out of the type, here or in the methods that are called from here.</summary>
        static bool Calls(SemanticModel model, SyntaxNode code, string type, int deeper, HashSet<SyntaxNode> seen, CancellationToken token)
        {
            var calls = code.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
            if (calls.Any(c => model.GetSymbolInfo(c, token).Symbol is IMethodSymbol method && Takes.IsMatch(method.Name) && (IsOf(method.ContainingType, type) || Receivers(c).Any(r => IsOf(model.GetTypeInfo(r, token).Type, type))))) return true;
            if (deeper == 0) return false;
            foreach (var body in calls.SelectMany(c => HalfWay.Bodies(model, c, token)).Where(seen.Add).ToList())
            {
                token.ThrowIfCancellationRequested();
                if (Compilations(model.Compilation).FirstOrDefault(c => c.ContainsSyntaxTree(body.SyntaxTree)) is { } its && Calls(its.GetSemanticModel(body.SyntaxTree), body, type, deeper - 1, seen, token)) return true;
            }

            return false;
        }

        /// <summary>book.Orders and book of book.Orders.Remove(order).</summary>
        static IEnumerable<ExpressionSyntax> Receivers(InvocationExpressionSyntax call)
        {
            for (var on = (call.Expression as MemberAccessExpressionSyntax)?.Expression; on is not null; on = (on as MemberAccessExpressionSyntax)?.Expression) yield return on;
        }

        static bool IsOf(ITypeSymbol? type, string name) =>
            type is not null && (type.Name == name || type.AllInterfaces.Any(i => i.Name == name) || type.BaseType is { } parent && parent.SpecialType != SpecialType.System_Object && IsOf(parent, name));

        /// <summary>The project of a file and those it uses.</summary>
        static IEnumerable<Compilation> Compilations(Compilation of) => new[] { of }.Concat(of.References.OfType<CompilationReference>().Select(r => r.Compilation));
    }
}
