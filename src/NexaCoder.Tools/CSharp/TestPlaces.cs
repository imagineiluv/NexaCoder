using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Where the tests go that a request asks for: the test class of the type it names, or the new file for one. Asked for tests of CustomerService, which had
    /// none, an 8B model read the test classes of two other types and put its test into one of them, where it had to pay an order to reach the code.
    /// </summary>
    internal static class TestPlaces
    {
        const int MaxTypes = 3;

        /// <summary>A test class that is shorter shows too little of how tests are written here.</summary>
        const int SmallestModel = 300;

        static readonly Regex TestFile = new(@"(?<end>Tests|Test|Specs|Spec)\.cs$", RegexOptions.CultureInvariant);

        /// <summary>
        /// The test classes of the types that a request for tests names. When it asks for nothing but tests and the type it names first has none, the file to
        /// write; not next to a new feature, where the first name may be a parameter.
        /// </summary>
        /// <param name="names">In the order of the request; a plain word that is not "sure" counts only as the name of a type.</param>
        public static IEnumerable<string> Lines(SymbolIndex index, IReadOnlyList<string> sources, string request, IEnumerable<(string Name, bool Sure)> names, Func<string, string> display)
        {
            if (!CodingAgent.AsksForTests(request)) yield break;
            var tests = sources.Where(f => CodingAgent.IsTestFile(display(f))).ToList();
            if (tests.Count == 0) yield break;
            bool first = RuleClassifier.KeepsCode(request);
            foreach (var type in names.Select(n => TypeOf(index, sources, n.Name, n.Sure, display)).Where(t => t is not null).Distinct().Take(MaxTypes))
            {
                var hits = new[] { type + "Tests", type + "Test", type + "Specs", type + "Spec", type + "UnitTests" }
                    .SelectMany(n => index.Search(tests, n, "type", 2)).Where(h => h.Score == 100).ToList();
                if (hits.Count > 0) yield return $"- {display(hits[0].File)}:{hits[0].Entry.Line}-{hits[0].Entry.EndLine}  the tests of {type}: yours belong there";
                else if (first && NewFile(tests, request, type!, display) is { } line) yield return line;
                first = false;
            }
        }

        /// <summary>The type a name means, or whose member it means; null for one that is not in the code under test.</summary>
        static string? TypeOf(SymbolIndex index, IReadOnlyList<string> sources, string name, bool sure, Func<string, string> display)
        {
            var hits = index.Search(sources, name, sure ? null : "type", 20).Where(h => h.Score == 100 && !CodingAgent.IsTestFile(display(h.File))).ToList();
            var hit = hits.FirstOrDefault(h => h.Entry.IsType) ?? hits.FirstOrDefault();
            if (hit is null || hit.Entry.Kind is "enum" or "delegate" or "interface") return null;
            if (hit.Entry.IsType) return hit.Entry.Name;

            // Which class is meant is not known when several have a member of that name.
            return hits.Select(h => h.Entry.Container).Distinct().Count() == 1 ? hit.Entry.Container.Substring(hit.Entry.Container.LastIndexOf('.') + 1) : null;
        }

        static string? NewFile(IReadOnlyList<string> tests, string request, string type, Func<string, string> display)
        {
            var folders = tests.Where(f => TestFile.IsMatch(f)).GroupBy(f => Path.GetDirectoryName(f) ?? "", PathUtil.Comparer).ToList();
            var asked = folders.Where(g => request.Replace('\\', '/').IndexOf(PathUtil.ToSlash(display(g.Key)), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            var folder = asked.Count == 1 ? asked[0] : folders.Count == 1 ? folders[0] : null;
            if (folder is null) return null;

            var name = type + folder.GroupBy(f => TestFile.Match(f).Groups["end"].Value).OrderByDescending(g => g.Count()).First().Key;
            var model = folder.OrderBy(f => new FileInfo(f).Length is var size && size < SmallestModel ? long.MaxValue : size).First();
            return $"- there are no tests of {type} yet: write them into a new file {display(Path.Combine(folder.Key, name + ".cs"))}, class {name}, in the style of {display(model)}";
        }
    }
}
