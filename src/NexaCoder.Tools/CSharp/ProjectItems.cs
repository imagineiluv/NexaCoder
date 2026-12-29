using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NexaCoder.Core;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A classic project file lists every source file, and every XAML and resource file. One that is not listed is not compiled,
    /// and nothing says so: the build passes, and the tests in it never run. Visual Studio adds a new file by itself; this does
    /// it for files made elsewhere.
    /// </summary>
    public static class ProjectItems
    {
        /// <summary>
        /// The classic project files next to <paramref name="file"/>, or in the nearest folder above it, when none of them has it.
        /// Empty when one does, when there is none, when it is SDK-style, which takes the files in its folder by itself, or when
        /// a file of this kind needs no item.
        /// </summary>
        public static IReadOnlyList<string> Missing(string root, string file)
        {
            try
            {
                if (!Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) return Array.Empty<string>();
                var projects = Nearest(root, file);
                var read = projects.Select(p => ProjectReader.Read(p, root)).ToList();
                if (read.Any(p => p.SdkStyle || p.SourceFiles.Contains(PathUtil.Normalize(file), PathUtil.Comparer))) return Array.Empty<string>();
                if (SyntaxChecker.IsCSharp(file)) return projects;
                var roots = projects.Select(p => (Project: p, Root: XDocument.Load(p).Root!)).ToList();
                return roots.Any(p => Lists(p.Root, p.Project, file)) ? Array.Empty<string>() : roots.Where(p => Kind(p.Root, file) is not null).Select(p => p.Project).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
            {
                return Array.Empty<string>();
            }
        }

        // An item for one file, in one line or with something inside, together with its line.
        static readonly Regex ItemLines = new(@"^[ \t]*<(?<kind>Compile|Page|Resource|EmbeddedResource|Content|None)\s+Include\s*=\s*""(?<file>[^""*?$%@;<>|]+)""[^<>]*(?:/>|(?<!/)>.*?</\k<kind>\s*>)[ \t]*(?:\r?\n|$)",
            RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.Singleline);

        /// <summary>
        /// A changed project file without the new items for files that are not there, and their names. An 8B model that listed the files of a project from memory added
        /// OrderLine.cs and two more; the build said that it cannot find them, and the model took that for a problem of the build and gave its answer.
        /// </summary>
        public static (string Text, IReadOnlyList<string> Files) WithoutMissing(string before, string text, string project)
        {
            var folder = Path.GetDirectoryName(PathUtil.Normalize(project))!;
            var had = new HashSet<string>(ItemLines.Matches(before).Cast<Match>().Select(Of), StringComparer.OrdinalIgnoreCase);
            var gone = new List<string>();
            var kept = ItemLines.Replace(text, m =>
            {
                var file = Of(m);
                if (had.Contains(file) || File.Exists(Path.Combine(folder, file))) return m.Value;
                gone.Add(file);
                return "";
            });
            return (kept, gone);

            static string Of(Match m) => m.Groups["file"].Value.Trim().Replace('/', '\\');
        }

        static readonly string[] Extensions = { ".cs", ".xaml", ".resx" };

        /// <summary>What a file is in a project: Compile, Page (XAML in a WPF project) or EmbeddedResource; null when it needs no item.</summary>
        static string? Kind(XElement project, string file)
        {
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension == ".cs") return "Compile";
            if (extension == ".resx") return "EmbeddedResource";
            if (extension != ".xaml") return null;
            return project.Descendants().Any(e => e.Name.LocalName == "Page" ||
                e.Name.LocalName == "Reference" && e.Attribute("Include")?.Value.StartsWith("PresentationFramework", StringComparison.OrdinalIgnoreCase) == true) ? "Page" : null;
        }

        /// <summary>Whether the project has the file under any kind of item, or takes files of its kind with a wildcard.</summary>
        static bool Lists(XElement root, string project, string file)
        {
            var include = Include(project, file);
            var extension = Path.GetExtension(file);
            return root.Descendants().Select(e => e.Attribute("Include")?.Value.Replace('/', '\\')).Any(i => i is not null &&
                (string.Equals(i, include, StringComparison.OrdinalIgnoreCase) || i.IndexOf('*') >= 0 && i.EndsWith(extension, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>The item for the file in one line, to show it.</summary>
        public static string Item(string project, string file)
        {
            var kind = Kind(XDocument.Load(project).Root!, file) ?? "None";
            var include = $"<{kind} Include=\"{Include(project, file)}\"";
            var inside = Inside(kind, file);
            return inside.Count == 0 ? include + " />" : $"{include}>{string.Concat(inside)}</{kind}>";
        }

        /// <summary>What Visual Studio writes into the item.</summary>
        static IReadOnlyList<string> Inside(string kind, string file) =>
            kind == "Page" ? new[] { "<Generator>MSBuild:Compile</Generator>", "<SubType>Designer</SubType>" }
            : Owner(file) is { } owner ? new[] { $"<DependentUpon>{owner}</DependentUpon>" } : Array.Empty<string>();

        /// <summary>The project files in the folder of <paramref name="file"/>, or in the first one above it that has any.</summary>
        public static IReadOnlyList<string> Nearest(string root, string file)
        {
            root = PathUtil.Normalize(root);
            for (var dir = Path.GetDirectoryName(PathUtil.Normalize(file)); dir is not null && PathUtil.IsUnder(root, dir); dir = Path.GetDirectoryName(dir))
            {
                var projects = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.csproj").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();
                if (projects.Count > 0) return projects;
            }

            return Array.Empty<string>();
        }

        /// <summary>The path of <paramref name="file"/> as the project file writes it.</summary>
        public static string Include(string project, string file) => Compat.GetRelativePath(Path.GetDirectoryName(project)!, file).Replace('/', '\\');

        /// <summary>
        /// The text of a classic project file ("\n" line endings) with an item for <paramref name="file"/> at its place among the
        /// others, or null when it has one, or when the text is not a project file that this can change.
        /// </summary>
        public static string? WithItem(string text, string project, string file)
        {
            var include = Include(project, file);
            if (include.IndexOfAny(new[] { '%', '*', '?', '@', '$', ';', '\'', '&', '<', '>', '"' }) >= 0) return null; // they mean something there
            XElement root;
            try
            {
                root = XDocument.Parse(text, LoadOptions.SetLineInfo).Root!;
            }
            catch (XmlException)
            {
                return null;
            }

            if (Kind(root, file) is not { } kind) return null;
            if (kind != "Compile" && Lists(root, project, file)) return null;
            var items = root.Descendants().Where(e => e.Name.LocalName == kind && e.Attribute("Include") is not null).ToList();
            string Of(XElement item) => item.Attribute("Include")!.Value.Replace('/', '\\');
            if (items.Any(i => string.Equals(Of(i), include, StringComparison.OrdinalIgnoreCase))) return null;

            // Not among items for one configuration only, or links to files of another project.
            var group = items.Where(i => i.Attribute("Condition") is null && i.Parent!.Attribute("Condition") is null && !Of(i).StartsWith("..", StringComparison.Ordinal))
                .GroupBy(i => i.Parent).OrderByDescending(g => g.Count()).FirstOrDefault()?.ToList();
            if (group is null)
            {
                // Behind the other items, or at the end.
                const string groupEnd = "  </ItemGroup>\n";
                int close = kind == "Compile" ? -1 : text.LastIndexOf(groupEnd, StringComparison.Ordinal);
                close = close < 0 ? text.LastIndexOf("</Project>", StringComparison.Ordinal) : close + groupEnd.Length;
                return close < 0 ? null : text.Insert(close, $"  <ItemGroup>\n{Element("    ")}\n  </ItemGroup>\n");
            }

            bool sorted = group.Zip(group.Skip(1), (a, b) => Compare(Of(a), Of(b)) <= 0).All(x => x);
            var next = sorted ? group.FirstOrDefault(i => Compare(Of(i), include) > 0) : null;
            int at = Start(next ?? group[group.Count - 1]);
            int line = at == 0 ? 0 : text.LastIndexOf('\n', at - 1) + 1;
            var indent = text.Substring(line, at - line);
            if (indent.Trim().Length > 0) (line, indent) = (at, "    ");
            if (next is not null) return text.Insert(line, Element(indent) + "\n");

            var last = group[group.Count - 1];
            var closing = $"</{kind}>";
            int end = last.IsEmpty ? text.IndexOf("/>", at, StringComparison.Ordinal) + 2 : text.IndexOf(closing, at, StringComparison.Ordinal) + closing.Length;
            return end < at ? null : text.Insert(end, "\n" + Element(indent));

            static int Compare(string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase);

            string Element(string space)
            {
                var inside = Inside(kind, file);
                return inside.Count == 0 ? $"{space}<{kind} Include=\"{include}\" />"
                    : $"{space}<{kind} Include=\"{include}\">\n{string.Concat(inside.Select(i => $"{space}  {i}\n"))}{space}</{kind}>";
            }

            int Start(XElement element)
            {
                var info = (IXmlLineInfo)element;
                int position = 0;
                for (int i = 1; i < info.LineNumber; i++) position = text.IndexOf('\n', position) + 1;
                return position + info.LinePosition - 2; // it points behind the "<"
            }
        }

        /// <summary>The file that Visual Studio shows this one under: Main.xaml for Main.xaml.cs, Form1.cs for Form1.Designer.cs and Form1.resx.</summary>
        static string? Owner(string file)
        {
            var name = Path.GetFileName(file);
            var owner = name.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".cs".Length)
                : name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".Designer.cs".Length) + ".cs"
                : name.EndsWith(".resx", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".resx".Length) + ".cs" : null;
            return owner is not null && File.Exists(Path.Combine(Path.GetDirectoryName(file)!, owner)) ? owner : null;
        }
    }
}
