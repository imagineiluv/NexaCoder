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
    /// The fields of the controls that InitializeComponent makes. An 8B model wrote the designer file of a new window without them: 57 build errors, one for each use of a
    /// control in both files, and with the six fields 12.
    /// </summary>
    static class ControlFields
    {
        /// <summary>The text with a field for each control that is made and that nothing declares; no names when there is none, or the class does not end on a line of its own.</summary>
        public static (string Text, IReadOnlyList<string> Names) Declare(SemanticModel model, string text, CancellationToken token)
        {
            var none = (text, (IReadOnlyList<string>)Array.Empty<string>());
            var init = model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.ValueText == "InitializeComponent" && m.Body is not null);
            if (init?.Parent is not ClassDeclarationSyntax type || type.CloseBraceToken.IsMissing) return none;
            for (ITypeSymbol? t = model.GetDeclaredSymbol(type, token); t is not null; t = t.BaseType)
            {
                if (t.TypeKind == TypeKind.Error) return none; // it may have them
            }

            var fields = new List<(string Name, string Type)>();
            foreach (var made in init.Body!.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression).OfType<AssignmentExpressionSyntax>())
            {
                if (made.Right is not ObjectCreationExpressionSyntax creation || Name(made.Left) is not { } name || fields.Any(f => f.Name == name)) continue;
                var found = model.GetSymbolInfo(made.Left, token);
                if (found.Symbol is not null || found.CandidateSymbols.Length > 0 || model.GetTypeInfo(creation, token).Type is not INamedTypeSymbol { TypeKind: TypeKind.Class } kind) continue;
                var known = kind.AllInterfaces.Select(i => i.ToDisplayString()).ToList();
                if (known.Contains("System.ComponentModel.IContainer")) fields.Add((name, "System.ComponentModel.IContainer"));
                else if (known.Contains("System.ComponentModel.IComponent")) fields.Add((name, creation.Type.ToString()));
            }

            int brace = type.CloseBraceToken.SpanStart, line = text.LastIndexOf('\n', brace) + 1;
            var indent = text.Substring(line, brace - line);
            if (fields.Count == 0 || indent.Trim().Length > 0) return none;
            var before = text.Substring(0, line);
            var added = string.Concat(fields.Select(f => $"{indent}    private {f.Type} {f.Name};\n"));
            return ($"{before}{(before.TrimEnd(' ', '\t', '\n').EndsWith(";", StringComparison.Ordinal) ? "" : "\n")}{added}{text.Substring(line)}", fields.Select(f => f.Name).ToList());
        }

        static string? Name(ExpressionSyntax left) => left switch
        {
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax name => name.Identifier.ValueText,
            _ => null,
        };
    }
}
