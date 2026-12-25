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
    /// A method that changes something and can throw after that, for a request that says that nothing may change when it fails. An 8B model wrote "check the stock
    /// first, then take it out", and put both into the same loop: the third line of an order throws, and the first two are out of stock already.
    /// </summary>
    static class HalfWay
    {
        static readonly Regex Fails = new(@"실패|예외|던지|던져|모자라|부족|중간에|도중|\bfail|\bthrow|\bexception|\berror|\bnot enough|\bhalf[- ]?way", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly Regex Unchanged = new(
            @"(?:바뀌|변하|변경되|줄|늘|달라지)\S{0,2}지\s*않|그대로(?!\s*(?:던|반환|전달|돌려|넘))|롤백|되돌|원래대로|원래\s*상태|이미\s*(?:줄|바뀌|변경|저장|늘)|일부만|전부\s*(?:아니면|또는)|" +
            @"\bunchanged|\bnot(?:hing)?\s+(?:\w+\s+){0,3}change|\broll(?:s|ed)?[- ]?back|\buntouched|\batomic|\ball[- ]or[- ]nothing|\bas (?:it was|they were|before)|\balready\s+(?:\w+\s+)?(?:reduced|changed|taken|saved)|\bpartial",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static readonly HashSet<string> Mutators = new(StringComparer.Ordinal)
        {
            "Add", "AddRange", "Insert", "Remove", "RemoveAt", "RemoveAll", "Clear", "Enqueue", "Dequeue", "Push", "Pop", "TryAdd", "TryRemove", "AddOrUpdate",
        };

        /// <summary>
        /// Both in one sentence: "leave the names as they are" next to "sometimes it throws" is something else. What stands in parentheses explains
        /// how things are ("(it returns false now, and the stock stays as it is)").
        /// </summary>
        public static bool IsAsked(string request) =>
            Regex.Split(Regex.Replace(request, @"\([^()]*\)", " "), @"[.!?](?=\s|$)|[\r\n]+").Any(s => Fails.IsMatch(s) && Unchanged.IsMatch(s));

        /// <summary>What to tell the model, or null.</summary>
        /// <param name="before">The file before the request: methods that are as they were are not looked at.</param>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            var known = new HashSet<string>(CSharpStructure.Parse(before).GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Select(m => m.ToString()));
            foreach (var method in model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Body is not null && !known.Contains(m.ToString())))
            {
                if (In(model, method, token) is { } found) return $"{method.Identifier.ValueText}: {found} What was changed before that stays changed. Do all checks for all items before the first change.";
            }

            return null;
        }

        static string? In(SemanticModel model, MethodDeclarationSyntax method, CancellationToken token)
        {
            var nodes = method.Body!.DescendantNodes(n => n is not (LambdaExpressionSyntax or LocalFunctionStatementSyntax)).ToList();
            var names = new Names(method);
            // Whoever catches may put things back.
            bool isCaught(SyntaxNode n) => n.Ancestors().TakeWhile(a => a != method).OfType<TryStatementSyntax>().Any(t => t.Catches.Count > 0 && t.Block.Span.Contains(n.Span));
            var changes = nodes.Where(n => !isCaught(n) && Changes(model, n, names, token)).ToList();
            var throws = nodes.Where(n => !isCaught(n) && (n is ThrowStatementSyntax or ThrowExpressionSyntax || n is InvocationExpressionSyntax call && Bodies(model, call, token).Any(Throws))).ToList();
            foreach (var problem in throws)
            {
                var loop = Loop(problem, method);
                if (loop is null && problem is InvocationExpressionSyntax) continue; // what it is called with may have been checked
                var over = Over(loop);
                if (over is not null && IsCheckedBefore(model, loop!, over, method, names, token)) continue;

                // In the loop: a later round throws. Not when the round that changes something is the last one.
                if (loop is not null && changes.FirstOrDefault(c => loop.Span.Contains(c.Span) && !EndsLoop(c, loop)) is { } inside)
                {
                    return $"the loop{(over is null ? "" : $" over {over}")} in line {Line(loop)} changes something in each round (line {Line(inside)}: {Short(inside)}) and can throw in a later one (line {Line(problem)}{(problem == inside ? "" : ": " + Short(problem))}).";
                }

                if (changes.FirstOrDefault(c => c.Span.End <= problem.SpanStart && !AreApart(c, problem)) is { } earlier)
                {
                    return $"line {Line(earlier)} ({Short(earlier)}) changes something, and line {Line(problem)} ({Short(problem)}) can throw after it.";
                }
            }

            return null;
        }

        /// <summary>An assignment to something that others see, or a call of a method that makes one.</summary>
        static bool Changes(SemanticModel model, SyntaxNode node, Names names, CancellationToken token) =>
            Assigns(node, names) || node is InvocationExpressionSyntax call && Bodies(model, call, token).Any(b => new Names(b) is var own && b.DescendantNodes().Any(n => Assigns(n, own)));

        static bool Assigns(SyntaxNode node, Names names)
        {
            ExpressionSyntax? target = node switch
            {
                AssignmentExpressionSyntax { Parent: not InitializerExpressionSyntax } assignment => assignment.Left,
                PostfixUnaryExpressionSyntax post when post.IsKind(SyntaxKind.PostIncrementExpression) || post.IsKind(SyntaxKind.PostDecrementExpression) => post.Operand,
                PrefixUnaryExpressionSyntax pre when pre.IsKind(SyntaxKind.PreIncrementExpression) || pre.IsKind(SyntaxKind.PreDecrementExpression) => pre.Operand,
                _ => null,
            };
            bool isCall = false;
            if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: var name } }, Expression: var on } } && Mutators.Contains(name)) (target, isCall) = (on, true);
            if (target is null) return false;
            var first = target;
            while (true)
            {
                if (first is MemberAccessExpressionSyntax member) first = member.Expression;
                else if (first is ElementAccessExpressionSyntax element) first = element.Expression;
                else if (first is ParenthesizedExpressionSyntax inner) first = inner.Expression;
                else break;
            }

            if (first is ThisExpressionSyntax) return true;
            if (first is not IdentifierNameSyntax { Identifier: { ValueText: var root } } || root == "_") return false;
            if (names.Fresh.Contains(root)) return false; // made here: nobody else sees it
            if (names.Parameters.Contains(root)) return isCall || target != first;
            return !names.Locals.Contains(root) || target != first; // a member of an object that came from somewhere
        }

        /// <summary>The names that a method declares itself.</summary>
        sealed class Names
        {
            public Names(SyntaxNode method)
            {
                foreach (var node in method.DescendantNodes())
                {
                    switch (node)
                    {
                        case ParameterSyntax parameter:
                            Parameters.Add(parameter.Identifier.ValueText);
                            break;
                        case VariableDeclaratorSyntax variable:
                            var made = variable.Initializer?.Value;
                            (made is BaseObjectCreationExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax or LiteralExpressionSyntax or null ||
                             made is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "ToList" or "ToArray" or "ToDictionary" or "ToHashSet" } } } }
                                ? Fresh : Locals).Add(variable.Identifier.ValueText);
                            break;
                        case SingleVariableDesignationSyntax designation:
                            Locals.Add(designation.Identifier.ValueText);
                            break;
                        case ForEachStatementSyntax each:
                            Locals.Add(each.Identifier.ValueText);
                            break;
                    }
                }
            }

            public HashSet<string> Parameters { get; } = new(StringComparer.Ordinal);

            public HashSet<string> Locals { get; } = new(StringComparer.Ordinal);

            /// <summary>Of an object or a list that the method made.</summary>
            public HashSet<string> Fresh { get; } = new(StringComparer.Ordinal);
        }

        static bool Throws(SyntaxNode body) => body.DescendantNodes(n => n is not LambdaExpressionSyntax).Any(n => n is ThrowStatementSyntax or ThrowExpressionSyntax);

        /// <summary>The code of the method that is called; for one of an interface, of those that implement it.</summary>
        static IEnumerable<SyntaxNode> Bodies(SemanticModel model, InvocationExpressionSyntax call, CancellationToken token)
        {
            if (model.GetSymbolInfo(call, token).Symbol is not IMethodSymbol { Locations: { Length: > 0 } } method || !method.Locations[0].IsInSource) return Enumerable.Empty<SyntaxNode>();
            IEnumerable<ISymbol> methods = method.ContainingType.TypeKind != TypeKind.Interface ? new[] { method }
                : model.Compilation.GetSymbolsWithName(method.Name, SymbolFilter.Member, token).Where(m => m.ContainingType.TypeKind != TypeKind.Interface && m.ContainingType.AllInterfaces.Contains(method.ContainingType, SymbolEqualityComparer.Default));
            return methods.SelectMany(m => m.DeclaringSyntaxReferences).Select(r => r.GetSyntax(token)).Where(s => s is MethodDeclarationSyntax);
        }

        static StatementSyntax? Loop(SyntaxNode node, SyntaxNode method) =>
            node.Ancestors().TakeWhile(a => a != method).OfType<StatementSyntax>().FirstOrDefault(s => s is ForEachStatementSyntax or ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax);

        /// <summary>What a loop goes over: order.Lines of "foreach (var line in order.Lines)" and of "i &lt; order.Lines.Count".</summary>
        static string? Over(StatementSyntax? loop) => loop switch
        {
            ForEachStatementSyntax each => each.Expression.ToString(),
            ForStatementSyntax { Condition: BinaryExpressionSyntax { Right: MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Count" or "Length" } }, Expression: var items } } } => items.ToString(),
            _ => null,
        };

        /// <summary>Something before the loop looks at the same items, and throws or returns; or a method that throws gets them.</summary>
        static bool IsCheckedBefore(SemanticModel model, StatementSyntax loop, string over, SyntaxNode method, Names names, CancellationToken token)
        {
            var root = Regex.Match(over, @"^\w+").Value;
            foreach (var statement in method.DescendantNodes().OfType<StatementSyntax>().Where(s => s.Span.End <= loop.SpanStart))
            {
                if (statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call })
                {
                    if (Regex.IsMatch(call.ArgumentList.ToString(), $@"\b{Regex.Escape(root)}\b") && Bodies(model, call, token).Any(Throws) && !Changes(model, call, names, token)) return true;
                    continue;
                }

                if (statement is not (ForEachStatementSyntax or ForStatementSyntax or IfStatementSyntax or LocalDeclarationStatementSyntax) || !statement.ToString().Contains(over)) continue;
                if (statement is LocalDeclarationStatementSyntax || statement.DescendantNodes().Any(n => n is ThrowStatementSyntax or ReturnStatementSyntax or ThrowExpressionSyntax)) return true;
            }

            return false;
        }

        static bool EndsLoop(SyntaxNode change, StatementSyntax loop) =>
            change.Ancestors().TakeWhile(a => a != loop).OfType<BlockSyntax>().Any(b => b.Statements.LastOrDefault() is BreakStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax);

        /// <summary>One in the if, the other in its else; or the branch with the change leaves the method.</summary>
        static bool AreApart(SyntaxNode change, SyntaxNode problem)
        {
            foreach (var branch in change.Ancestors().OfType<StatementSyntax>().TakeWhile(a => !a.Span.Contains(problem.Span)))
            {
                if (branch is BlockSyntax block && block.Statements.LastOrDefault() is ReturnStatementSyntax or ContinueStatementSyntax or BreakStatementSyntax or ThrowStatementSyntax) return true;
                if (branch.Parent is IfStatementSyntax choice && choice.Else is { } other && other.Span.Contains(problem.Span)) return true;
                if (branch.Parent is SwitchSectionSyntax section && !section.Span.Contains(problem.Span)) return true;
            }

            return false;
        }

        static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        static string Short(SyntaxNode node)
        {
            if (node is ThrowStatementSyntax or ThrowExpressionSyntax) return "throw";
            var text = string.Join(" ", node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length > 70 ? text.Substring(0, 70) + "..." : text;
        }
    }
}
