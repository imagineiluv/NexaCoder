using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>What a stretch of C# is, for coloring code.</summary>
    public enum CSharpClass
    {
        Keyword,
        Type,
        Method,
        String,
        Number,
        Comment,
        Preprocessor,
    }

    /// <summary>A classified stretch of the text: <see cref="Length"/> characters from <see cref="Start"/>.</summary>
    public readonly struct ClassifiedSpan
    {
        public ClassifiedSpan(int start, int length, CSharpClass kind)
        {
            Start = start;
            Length = length;
            Kind = kind;
        }

        public int Start { get; }
        public int Length { get; }
        public CSharpClass Kind { get; }
    }

    /// <summary>
    /// Colors C# from its syntax alone (no compilation), for code shown in answers. Keywords, literals, comments and
    /// directives come from the tokens; type and method names from where they stand: declarations, type positions
    /// (a declaration's type, <c>new T()</c>, type arguments, attributes, casts) and calls. A name whose meaning needs the
    /// compiler (<c>Console</c> in <c>Console.WriteLine</c>) stays plain.
    /// Snippets parse as script code, so statements and members without a class around them read as they would in a file.
    /// </summary>
    public static class CSharpColorizer
    {
        static readonly CSharpParseOptions Options = new(LanguageVersion.Preview, DocumentationMode.Parse, SourceCodeKind.Script);

        /// <summary>The classified spans of <paramref name="code"/>, in order and not overlapping; the rest is plain.</summary>
        public static IReadOnlyList<ClassifiedSpan> Classify(string code)
        {
            var spans = new List<ClassifiedSpan>();
            var root = CSharpSyntaxTree.ParseText(code, Options).GetRoot();
            foreach (var token in root.DescendantTokens())
            {
                AddTrivia(spans, token.LeadingTrivia);
                if (token.Span.Length > 0 && Classify(token) is { } kind) Add(spans, token.SpanStart, token.Span.Length, kind);
                AddTrivia(spans, token.TrailingTrivia);
            }

            return spans;
        }

        static void Add(List<ClassifiedSpan> spans, int start, int length, CSharpClass kind)
        {
            // Never overlap the span before (a documentation comment's span can reach into what follows it).
            if (spans.Count > 0)
            {
                var last = spans[spans.Count - 1];
                int end = last.Start + last.Length;
                if (start < end)
                {
                    length -= end - start;
                    start = end;
                }
            }

            if (length > 0) spans.Add(new ClassifiedSpan(start, length, kind));
        }

        static void AddTrivia(List<ClassifiedSpan> spans, SyntaxTriviaList trivia)
        {
            foreach (var item in trivia)
            {
                CSharpClass? kind = item.Kind() switch
                {
                    SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or
                    SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia or
                    SyntaxKind.DisabledTextTrivia => CSharpClass.Comment,
                    _ when item.IsDirective => CSharpClass.Preprocessor,
                    _ => null,
                };
                // Documentation comments and directives are structured: their full span holds the /// and the # line.
                var span = item.HasStructure ? item.FullSpan : item.Span;
                if (kind is { } k && span.Length > 0) Add(spans, span.Start, span.Length, k);
            }
        }

        static CSharpClass? Classify(SyntaxToken token)
        {
            var kind = token.Kind();

            // Reserved keywords, and contextual ones where the parser read them as keywords (async, await, get, where, record...).
            if (SyntaxFacts.IsKeywordKind(kind)) return CSharpClass.Keyword;
            switch (kind)
            {
                case SyntaxKind.NumericLiteralToken:
                    return CSharpClass.Number;
                case SyntaxKind.StringLiteralToken:
                case SyntaxKind.Utf8StringLiteralToken:
                case SyntaxKind.CharacterLiteralToken:
                case SyntaxKind.SingleLineRawStringLiteralToken:
                case SyntaxKind.Utf8SingleLineRawStringLiteralToken:
                case SyntaxKind.MultiLineRawStringLiteralToken:
                case SyntaxKind.Utf8MultiLineRawStringLiteralToken:
                case SyntaxKind.InterpolatedStringStartToken:
                case SyntaxKind.InterpolatedVerbatimStringStartToken:
                case SyntaxKind.InterpolatedSingleLineRawStringStartToken:
                case SyntaxKind.InterpolatedMultiLineRawStringStartToken:
                case SyntaxKind.InterpolatedStringTextToken:
                case SyntaxKind.InterpolatedStringEndToken:
                case SyntaxKind.InterpolatedRawStringEndToken:
                    return CSharpClass.String;
                case SyntaxKind.IdentifierToken:
                    return Identifier(token);
                default:
                    return null;
            }
        }

        static CSharpClass? Identifier(SyntaxToken token)
        {
            switch (token.Parent)
            {
                case BaseTypeDeclarationSyntax type when type.Identifier == token:
                case DelegateDeclarationSyntax @delegate when @delegate.Identifier == token:
                case TypeParameterSyntax:
                case ConstructorDeclarationSyntax:
                case DestructorDeclarationSyntax:
                    return CSharpClass.Type;
                case MethodDeclarationSyntax method when method.Identifier == token:
                case LocalFunctionStatementSyntax function when function.Identifier == token:
                    return CSharpClass.Method;
                case SimpleNameSyntax name:
                    return Name(name, token.ValueText);
                default:
                    return null;
            }
        }

        static CSharpClass? Name(SimpleNameSyntax name, string text)
        {
            // A.B.Type: the whole qualified name stands where the type goes; its last part is the type.
            ExpressionSyntax whole = name.Parent switch
            {
                QualifiedNameSyntax qualified when qualified.Right == name => qualified,
                AliasQualifiedNameSyntax alias when alias.Name == name => alias,
                _ => name,
            };
            if (SyntaxFacts.IsInTypeOnlyContext(whole))
            {
                return text is "var" or "dynamic" or "unmanaged" or "notnull" ? CSharpClass.Keyword : CSharpClass.Type;
            }

            // Calls: M(), x.M(), x?.M(), M<T>().
            ExpressionSyntax target = name.Parent switch
            {
                MemberAccessExpressionSyntax access when access.Name == name => access,
                MemberBindingExpressionSyntax binding when binding.Name == name => binding,
                _ => name,
            };
            if (target.Parent is InvocationExpressionSyntax call && call.Expression == target)
            {
                return text == "nameof" && target == name ? CSharpClass.Keyword : CSharpClass.Method;
            }

            return null;
        }
    }
}
