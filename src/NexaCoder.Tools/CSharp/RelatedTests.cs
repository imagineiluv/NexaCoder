using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The test classes that use the types declared in changed files, found by the compiler. When no test uses them directly,
    /// those that use the code that uses them, and so on, up to three steps away.
    /// </summary>
    public static class RelatedTests
    {
        /// <summary>With more test classes than this a filter saves little: run all tests.</summary>
        const int MaxClasses = 30;
        const int MaxSteps = 3;
        const int MaxReferences = 100_000;

        internal static readonly HashSet<string> TestAttributes = new(StringComparer.Ordinal)
        {
            "Fact", "Theory", "Test", "TestCase", "TestCaseSource", "TestMethod", "DataTestMethod",
        };

        /// <summary>Full names of the classes; empty when there are none, or too many.</summary>
        public static Task<IReadOnlyList<string>> FindAsync(SemanticWorkspace workspace, string root, FileWalker walker, IReadOnlyCollection<string> changed, CancellationToken cancellationToken) =>
            workspace.UseAsync(root, walker, snapshot => Find(snapshot, changed), cancellationToken);

        static IReadOnlyList<string> Find(SemanticWorkspace.Snapshot snapshot, IReadOnlyCollection<string> changed)
        {
            var classes = new SortedSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(changed, PathUtil.Comparer);
            var files = changed.ToList();
            for (int step = 0; step <= MaxSteps && files.Count > 0; step++)
            {
                var types = new List<ISymbol>();
                foreach (var file in files)
                {
                    if (Model(snapshot, file) is not { } model) continue;
                    var tests = TestClasses(model, snapshot.CancellationToken).ToList();
                    classes.UnionWith(tests);

                    // Who uses a test class does not matter.
                    if (tests.Count > 0) continue;
                    types.AddRange(model.SyntaxTree.GetRoot(snapshot.CancellationToken).DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
                        .Select(t => model.GetDeclaredSymbol(t, snapshot.CancellationToken)).Where(t => t is not null).Select(t => (ISymbol)t!));
                }

                // The tests that were changed themselves are not enough: the changed code may have others.
                if ((step > 0 && classes.Count > 0) || types.Count == 0) break;
                files = ReferenceFinder.Find(snapshot, ReferenceFinder.Distinct(types), MaxReferences).References.Select(r => r.File).Distinct(PathUtil.Comparer).Where(seen.Add).ToList();
            }

            return classes.Count > MaxClasses ? Array.Empty<string>() : classes.ToList();
        }

        static SemanticModel? Model(SemanticWorkspace.Snapshot snapshot, string file)
        {
            if (snapshot.ProjectsContaining(file).FirstOrDefault() is not { } project) return null;
            var compilation = snapshot.Compile(project);
            var tree = compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file));
            return tree is null ? null : compilation.GetSemanticModel(tree);
        }

        static IEnumerable<string> TestClasses(SemanticModel model, CancellationToken token) =>
            model.SyntaxTree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(IsTest)
                .Select(m => m.Ancestors().OfType<TypeDeclarationSyntax>().LastOrDefault())
                .Where(t => t is not null)
                .Select(t => model.GetDeclaredSymbol(t!, token)?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None)) ?? "")
                .Where(n => n.Length > 0).Distinct();

        internal static bool IsTest(MethodDeclarationSyntax method) => method.AttributeLists.SelectMany(l => l.Attributes).Any(a => TestAttributes.Contains(NameOf(a)));

        static string NameOf(AttributeSyntax attribute)
        {
            var name = attribute.Name.ToString();
            name = name.Substring(name.LastIndexOf('.') + 1);
            return name.EndsWith("Attribute", StringComparison.Ordinal) ? name.Substring(0, name.Length - "Attribute".Length) : name;
        }
    }
}
