using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What is in a file, in a few words: its members with their lines, what each sets and what it calls. It stays in the conversation when the text of the file has to go.
    /// In the evaluation of an 8B model, runs that failed read a file again seven times on average, those that passed not once: with room for two files, following what
    /// happens to a value through six of them never came to an end.
    /// </summary>
    static class CodeDigest
    {
        const int MaxChars = 420;
        const int MaxNames = 6;
        const int MaxParameters = 80;

        // They change nothing and say little about what the code does.
        static readonly HashSet<string> Plain = new(StringComparer.Ordinal)
        {
            "ToString", "Equals", "GetHashCode", "CompareTo", "StartsWith", "EndsWith", "Contains", "Trim", "Split", "Substring", "Replace", "Format", "Join", "Concat", "Where", "Select", "SelectMany",
            "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "GroupBy", "ToList", "ToArray", "ToDictionary", "First", "FirstOrDefault", "Last", "LastOrDefault", "Single", "SingleOrDefault",
            "Any", "All", "Count", "Sum", "Min", "Max", "Average", "Distinct", "Take", "Skip", "Cast", "OfType", "ConfigureAwait", "TryGetValue", "nameof",
        };

        static readonly Regex Binding = new(@"\{Binding\s+(?:Path=)?(?<path>[\p{L}_][\w.]*)(?=\s*[,}])", RegexOptions.CultureInvariant);

        /// <summary>What lines <paramref name="from"/> to <paramref name="to"/> of a C# or XAML file have; null for another file, or when there is nothing to say.</summary>
        public static string? Of(string path, int from, int to)
        {
            try
            {
                if (!File.Exists(path)) return null;
                if (SyntaxChecker.IsCSharp(path)) return OfCode(TextFile.Read(path).Text, from, to);
                return XamlNames.IsXaml(path) ? OfXaml(TextFile.Read(path).Text, from, to) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
            {
                return null;
            }
        }

        internal static string? OfCode(string text, int from = 1, int to = int.MaxValue)
        {
            var types = CSharpStructure.Parse(text).GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(t => Inside(t, from, to)).ToList();
            if (types.Count == 0) return null;
            string all = "";
            foreach (int detail in new[] { 2, 1, 0 })
            {
                all = string.Join(" ", types.Select(t => Describe(t, from, to, detail)));
                if (all.Length <= MaxChars) return all;
            }

            return all.Substring(0, all.LastIndexOf(' ', MaxChars)).TrimEnd(',', ';', ' ') + " ...";
        }

        /// <param name="detail">2: what a method sets and calls, 1: what it sets, 0: its name and lines.</param>
        static string Describe(BaseTypeDeclarationSyntax type, int from, int to, int detail)
        {
            var kind = type switch { InterfaceDeclarationSyntax => "interface", StructDeclarationSyntax => "struct", EnumDeclarationSyntax => "enum", RecordDeclarationSyntax => "record", _ => "class" };
            var parts = new List<string>();
            if (type is EnumDeclarationSyntax values) parts.Add(Names(values.Members.Select(m => m.Identifier.ValueText)));
            if (type is TypeDeclarationSyntax owner)
            {
                var members = owner.Members.Where(m => Inside(m, from, to)).ToList();
                var fields = members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables).Select(v => v.Identifier.ValueText).ToList();
                if (fields.Count > 0) parts.Add("fields " + Names(fields));
                var properties = members.OfType<PropertyDeclarationSyntax>().Select(p => p.Identifier.ValueText).ToList();
                if (properties.Count > 0) parts.Add("properties " + Names(properties));
                parts.AddRange(members.OfType<BaseMethodDeclarationSyntax>().Select(m => Describe(m, detail)));
            }

            return $"{kind} {type.Identifier.ValueText}{(parts.Count == 0 ? "" : ": " + string.Join("; ", parts))}.";
        }

        static string Describe(BaseMethodDeclarationSyntax method, int detail)
        {
            var name = method switch
            {
                MethodDeclarationSyntax m => m.Identifier.ValueText,
                ConstructorDeclarationSyntax => "constructor",
                _ => method.Kind().ToString().Replace("Declaration", "").ToLowerInvariant(),
            };
            var parameters = Regex.Replace(method.ParameterList.ToString(), @"\s+", " ");
            var sb = new StringBuilder(name).Append(detail == 0 || parameters.Length > MaxParameters ? "" : parameters).Append(' ').Append(Lines(method));
            if (detail > 0 && method is not ConstructorDeclarationSyntax && Sets(method).ToList() is { Count: > 0 } sets) sb.Append(" sets ").Append(Names(sets));
            if (detail > 1 && Calls(method).ToList() is { Count: > 0 } calls) sb.Append(detail > 0 && sb.ToString().Contains(" sets ") ? ", calls " : " calls ").Append(Names(calls));
            return sb.ToString();
        }

        /// <summary>What a method changes outside of itself: "customer.Outstanding", "_total", not its local variables.</summary>
        static IEnumerable<string> Sets(BaseMethodDeclarationSyntax method)
        {
            var locals = new HashSet<string>(method.DescendantNodes().Select(n => n switch
            {
                VariableDeclaratorSyntax v => v.Identifier.ValueText,
                SingleVariableDesignationSyntax d => d.Identifier.ValueText,
                ParameterSyntax p => p.Identifier.ValueText,
                ForEachStatementSyntax f => f.Identifier.ValueText,
                _ => "",
            }), StringComparer.Ordinal);
            return method.DescendantNodes().Select(n => n switch
            {
                AssignmentExpressionSyntax { Parent: not InitializerExpressionSyntax } a => a.Left,
                PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression) => p.Operand,
                PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression) => p.Operand,
                _ => null,
            }).Select(target => target switch
            {
                IdentifierNameSyntax i when !locals.Contains(i.Identifier.ValueText) => i.Identifier.ValueText,
                MemberAccessExpressionSyntax m => Short(m),
                ElementAccessExpressionSyntax { Expression: IdentifierNameSyntax list } when !locals.Contains(list.Identifier.ValueText) => list.Identifier.ValueText + "[]",
                _ => null,
            }).Where(s => s is not null).Select(s => s!);
        }

        static IEnumerable<string> Calls(BaseMethodDeclarationSyntax method) => method.DescendantNodes().OfType<InvocationExpressionSyntax>().Select(call => call.Expression switch
        {
            SimpleNameSyntax s when !Plain.Contains(s.Identifier.ValueText) => s.Identifier.ValueText,
            MemberAccessExpressionSyntax m when !Plain.Contains(m.Name.Identifier.ValueText) && m.Expression is IdentifierNameSyntax or ThisExpressionSyntax or MemberAccessExpressionSyntax => Short(m),
            _ => null,
        }).Where(s => s is not null).Select(s => s!);

        /// <summary>"order.Customer.Total" as "Customer.Total": its last two names, without "this."; null when it is not made of names only.</summary>
        static string? Short(MemberAccessExpressionSyntax access) => access.Expression switch
        {
            ThisExpressionSyntax => access.Name.Identifier.ValueText,
            IdentifierNameSyntax i => i.Identifier.ValueText + "." + access.Name.Identifier.ValueText,
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText + "." + access.Name.Identifier.ValueText,
            _ => null,
        };

        internal static string? OfXaml(string text, int from = 1, int to = int.MaxValue)
        {
            var root = XDocument.Parse(text, LoadOptions.SetLineInfo).Root;
            if (root is null) return null;
            var elements = root.DescendantsAndSelf().Where(e => ((IXmlLineInfo)e).LineNumber is var line && line >= from && line <= to).ToList();
            var parts = new List<string>();
            var named = elements.Select(e => (Element: e, Name: e.Attributes().FirstOrDefault(a => a.Name.LocalName == "Name" && !a.IsNamespaceDeclaration)?.Value)).Where(e => e.Name is not null).ToList();
            if (named.Count > 0) parts.Add(Names(named.Select(e => $"{e.Name} ({e.Element.Name.LocalName}, line {((IXmlLineInfo)e.Element).LineNumber})"), 2 * MaxNames));
            var bound = elements.SelectMany(e => e.Attributes()).SelectMany(a => Binding.Matches(a.Value).Cast<Match>()).Select(m => m.Groups["path"].Value).Distinct(StringComparer.Ordinal).ToList();
            if (bound.Count > 0) parts.Add("binds " + Names(bound, 2 * MaxNames));
            var keys = elements.SelectMany(e => e.Attributes()).Where(a => a.Name.LocalName == "Key" && a.Name.NamespaceName.Length > 0).Select(a => a.Value).ToList();
            if (keys.Count > 0) parts.Add("resources " + Names(keys));
            var described = $"{root.Name.LocalName}{(parts.Count == 0 ? "" : ": " + string.Join("; ", parts))}.";
            return parts.Count == 0 ? null : described.Length <= MaxChars ? described : described.Substring(0, described.LastIndexOf(' ', MaxChars)).TrimEnd(',', ';', ' ') + " ...";
        }

        static string Names(IEnumerable<string> names, int max = MaxNames)
        {
            var all = names.Distinct(StringComparer.Ordinal).ToList();
            return string.Join(", ", all.Take(max)) + (all.Count > max ? $" and {all.Count - max} more" : "");
        }

        static bool Inside(SyntaxNode node, int from, int to)
        {
            var span = node.GetLocation().GetLineSpan();
            return span.StartLinePosition.Line + 1 <= to && span.EndLinePosition.Line + 1 >= from;
        }

        static string Lines(SyntaxNode node)
        {
            var span = node.GetLocation().GetLineSpan();
            return span.StartLinePosition.Line == span.EndLinePosition.Line ? $"{span.StartLinePosition.Line + 1}" : $"{span.StartLinePosition.Line + 1}-{span.EndLinePosition.Line + 1}";
        }
    }
}
