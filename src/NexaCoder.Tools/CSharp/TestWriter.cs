using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using NexaCoder.Core.Files;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Llm;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>Test classes a new test can go into, and the test method in a model's answer made ready for one of them.</summary>
    internal static class TestWriter
    {
        const int MaxHelperLines = 40;

        static readonly Regex Fenced = new(@"^[ \t]*```[^\n`]*\n(?<code>.*?)^[ \t]*```", RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.Singleline);
        static readonly Regex Assertion = new(@"^(?:[\w<>?,\[\] ]+=\s*)?(?:await\s+)?(?:\w+\.)*\w*Assert\w*\.|\.Should\w*\(", RegexOptions.CultureInvariant);
        static readonly Regex Throws = new(@"Throw", RegexOptions.CultureInvariant);
        static readonly Regex UsingLine = new(@"^[ \t]*using\s+[\w.= ]+;[ \t]*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>The classes with tests that end before the class does, so that one more can follow.</summary>
        public static IEnumerable<TestClass> Classes(string path, string text)
        {
            foreach (var type in Types(text))
            {
                var tests = Tests(type.Node).ToList();
                if (tests.Count > 0 && Line(type.Node.CloseBraceToken.SpanStart, type.Node) > EndLine(tests[tests.Count - 1])) yield return new TestClass(path, type.Name, tests.Select(t => t.Identifier.Text).ToList());
            }
        }

        /// <summary>The file of the class; when that is too much, how the class starts, its helpers, and as many tests as fit.</summary>
        public static string Excerpt(TestClass target, string text, int tokens)
        {
            text = Normalized(text);
            if (TokenEstimator.Estimate(text) <= tokens) return text.TrimEnd('\n') + "\n";
            var lines = TextFile.SplitLines(text);
            if (Find(text, target.Name) is not { } type) return "";
            var show = new SortedSet<int>(Enumerable.Range(1, Math.Min(lines.Count, Line(type.OpenBraceToken.SpanStart, type))));
            show.Add(EndLine(type));
            int room = tokens - TokenEstimator.Estimate(string.Join("\n", show.Select(l => lines[l - 1])));
            foreach (var member in type.Members.OrderBy(m => m is MethodDeclarationSyntax method && RelatedTests.IsTest(method)))
            {
                int start = CSharpStructure.ExtendedStartLine(member), end = EndLine(member);
                bool test = member is MethodDeclarationSyntax method && RelatedTests.IsTest(method);
                if (!test && end - start >= MaxHelperLines) continue;
                int size = TokenEstimator.Estimate(string.Join("\n", lines.Skip(start - 1).Take(end - start + 1)));
                if (size > room) continue;
                room -= size;
                show.UnionWith(Enumerable.Range(start, end - start + 1));
            }

            var sb = new StringBuilder();
            int last = 0;
            foreach (int line in show)
            {
                if (line > last + 1 && lines.Skip(last).Take(line - last - 1).Any(l => l.Trim().Length > 0)) sb.Append("        // ...\n");
                sb.Append(lines[line - 1]).Append('\n');
                last = line;
            }

            return sb.ToString();
        }

        /// <summary>The first new test in the answer, to go after the last test of the class.</summary>
        public static (NewTest? Test, string Problem) Read(TestClass target, string text, string answer)
        {
            text = Normalized(text);
            answer = Normalized(answer);
            if (Find(text, target.Name) is not { } type) return (null, "The test class is gone.");
            var blocks = Fenced.Matches(answer).Cast<Match>().Select(m => m.Groups["code"].Value).DefaultIfEmpty(answer);
            var methods = blocks.SelectMany(MethodsIn).ToList();
            if (methods.Count == 0) return (null, "There was no test method with its attribute in a ```csharp block.");
            var taken = new HashSet<string>(CSharpStructure.Collect(type.SyntaxTree).Select(s => s.Name), StringComparer.Ordinal);
            if (methods.FirstOrDefault(m => !taken.Contains(m.Identifier.Text)) is not { } method) return (null, $"The class has {methods[0].Identifier.Text} already. Write a new test, with a name of its own.");
            if (method.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error) return (null, "It is not valid C#: " + error.GetMessage(System.Globalization.CultureInfo.InvariantCulture));

            var last = Tests(type).Last();
            var lines = text.Split('\n');
            int first = Line(last.SpanStart, last), end = EndLine(last);
            for (int start = end; start >= first; start--)
            {
                var anchor = string.Join("\n", lines.Skip(start - 1).Take(end - start + 1));
                int at = text.IndexOf(anchor, StringComparison.Ordinal);
                if (anchor.Trim().Length == 0 || text.IndexOf(anchor, at + 1, StringComparison.Ordinal) >= 0) continue;
                var line = lines[first - 1];
                var code = Indented(method, line.Substring(0, line.Length - line.TrimStart().Length));
                return (new NewTest(target.Name + "." + method.Identifier.Text, code, anchor, anchor + "\n\n" + code, first, end), "");
            }

            return (null, "The test class has no place for it.");
        }

        /// <summary>The assertion on this line of the test and the first step after it, when there is one.</summary>
        public static (string Failed, string Next)? NotReached(TestClass target, string text, NewTest test, int line)
        {
            var name = test.Name.Substring(test.Name.LastIndexOf('.') + 1);
            if (Find(Normalized(text), target.Name) is not { } type || Tests(type).FirstOrDefault(t => t.Identifier.Text == name)?.Body is not { } body) return null;
            var statements = body.Statements;
            int at = statements.IndexOf(s => Line(s.SpanStart, s) <= line && line <= EndLine(s));
            if (at < 0 || !IsAssertion(statements[at]) || IsStep(statements[at])) return null;
            return statements.Skip(at + 1).FirstOrDefault(IsStep) is { } next ? (Shown(statements[at]), Shown(next)) : null;
        }

        /// <summary>Whether a statement does something, and not only checks what came out.</summary>
        static bool IsStep(StatementSyntax statement)
        {
            var calls = statement.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
            return IsAssertion(statement) ? calls.Any(c => Throws.IsMatch(c.Expression.ToString())) : calls.Count > 0 || statement.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any();
        }

        static bool IsAssertion(StatementSyntax statement) => statement is ExpressionStatementSyntax or LocalDeclarationStatementSyntax && Assertion.IsMatch(statement.ToString());

        static string Shown(StatementSyntax statement)
        {
            var text = Regex.Replace(statement.ToString(), @"\s+", " ");
            return "`" + (text.Length > 160 ? text.Substring(0, 160) + "..." : text) + "`";
        }

        /// <summary>The test methods in code that may be a whole file, a class, or only the method.</summary>
        static IEnumerable<MethodDeclarationSyntax> MethodsIn(string code)
        {
            var found = Methods(code);
            return found.Count > 0 ? found : Methods("class Answer\n{\n" + UsingLine.Replace(code, "") + "\n}\n");
        }

        static List<MethodDeclarationSyntax> Methods(string code) =>
            CSharpStructure.Parse(code).GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Where(RelatedTests.IsTest).ToList();

        /// <summary>The method with this indentation. Lines inside a string stay as they are.</summary>
        static string Indented(MethodDeclarationSyntax method, string indent)
        {
            var tree = method.SyntaxTree;
            var from = tree.GetLineSpan(method.Span).StartLinePosition;
            var inString = new HashSet<int>(method.DescendantTokens().Where(t => t.Text.IndexOf('\n') >= 0)
                .Select(t => tree.GetLineSpan(t.Span)).SelectMany(s => Enumerable.Range(s.StartLinePosition.Line + 1, s.EndLinePosition.Line - s.StartLinePosition.Line)));
            var lines = method.ToString().Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (inString.Contains(from.Line + i)) continue;
                int strip = i == 0 ? 0 : lines[i].TakeWhile(char.IsWhiteSpace).Take(from.Character).Count();
                var line = lines[i].Substring(strip).TrimEnd();
                lines[i] = line.Length == 0 ? "" : indent + line;
            }

            return string.Join("\n", lines);
        }

        static IEnumerable<(string Name, ClassDeclarationSyntax Node)> Types(string text) =>
            CSharpStructure.Collect(CSharpStructure.Parse(text)).Where(s => s.Node is ClassDeclarationSyntax { Parent: not TypeDeclarationSyntax, TypeParameterList: null } c && c.Modifiers.All(m => m.Text != "abstract"))
                .Select(s => (s.QualifiedName, (ClassDeclarationSyntax)s.Node));

        internal static IReadOnlyList<string> MethodNames(string path, string text) => Types(text).SelectMany(t => Tests(t.Node).Select(m => t.Name + "." + m.Identifier.Text)).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>
        /// Whether a method of an assembly was compiled from this very file: its portable PDB names the file, with the same bytes.
        /// False when the assembly has the method from another file, or does not have it. Null when that cannot be told: without a
        /// PDB, with a Windows PDB (classic projects), or when the method has several versions.
        /// </summary>
        internal static bool? ProvesTestSource(string assembly, string source, string method)
        {
            try
            {
                using var peStream = File.OpenRead(assembly);
                using var pe = new PEReader(peStream);
                var metadata = pe.GetMetadataReader();
                var methods = metadata.TypeDefinitions.SelectMany(t =>
                {
                    var type = metadata.GetTypeDefinition(t);
                    string full = FullName(metadata, type);
                    return type.GetMethods().Where(m => full + "." + metadata.GetString(metadata.GetMethodDefinition(m).Name) == method);
                }).ToList();
                if (methods.Count == 0) return false;

                var pdb = Path.ChangeExtension(assembly, ".pdb");
                if (methods.Count != 1 || !File.Exists(pdb)) return null;
                using var pdbStream = File.OpenRead(pdb);
                using var symbols = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
                var debug = symbols.GetMetadataReader();
                if (debug.DebugMetadataHeader is not { } header) return null;
                var id = new BlobContentId(header.Id);
                if (!pe.ReadDebugDirectory().Any(entry => entry.Type == DebugDirectoryEntryType.CodeView && entry.Stamp == id.Stamp &&
                    pe.ReadCodeViewDebugDirectoryData(entry).Guid == id.Guid)) return null; // of another build

                var selected = methods[0];
                // An async method has its lines in the state machine made from it.
                var infos = new[] { debug.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(MetadataTokens.GetRowNumber(selected))) }
                    .Concat(debug.MethodDebugInformation.Select(h => debug.GetMethodDebugInformation(h)).Where(i => i.GetStateMachineKickoffMethod() == selected));
                bool seen = false;
                foreach (var info in infos)
                {
                    foreach (var point in info.GetSequencePoints())
                    {
                        var handle = point.Document.IsNil ? info.Document : point.Document;
                        if (point.IsHidden || handle.IsNil) continue;
                        seen = true;
                        var document = debug.GetDocument(handle);
                        // A path of this PC names the file. It may be mapped, though (deterministic builds): then the bytes decide.
                        var path = debug.GetString(document.Name);
                        if (Path.IsPathRooted(path) && File.Exists(path) && !PathUtil.Comparer.Equals(PathUtil.Normalize(path), PathUtil.Normalize(source))) continue;
                        var algorithm = debug.GetGuid(document.HashAlgorithm);
                        using HashAlgorithm? sha = algorithm == Sha256Id ? SHA256.Create() : algorithm == Sha1Id ? SHA1.Create() : null;
                        if (sha is null || document.Hash.IsNil) return null;
                        using var file = File.OpenRead(source);
                        if (sha.ComputeHash(file).SequenceEqual(debug.GetBlobBytes(document.Hash))) return true;
                    }
                }

                return seen ? false : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }

        static readonly Guid Sha256Id = new("8829d00f-11b8-4213-878b-770e8597ac16");
        static readonly Guid Sha1Id = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");

        /// <summary>"Ns.Outer.Inner", as the names of the tests are given.</summary>
        static string FullName(MetadataReader metadata, TypeDefinition type)
        {
            string name = metadata.GetString(type.Name);
            if (type.GetDeclaringType() is { IsNil: false } outer) return FullName(metadata, metadata.GetTypeDefinition(outer)) + "." + name;
            string ns = metadata.GetString(type.Namespace);
            return ns.Length == 0 ? name : ns + "." + name;
        }

        static ClassDeclarationSyntax? Find(string text, string name) => Types(text).FirstOrDefault(t => t.Name == name).Node;

        static IEnumerable<MethodDeclarationSyntax> Tests(ClassDeclarationSyntax type) => type.Members.OfType<MethodDeclarationSyntax>().Where(RelatedTests.IsTest);

        static int Line(int position, SyntaxNode node) => node.SyntaxTree.GetText().Lines.GetLineFromPosition(position).LineNumber + 1;

        static int EndLine(SyntaxNode node) => Line(node.Span.End, node);

        static string Normalized(string text) => text.Replace("\r\n", "\n");
    }
}
