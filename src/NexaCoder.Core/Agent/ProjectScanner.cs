using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Builds the project section of the system prompt once per session: solutions, projects with target
    /// frameworks and references, and build conventions. <see cref="ProjectInstructions"/> adds AGENTS.md / CLAUDE.md.
    /// </summary>
    public static class ProjectScanner
    {
        static readonly string[] ProjectExtensions = new string[] { ".csproj", ".fsproj", ".vbproj" };

        /// <summary>The project map and the repository's instruction files, read once.</summary>
        public static string BuildContext(string root, FileWalker walker, int maxMapChars = 3000, int maxInstructionChars = 6000) =>
            BuildProjectMap(root, walker, maxMapChars) + new ProjectInstructions(root, userFile: null, maxInstructionChars).Text;

        /// <summary>"# Project" and the map, or "" for a folder with nothing to show.</summary>
        public static string BuildProjectMap(string root, FileWalker walker, int maxMapChars = 3000)
        {
            var map = BuildRepoMap(root, walker, maxMapChars);
            return map.Length > 0 ? "# Project\n" + map : "";
        }

        public static string BuildRepoMap(string root, FileWalker walker, int maxChars) => BuildRepoMap(root, walker, maxChars, references: true);

        // Every project without what it refers to, before leaving out projects.
        static string BuildRepoMap(string root, FileWalker walker, int maxChars, bool references)
        {
            var sb = new StringBuilder();

            var solutions = SafeFiles(root, "*.sln").Concat(SafeFiles(root, "*.slnx"))
                .Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (solutions.Count > 0) sb.Append("Solutions: ").Append(string.Join(", ", solutions)).Append('\n');

            var projects = new List<string>();
            int count = 0;
            foreach (var file in walker.EnumerateFiles(root))
            {
                if (!ProjectExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                if (++count > 200) break;
                projects.Add(DescribeProject(root, file, references));
            }

            if (projects.Count > 0)
            {
                sb.Append("Projects:\n");
                foreach (var p in projects) sb.Append("- ").Append(p).Append('\n');
            }

            var notes = new List<string>();
            var globalJson = Path.Combine(root, "global.json");
            if (File.Exists(globalJson))
            {
                var version = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(globalJson), "\"version\"\\s*:\\s*\"([^\"]+)\"");
                notes.Add(version.Success ? $"global.json pins .NET SDK {version.Groups[1].Value}" : "global.json present");
            }

            if (File.Exists(Path.Combine(root, "Directory.Packages.props")))
            {
                notes.Add("central package management: versions go in Directory.Packages.props, PackageReference has no Version");
            }

            if (File.Exists(Path.Combine(root, "Directory.Build.props"))) notes.Add("shared MSBuild settings in Directory.Build.props");
            if (File.Exists(Path.Combine(root, ".editorconfig"))) notes.Add("follow .editorconfig");
            if (File.Exists(Path.Combine(root, "package.json"))) notes.Add("package.json present (Node.js)");
            if (notes.Count > 0)
            {
                sb.Append("Conventions:\n");
                foreach (var n in notes) sb.Append("- ").Append(n).Append('\n');
            }

            if (sb.Length > maxChars && references) return BuildRepoMap(root, walker, maxChars, references: false);
            if (sb.Length > maxChars)
            {
                var text = sb.ToString(0, maxChars);
                return text.Substring(0, text.LastIndexOf('\n')) + $"\n- ... ({projects.Count} projects in total)\n";
            }

            return sb.ToString();
        }

        // A type declaration at the start of a line: attributes and modifiers, then the kind and the name.
        static readonly System.Text.RegularExpressions.Regex TypeDeclaration = new(
            @"^[ \t]*(?:\[[^\]\r\n]*\][ \t]*)*((?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|unsafe|new|ref)[ \t]+)*)(class|interface|struct|enum|record(?:[ \t]+(?:class|struct))?)[ \t]+([A-Za-z_][A-Za-z0-9_]*)",
            System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static readonly object TypeMapLock = new();
        static (string Root, int MaxChars, DateTime Made, string Map)? _typeMapCache;

        /// <summary>
        /// "# Types by folder": the C# types each folder declares, so a small model knows where to look before it searches.
        /// Generated code and private nested types are left out; big folders show their first types. Kept 10 minutes per repository.
        /// </summary>
        public static string BuildTypeMap(string root, FileWalker walker, int maxChars)
        {
            if (maxChars <= 0) return "";
            lock (TypeMapLock)
            {
                if (_typeMapCache is { } cached && cached.Root == root && cached.MaxChars == maxChars && DateTime.UtcNow - cached.Made < TimeSpan.FromMinutes(10)) return cached.Map;
            }

            var folders = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int files = 0;
            foreach (var file in walker.EnumerateFiles(root))
            {
                if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || IsGenerated(file)) continue;
                if (++files > 5000) break;
                string text;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 1024 * 1024) continue;
                    text = File.ReadAllText(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var folder = PathUtil.Relative(root, Path.GetDirectoryName(file) ?? root);
                if (folder.Length == 0 || folder == ".") folder = "(root)";
                foreach (System.Text.RegularExpressions.Match m in TypeDeclaration.Matches(text))
                {
                    var modifiers = m.Groups[1].Value;
                    if (modifiers.Contains("private") || modifiers.Contains("protected")) continue;
                    var kind = m.Groups[2].Value;
                    var name = m.Groups[3].Value;
                    var shown = kind.StartsWith("interface", StringComparison.Ordinal) || kind.StartsWith("class", StringComparison.Ordinal) ? name : $"{name} ({kind.Split(' ', '\t')[0]})";
                    if (!folders.TryGetValue(folder, out var types)) folders[folder] = types = new List<string>();
                    if (!types.Contains(shown)) types.Add(shown);
                }
            }

            var map = folders.Count == 0 ? "" : FitTypeMap(folders, maxChars);
            lock (TypeMapLock) _typeMapCache = (root, maxChars, DateTime.UtcNow, map);
            return map;
        }

        public static bool IsGenerated(string file)
        {
            var name = Path.GetFileName(file);
            var path = file.Replace('\\', '/');
            return name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
                   name.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) || name.Equals("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase) ||
                   path.IndexOf("/obj/", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("/bin/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Fewer types per folder until the map fits; then as many folders as fit.</summary>
        static string FitTypeMap(SortedDictionary<string, List<string>> folders, int maxChars)
        {
            const string Header = "# Types by folder\nC# types each folder declares (find_symbol and outline give details):\n";
            foreach (var perFolder in new[] { 16, 12, 8, 6, 4 })
            {
                var lines = folders.Select(f => Line(f.Key, f.Value, perFolder)).ToList();
                if (Header.Length + lines.Sum(l => l.Length + 1) <= maxChars) return Header + string.Join("\n", lines) + "\n";
            }

            // Too many folders: keep those with the most types, tests and samples last; the biggest come first.
            var chosen = new List<string>();
            int length = Header.Length + 80;
            foreach (var folder in folders.OrderByDescending(f => Weight(f.Key, f.Value.Count)).ThenBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
            {
                var line = Line(folder.Key, folder.Value, 4);
                if (length + line.Length + 1 > maxChars) continue;
                chosen.Add(folder.Key);
                length += line.Length + 1;
            }

            var sb = new StringBuilder(Header);
            foreach (var key in chosen) sb.Append(Line(key, folders[key], 4)).Append('\n');
            return sb.Append($"- ... {folders.Count - chosen.Count} more folders with fewer types, tests or samples (glob and find_symbol find them)\n").ToString();

            static double Weight(string folder, int types)
            {
                var segments = folder.ToLowerInvariant().Split('/');
                bool aside = segments.Any(s => s.Contains("test") || s is "evals" or "samples" or "sample" or "examples" or "example" or "demo" or "benchmarks");
                return aside ? types * 0.1 : types;
            }

            static string Line(string folder, List<string> types, int max) =>
                "- " + folder + ": " + string.Join(", ", types.Take(max)) + (types.Count > max ? $", +{types.Count - max} more" : "");
        }

        static string DescribeProject(string root, string file, bool references)
        {
            var relative = PathUtil.Relative(root, file);
            try
            {
                var doc = XDocument.Load(file);
                string? Prop(string name) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
                var tfm = Prop("TargetFramework") ?? Prop("TargetFrameworks");
                var outputType = Prop("OutputType");
                var sdk = doc.Root?.Attribute("Sdk")?.Value;
                var refs = doc.Descendants()
                    .Where(e => e.Name.LocalName == "ProjectReference")
                    .Select(e => Path.GetFileNameWithoutExtension((e.Attribute("Include")?.Value ?? "").Replace('\\', '/')))
                    .Where(n => n.Length > 0)
                    .ToList();
                int packages = doc.Descendants().Count(e => e.Name.LocalName == "PackageReference");

                var parts = new List<string> { relative };
                if (tfm is { Length: > 0 }) parts.Add(tfm);
                if (outputType is { Length: > 0 }) parts.Add(outputType);
                if (sdk is not null && sdk != "Microsoft.NET.Sdk") parts.Add(sdk);
                if (Prop("UseWPF") == "true") parts.Add("WPF");
                if (Prop("UseWindowsForms") == "true") parts.Add("WinForms");
                if (refs.Count > 0 && references) parts.Add("refs: " + string.Join(", ", refs));
                if (packages > 0) parts.Add($"{packages} packages");
                return string.Join("  ", parts);
            }
            catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
            {
                return relative;
            }
        }

        static IEnumerable<string> SafeFiles(string dir, string pattern)
        {
            try
            {
                return Directory.GetFiles(dir, pattern);
            }
            catch (IOException)
            {
                return Array.Empty<string>();
            }
        }
    }
}
