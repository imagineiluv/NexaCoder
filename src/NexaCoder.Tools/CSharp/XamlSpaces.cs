using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.CodeAnalysis;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The xmlns declarations of a WPF file, as MissingUsings is for C#. An 8B model wrote &lt;local:OrderButtons /&gt; into a window without xmlns:local, and got the same
    /// refusal 13 times in three rounds; and it wrote the address of xmlns:mc from memory, which the build answers with MC3072.
    /// </summary>
    static class XamlSpaces
    {
        const string X = "http://schemas.microsoft.com/winfx/2006/xaml";

        /// <summary>The addresses a usual prefix can have; the first is the one to write.</summary>
        static readonly Dictionary<string, string[]> Usual = new(StringComparer.Ordinal)
        {
            [""] = new[] { XamlNames.Presentation, "http://schemas.microsoft.com/netfx/2007/xaml/presentation", "http://schemas.microsoft.com/netfx/2009/xaml/presentation" },
            ["x"] = new[] { X, "http://schemas.microsoft.com/winfx/2009/xaml" },
            ["mc"] = new[] { "http://schemas.openxmlformats.org/markup-compatibility/2006" },
            ["d"] = new[] { "http://schemas.microsoft.com/expression/blend/2008", "http://schemas.microsoft.com/expression/blend/2006" },
        };

        static readonly Regex Root = new(@"\A\s*(?:(?:<\?.*?\?>|<!--.*?-->)\s*)*<[\w.:]+(?<attributes>(?:\s+[\w.:]+\s*=\s*(?:""[^""]*""|'[^']*'))*)\s*/?>", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        static readonly Regex Declaration = new(@"(?<space>\s+)xmlns(?::(?<prefix>\w+))?\s*=\s*(?:""(?<uri>[^""]*)""|'(?<uri>[^']*)')", RegexOptions.CultureInvariant);
        static readonly Regex InValue = new(@"\{x:(?:Type|Static)\s+(?<prefix>\w+):(?<type>\w+)", RegexOptions.CultureInvariant);

        /// <summary>The prefixes of a file: declared anywhere, and used, with the types they are used for.</summary>
        sealed class Prefixes
        {
            public readonly HashSet<string> Declared = new(StringComparer.Ordinal) { "xml", "xmlns" };
            public readonly Dictionary<string, HashSet<string>> Used = new(StringComparer.Ordinal);

            /// <summary>Those of elements and attributes: without a declaration the file is no XML.</summary>
            public readonly HashSet<string> InNames = new(StringComparer.Ordinal);
            public string? Class;

            public IEnumerable<string> Missing => Used.Keys.Where(p => !Declared.Contains(p));

            public void Use(string prefix, string type, bool inName)
            {
                if (!Used.TryGetValue(prefix, out var types)) Used[prefix] = types = new HashSet<string>(StringComparer.Ordinal);
                if (type.Length > 0) types.Add(type);
                if (inName) InNames.Add(prefix);
            }
        }

        /// <summary>Whether <see cref="Repair"/> can have something to do; fast, without the project.</summary>
        public static bool MayNeed(string text) =>
            Root.Match(text) is { Success: true } root && Read(text) is { } prefixes && (prefixes.Missing.Any() || Declarations(root).Any(d => Wrong(Prefix(d), d.Groups["uri"].Value)));

        /// <summary>The text with its declarations put right, and what was done; null when there is nothing to do, or when the file is not one of WPF.</summary>
        /// <param name="before">The text before the change; null for a new file.</param>
        /// <param name="isWpf">Whether the project of the file is one.</param>
        /// <param name="find">The clr-namespace of a type of the code by its name; null when there is none, or more than one.</param>
        public static (string Text, string What)? Repair(string text, string? before, bool isWpf, Func<string, string?> find)
        {
            if (Root.Match(text) is not { Success: true } root || Read(text) is not { } prefixes) return null;
            var declarations = Declarations(root);
            var own = declarations.FirstOrDefault(d => Prefix(d).Length == 0)?.Groups["uri"].Value;
            bool isOther = own is not null && !Usual[""].Contains(own, StringComparer.Ordinal) && !Wrong("", own);
            if (isOther || (own is null && !isWpf && (before is null || before.IndexOf("\"" + XamlNames.Presentation + "\"", StringComparison.Ordinal) < 0))) return null;

            var done = new List<string>();
            var updated = text;
            foreach (var declaration in declarations.Where(d => Wrong(Prefix(d), d.Groups["uri"].Value)).OrderByDescending(d => d.Index))
            {
                var uri = declaration.Groups["uri"];
                var right = Usual[Prefix(declaration)][0];
                updated = updated.Substring(0, uri.Index) + right + updated.Substring(uri.Index + uri.Length);
                done.Insert(0, $"{Name(Prefix(declaration))} has the address \"{right}\"");
            }

            var added = new List<string>();
            foreach (var prefix in prefixes.Missing.OrderBy(p => p.Length == 0 ? 0 : p == "x" ? 1 : 2))
            {
                if (Usual.TryGetValue(prefix, out var usual))
                {
                    added.Add($"{Name(prefix)}=\"{usual[0]}\"");
                    continue;
                }

                var types = prefixes.Used[prefix];
                var spaces = types.Select(t => find(t) ?? OfSystem(prefix, t)).Where(s => s is not null).Distinct(StringComparer.Ordinal).ToList();
                if (spaces.Count == 1) added.Add($"{Name(prefix)}=\"{spaces[0]}\"");
                else if (spaces.Count == 0 && prefix == "local" && prefixes.InNames.Contains(prefix) && prefixes.Class?.LastIndexOf('.') is > 0 and var dot)
                {
                    added.Add($"{Name(prefix)}=\"clr-namespace:{prefixes.Class.Substring(0, dot)}\"");
                    done.Add($"there is no class {string.Join(" or ", types.Take(3))} in the code yet, so create it");
                }
            }

            if (added.Count > 0)
            {
                // Next to the others, on a line of its own when they have one.
                var last = Declarations(Root.Match(updated)).LastOrDefault();
                int at = last is null ? Root.Match(updated).Groups["attributes"].Index : last.Index + last.Length;
                var space = last?.Groups["space"].Value is { } own2 && own2.IndexOf('\n') >= 0 ? own2.Substring(own2.LastIndexOf('\n')) : " ";
                updated = updated.Substring(0, at) + string.Concat(added.Select(a => space + a)) + updated.Substring(at);
                done.Insert(0, $"{string.Join(" and ", added)} {(added.Count == 1 ? "was" : "were")} missing in the first element, and {(added.Count == 1 ? "is" : "are")} there now");
            }

            return done.Count == 0 || updated == text ? null : (updated, string.Join("; ", done));
        }

        /// <summary>The namespace of a type as XAML names it, when the code of the project or of those it references declares it once.</summary>
        public static string? SpaceOf(SemanticWorkspace.Snapshot snapshot, ProjectInfo project, string type)
        {
            foreach (var place in new[] { project }.Concat(project.ProjectReferences.Select(snapshot.Find).Where(p => p is not null).Select(p => p!)))
            {
                var spaces = snapshot.Compile(place).GetSymbolsWithName(type, SymbolFilter.Type, snapshot.CancellationToken).OfType<INamedTypeSymbol>()
                    .Where(t => t.ContainingType is null && !t.ContainingNamespace.IsGlobalNamespace).Select(t => t.ContainingNamespace.ToDisplayString()).Distinct(StringComparer.Ordinal).ToList();
                if (spaces.Count > 1) return null;
                if (spaces.Count == 1) return $"clr-namespace:{spaces[0]}{(place == project ? "" : $";assembly={(place.AssemblyName.Length > 0 ? place.AssemblyName : place.Name)}")}";
            }

            return null;
        }

        static string? OfSystem(string prefix, string type) =>
            prefix is "sys" or "system" or "s" && typeof(object).Assembly.GetType("System." + type) is { IsPublic: true } ? "clr-namespace:System;assembly=mscorlib" : null;

        static string Name(string prefix) => prefix.Length == 0 ? "xmlns" : "xmlns:" + prefix;

        static string Prefix(Match declaration) => declaration.Groups["prefix"].Value;

        static List<Match> Declarations(Match root) =>
            root.Groups["attributes"] is var attributes ? Declaration.Matches(root.Value).Cast<Match>().Where(d => d.Index >= attributes.Index).ToList() : new List<Match>();

        /// <summary>An address that nothing has. One of another framework (MAUI, Avalonia) or of a library is not one.</summary>
        static bool Wrong(string prefix, string uri) =>
            Usual.TryGetValue(prefix, out var right) && !right.Contains(uri, StringComparer.Ordinal) && uri.StartsWith("http://schemas.", StringComparison.Ordinal) &&
            (prefix.Length > 0 || uri.IndexOf("winfx", StringComparison.Ordinal) >= 0);

        /// <summary>Null when the file is no XML for another reason.</summary>
        static Prefixes? Read(string text)
        {
            var found = new Prefixes();
            try
            {
                // Without namespaces the reader takes "local:Buttons" as a name like any other.
                using var reader = new XmlTextReader(new StringReader(text)) { Namespaces = false, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    Note(reader.Name, isElement: true);
                    while (reader.MoveToNextAttribute())
                    {
                        if (reader.Name == "xmlns" || reader.Name.StartsWith("xmlns:", StringComparison.Ordinal))
                        {
                            found.Declared.Add(reader.Name.Length > 6 ? reader.Name.Substring(6) : "");
                            continue;
                        }

                        Note(reader.Name, isElement: false);
                        if (reader.Name == "x:Class") found.Class ??= reader.Value;
                        if (reader.Name.EndsWith(":Ignorable", StringComparison.Ordinal))
                        {
                            foreach (var prefix in reader.Value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)) found.Use(prefix, "", inName: false);
                        }

                        foreach (Match match in InValue.Matches(reader.Value)) found.Use(match.Groups["prefix"].Value, match.Groups["type"].Value, inName: false);
                    }
                }

                return found;
            }
            catch (XmlException)
            {
                return null;
            }

            void Note(string name, bool isElement)
            {
                int colon = name.IndexOf(':');
                if (colon < 0 && !isElement) return; // an attribute without a prefix is one of its element
                found.Use(colon < 0 ? "" : name.Substring(0, colon), name.Substring(colon + 1).Split('.')[0], inName: true);
            }
        }
    }
}
