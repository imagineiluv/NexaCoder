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
    /// "SaveCommand = new RelayCommand(() =&gt; { /* Save logic */ });": it compiles, and the button does nothing. An 8B model wrote it while it moved three buttons into a control of
    /// their own; the real command was in the view model all the time.
    /// </summary>
    static class EmptyBody
    {
        // "// nothing to do", "/* ignored */": empty on purpose.
        static readonly Regex OnPurpose = new(@"\b(?:nothing|no[- ]?op|not?|never|ignored?|empty|intentional\w*|on purpose|does ?n.t|unused|only|already)\b|아무|없|않|무시|비워|비움|비어|필요|이미",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>What to tell the model about bodies with nothing but a comment that are new in a file, or null.</summary>
        public static string? Find(SemanticModel model, string before, CancellationToken token)
        {
            var known = new HashSet<string>(Of(CSharpStructure.Parse(before).GetRoot(token)).Select(b => b.Comment), StringComparer.Ordinal);
            var found = Of(model.SyntaxTree.GetRoot(token)).Where(b => !known.Contains(b.Comment)).ToList();
            if (found.Count == 0) return null;
            var lines = found.Take(3).Select(b =>
            {
                var set = b.Body.Ancestors().TakeWhile(a => a is not StatementSyntax and not MemberDeclarationSyntax).OfType<AssignmentExpressionSyntax>().FirstOrDefault()?.Left;
                var name = set switch { IdentifierNameSyntax id => id.Identifier.ValueText, MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText, _ => null };
                return $"line {b.Body.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {(name is null ? "this body" : name)} does nothing, there is only the comment \"{b.Comment}\"." +
                       (name is not null && Elsewhere(model, name, b.Body, token) is { } other ? $" {other} is there already and does the work: use that one, and take this out." : "");
            });
            return "code that does nothing: " + string.Join(" ", lines) + " Write the code that the comment stands for, or take the empty part out.";
        }

        static IEnumerable<(BlockSyntax Body, string Comment)> Of(SyntaxNode root) =>
            from body in root.DescendantNodes().OfType<BlockSyntax>()
            where body.Statements.Count == 0 && body.Parent is AnonymousFunctionExpressionSyntax or MethodDeclarationSyntax or LocalFunctionStatementSyntax
            let comment = string.Join(" ", body.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia)).Select(t => t.ToString().Trim('/', '*', ' ', '\r', '\n'))).Trim()
            where comment.Length > 0 && !OnPurpose.IsMatch(comment)
            select (body, comment.Length > 80 ? comment.Substring(0, 80) + "..." : comment);

        /// <summary>"OrdersViewModel.SaveCommand" for SaveCommand: a property of the same type in another class of the project.</summary>
        static string? Elsewhere(SemanticModel model, string name, SyntaxNode at, CancellationToken token)
        {
            var type = at.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } declared ? model.GetDeclaredSymbol(declared, token) : null;
            if (type?.GetMembers(name).OfType<IPropertySymbol>().FirstOrDefault() is not { } mine) return null;
            var others = model.Compilation.GetSymbolsWithName(name, SymbolFilter.Member, token).OfType<IPropertySymbol>()
                .Where(p => !SymbolEqualityComparer.Default.Equals(p.ContainingType, type) && SymbolEqualityComparer.Default.Equals(p.Type, mine.Type) && !IsEmpty(p, token)).ToList();
            return others.Count == 1 ? $"{others[0].ContainingType.Name}.{name}" : null;
        }

        /// <summary>The other class sets it with such an empty body as well.</summary>
        static bool IsEmpty(IPropertySymbol property, CancellationToken token) => property.ContainingType.DeclaringSyntaxReferences.Any(r => Of(r.GetSyntax(token))
            .Any(b => b.Body.Ancestors().OfType<AssignmentExpressionSyntax>().FirstOrDefault()?.Left.ToString() is { } left && (left == property.Name || left == "this." + property.Name)));
    }
}
