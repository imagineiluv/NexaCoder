using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using NexaCoder.Core;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A classic project file lists every source file. One that is not listed is not compiled, and nothing says so: the build
    /// passes, and the tests in it never run. Visual Studio adds a new file by itself; this does it for files made elsewhere.
    /// </summary>
    public static class ProjectItems
    {
        /// <summary>
        /// The classic project files next to <paramref name="file"/>, or in the nearest folder above it, when none of them compiles it.
        /// Empty when one does, when there is none, or when it is SDK-style, which takes the files in its folder by itself.
        /// </summary>
        public static IReadOnlyList<string> Missing(string root, string file)
        {
            try
            {
                var projects = Nearest(root, file);
                var read = projects.Select(p => ProjectReader.Read(p, root)).ToList();
                bool settled = read.Any(p => p.SdkStyle || p.SourceFiles.Contains(PathUtil.Normalize(file), PathUtil.Comparer));
                return settled ? Array.Empty<string>() : projects;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
            {
                return Array.Empty<string>();
            }
        }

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
        public static string? WithCompile(string text, string project, string file)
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

            var items = root.Descendants().Where(e => e.Name.LocalName == "Compile" && e.Attribute("Include") is not null).ToList();
            string Of(XElement item) => item.Attribute("Include")!.Value.Replace('/', '\\');
            if (items.Any(i => string.Equals(Of(i), include, StringComparison.OrdinalIgnoreCase))) return null;

            // Not among items for one configuration only, or links to files of another project.
            var group = items.Where(i => i.Attribute("Condition") is null && i.Parent!.Attribute("Condition") is null && !Of(i).StartsWith("..", StringComparison.Ordinal))
                .GroupBy(i => i.Parent).OrderByDescending(g => g.Count()).FirstOrDefault()?.ToList();
            if (group is null)
            {
                int close = text.LastIndexOf("</Project>", StringComparison.Ordinal);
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
            const string closing = "</Compile>";
            int end = last.IsEmpty ? text.IndexOf("/>", at, StringComparison.Ordinal) + 2 : text.IndexOf(closing, at, StringComparison.Ordinal) + closing.Length;
            return end < at ? null : text.Insert(end, "\n" + Element(indent));

            static int Compare(string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase);

            string Element(string space)
            {
                var owner = Owner(file);
                return owner is null ? $"{space}<Compile Include=\"{include}\" />"
                    : $"{space}<Compile Include=\"{include}\">\n{space}  <DependentUpon>{owner}</DependentUpon>\n{space}</Compile>";
            }

            int Start(XElement element)
            {
                var info = (IXmlLineInfo)element;
                int position = 0;
                for (int i = 1; i < info.LineNumber; i++) position = text.IndexOf('\n', position) + 1;
                return position + info.LinePosition - 2; // it points behind the "<"
            }
        }

        /// <summary>The file that Visual Studio shows this one under: Main.xaml for Main.xaml.cs, Form1.cs for Form1.Designer.cs.</summary>
        static string? Owner(string file)
        {
            var name = Path.GetFileName(file);
            var owner = name.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".cs".Length)
                : name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - ".Designer.cs".Length) + ".cs" : null;
            return owner is not null && File.Exists(Path.Combine(Path.GetDirectoryName(file)!, owner)) ? owner : null;
        }
    }
}
