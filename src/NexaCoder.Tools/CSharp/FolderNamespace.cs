using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Puts a class that was written without a namespace into the one of its folder. An 8B model wrote OrderForm.cs without one and OrderForm.Designer.cs in Desk.WinForms.
    /// These are two classes, so the build had an error for each control, and none of them says that. It worked on it until the server stopped answering, twice.
    /// </summary>
    static class FolderNamespace
    {
        const int MaxFiles = 100;
        const string Indent = "    ";

        /// <summary>A new file: with the namespace of the other half of its class, or else of all other files in the folder. Null when it has one, or the folder does not tell.</summary>
        public static (string Text, string Namespace)? Add(string fullPath, string content)
        {
            if (Bare(content) is not { } root) return null;
            var types = new HashSet<string>(root.Members.OfType<BaseTypeDeclarationSyntax>().Select(t => t.Identifier.ValueText), StringComparer.Ordinal);
            var found = new List<BaseNamespaceDeclarationSyntax?>(); // null: types without one
            try
            {
                var folder = Path.GetDirectoryName(fullPath)!;
                if (!Directory.Exists(folder)) return null;
                foreach (var file in Directory.EnumerateFiles(folder, "*.cs").Where(f => !string.Equals(f, fullPath, StringComparison.OrdinalIgnoreCase)).Take(MaxFiles))
                {
                    var other = CSharpStructure.Parse(TextFile.Read(file).Text).GetCompilationUnitRoot();
                    var spaces = other.Members.OfType<BaseNamespaceDeclarationSyntax>().ToList();
                    if (Base(file) == Base(fullPath) && spaces.FirstOrDefault(s => s.Members.OfType<BaseTypeDeclarationSyntax>().Any(t => types.Contains(t.Identifier.ValueText))) is { } half) return Within(content, root, half);
                    found.AddRange(spaces);
                    if (other.Members.OfType<BaseTypeDeclarationSyntax>().Any() && !other.Members.OfType<GlobalStatementSyntax>().Any()) found.Add(null);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            return found.Count > 0 && found[0] is { } first && found.All(n => n?.Name.ToString() == first.Name.ToString()) ? Within(content, root, first) : null;
        }

        /// <summary>A file that is written again as a whole, and had a namespace.</summary>
        public static (string Text, string Namespace)? Keep(string before, string content) =>
            Bare(content) is { } root && CSharpStructure.Parse(before).GetCompilationUnitRoot().Members is { Count: 1 } members && members[0] is BaseNamespaceDeclarationSyntax had ? Within(content, root, had) : null;

        /// <summary>A file with only types in it, and no namespace.</summary>
        static CompilationUnitSyntax? Bare(string content)
        {
            if (content.IndexOf("namespace", StringComparison.Ordinal) >= 0 && CSharpStructure.Parse(content).GetCompilationUnitRoot().Members.Any(m => m is BaseNamespaceDeclarationSyntax)) return null;
            var root = CSharpStructure.Parse(content).GetCompilationUnitRoot();
            return root.Members.Count > 0 && root.AttributeLists.Count == 0 && root.Externs.Count == 0 && root.Members.All(m => m is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax) &&
                   !root.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) && !root.ContainsDirectives ? root : null;
        }

        static (string, string) Within(string content, CompilationUnitSyntax root, BaseNamespaceDeclarationSyntax model)
        {
            var name = model.Name.ToString();
            int at = root.Usings.Count > 0 ? root.Usings.Last().FullSpan.End : 0;
            var top = content.Substring(0, at).TrimEnd('\n');
            if (top.Length > 0) top += "\n\n";
            if (model is FileScopedNamespaceDeclarationSyntax) return ($"{top}namespace {name};\n\n{content.Substring(at).Trim('\n')}\n", name);

            // The lines of a text that goes over several lines are not moved.
            var texts = root.DescendantTokens().Where(t => t.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.InterpolatedStringEndToken && t.Text.Contains('\n'))
                .Select(t => t.Span).ToList();
            var text = new StringBuilder(top).Append("namespace ").Append(name).Append("\n{\n");
            while (at < content.Length && content[at] == '\n') at++;
            var end = content.TrimEnd().Length;
            while (at < end)
            {
                int next = content.IndexOf('\n', at);
                if (next < 0 || next > end) next = end;
                if (next > at && !texts.Any(s => s.Start < at && at < s.End + 1)) text.Append(Indent);
                text.Append(content, at, next - at).Append('\n');
                at = next + 1;
            }

            return (text.Append("}\n").ToString(), name);
        }

        /// <summary>"OrderForm" of OrderForm.cs, OrderForm.Designer.cs and OrderForm.xaml.cs.</summary>
        static string Base(string path) => Path.GetFileName(path).Split('.')[0].ToUpperInvariant();
    }
}
