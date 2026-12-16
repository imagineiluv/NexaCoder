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
    /// frameworks and references, build conventions, and AGENTS.md / CLAUDE.md instructions.
    /// </summary>
    public static class ProjectScanner
    {
        static readonly string[] ProjectExtensions = new string[] { ".csproj", ".fsproj", ".vbproj" };
        static readonly string[] InstructionFiles = new string[] { "AGENTS.md", "CLAUDE.md" };

        public static string BuildContext(string root, FileWalker walker, int maxMapChars = 3000, int maxInstructionChars = 6000)
        {
            var sb = new StringBuilder();
            var map = BuildRepoMap(root, walker, maxMapChars);
            if (map.Length > 0) sb.Append("# Project\n").Append(map);

            foreach (var name in InstructionFiles)
            {
                var path = Path.Combine(root, name);
                if (!File.Exists(path)) continue;
                var text = TextFile.Read(path).Text.Trim();
                if (text.Length == 0) continue;
                if (text.Length > maxInstructionChars) text = text.Substring(0, maxInstructionChars) + "\n...[truncated]";
                sb.Append("\n# Project instructions (").Append(name).Append(")\n").Append(text).Append('\n');
            }

            return sb.ToString();
        }

        public static string BuildRepoMap(string root, FileWalker walker, int maxChars)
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
                projects.Add(DescribeProject(root, file));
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

            if (sb.Length > maxChars)
            {
                var text = sb.ToString(0, maxChars);
                return text.Substring(0, text.LastIndexOf('\n')) + $"\n- ... ({projects.Count} projects in total)\n";
            }

            return sb.ToString();
        }

        static string DescribeProject(string root, string file)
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
                if (refs.Count > 0) parts.Add("refs: " + string.Join(", ", refs));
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
