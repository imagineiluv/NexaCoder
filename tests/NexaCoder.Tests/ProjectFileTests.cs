using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NexaCoder.Core.Files;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>
    /// The projects stay classic (non-SDK), so Visual Studio 2019 loads them with no .NET SDK installed.
    /// A classic project compiles only the files it lists: a .cs file added outside Visual Studio would be left out silently.
    /// </summary>
    public class ProjectFileTests
    {
        static readonly XNamespace Ms = "http://schemas.microsoft.com/developer/msbuild/2003";

        public static IEnumerable<object[]> Projects() =>
            SolutionProjects().Select(p => new object[] { p });

        static IEnumerable<string> SolutionProjects() =>
            File.ReadAllLines(Path.Combine(EvalTaskTests.RepoRoot(), "NexaCoder.sln"))
                .Where(l => l.StartsWith("Project(", StringComparison.Ordinal))
                .Select(l => l.Split(',')[1].Trim().Trim('"'))
                .Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.Ordinal);

        static bool IsBuildOutput(string projectDir, string file)
        {
            var relative = PathUtil.Relative(projectDir, file);
            return relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) || relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Solution_file_is_well_formed()
        {
            // An earlier edit had replaced the closing EndGlobal; Visual Studio reads such a file differently from MSBuild.
            var lines = File.ReadAllLines(Path.Combine(EvalTaskTests.RepoRoot(), "NexaCoder.sln"))
                .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            Assert.Equal(1, lines.Count(l => l == "Global"));
            Assert.Equal("EndGlobal", lines.Last());
            Assert.Equal(lines.Count(l => l.StartsWith("Project(", StringComparison.Ordinal)), lines.Count(l => l == "EndProject"));
            Assert.True(lines.FindLastIndex(l => l == "EndProject") < lines.IndexOf("Global"), "Every Project block must close before Global.");
        }

        [Fact]
        public void Solution_contains_every_project()
        {
            var root = EvalTaskTests.RepoRoot();
            var onDisk = new[] { "src", "tests" }
                .SelectMany(d => Directory.GetFiles(Path.Combine(root, d), "*.csproj", SearchOption.AllDirectories))
                .Select(f => PathUtil.Relative(root, f))
                .OrderBy(p => p, StringComparer.Ordinal);
            Assert.Equal(onDisk, SolutionProjects().Select(p => p.Replace('\\', '/')));
        }

        [Theory]
        [MemberData(nameof(Projects))]
        public void Project_is_classic_and_targets_net48(string project)
        {
            var root = XDocument.Load(Path.Combine(EvalTaskTests.RepoRoot(), project)).Root!;
            Assert.Null(root.Attribute("Sdk"));
            Assert.Equal(Ms, root.Name.Namespace);
            Assert.DoesNotContain(root.Descendants(), e => e.Name.LocalName == "Sdk" || e.Attribute("Sdk") is not null);
            Assert.Equal("v4.8", (string?)root.Descendants(Ms + "TargetFrameworkVersion").Single());
            Assert.Contains(root.Elements(Ms + "Import"), i => ((string?)i.Attribute("Project") ?? "").EndsWith(@"\Microsoft.CSharp.targets", StringComparison.Ordinal));
        }

        [Theory]
        [MemberData(nameof(Projects))]
        public void Project_compiles_every_source_file_in_its_folder(string project)
        {
            var repo = EvalTaskTests.RepoRoot();
            var path = Path.Combine(repo, project);
            var dir = Path.GetDirectoryName(path)!;
            var listed = XDocument.Load(path).Descendants(Ms + "Compile")
                .Select(c => Path.GetFullPath(Path.Combine(dir, (string)c.Attribute("Include")!)))
                .ToList();
            var expected = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !IsBuildOutput(dir, f))
                .Append(Path.Combine(repo, "src", "SharedAssemblyInfo.cs"))
                .ToList();

            var missing = expected.Except(listed, StringComparer.OrdinalIgnoreCase).Select(f => PathUtil.Relative(repo, f)).ToList();
            var gone = listed.Where(f => !File.Exists(f)).Select(f => PathUtil.Relative(repo, f)).ToList();
            var twice = listed.GroupBy(f => f, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => PathUtil.Relative(repo, g.Key)).ToList();
            Assert.True(missing.Count + gone.Count + twice.Count == 0,
                $"{project}: add <Compile Include=\"...\" /> for: {string.Join(", ", missing)}; " +
                $"remove the entries of missing files: {string.Join(", ", gone)}; listed twice: {string.Join(", ", twice)}");
        }

        [Fact]
        public void Library_dlls_match_the_hashes_in_their_readme()
        {
            var lib = Path.Combine(EvalTaskTests.RepoRoot(), "lib");
            var readme = File.ReadAllText(Path.Combine(lib, "README.md"));
            var dlls = Directory.GetFiles(lib, "*.dll", SearchOption.AllDirectories);
            Assert.NotEmpty(dlls);
            foreach (var dll in dlls)
            {
                using var sha = System.Security.Cryptography.SHA256.Create();
                using var stream = File.OpenRead(dll);
                var hash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                Assert.True(readme.Contains(hash), $"lib/README.md does not have the SHA-256 of {Path.GetFileName(dll)}: {hash}");
            }
        }

        [Fact]
        public void Every_app_color_has_a_theme_color_for_high_contrast()
        {
            // AppColors takes Palette.xaml away while Windows high contrast is on: a color without an alias would be gone then.
            var desktop = Path.Combine(EvalTaskTests.RepoRoot(), "src", "NexaCoder.Desktop");
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var colors = XDocument.Load(Path.Combine(desktop, "Palette.xaml")).Descendants()
                .Where(e => e.Name.LocalName == "SolidColorBrush")
                .Select(e => (string)e.Attribute(x + "Key")!)
                .Where(k => !k.StartsWith("{", StringComparison.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal).ToList();
            var aliases = XDocument.Load(Path.Combine(desktop, "Theme.xaml")).Descendants()
                .Where(e => e.Name.LocalName == "ThemeAlias")
                .Select(e => (string)e.Attribute("Key")!)
                .OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.NotEmpty(colors);
            Assert.Equal(colors, aliases);
        }

        [Fact]
        public void Screens_follow_the_theme_when_it_changes()
        {
            // {StaticResource XBrush} keeps the color it was made with: high contrast turned on later would not reach it.
            var desktop = Path.Combine(EvalTaskTests.RepoRoot(), "src", "NexaCoder.Desktop");
            var fixedColors = Directory.GetFiles(desktop, "*.xaml", SearchOption.AllDirectories)
                .Where(f => !IsBuildOutput(desktop, f))
                .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (File: PathUtil.Relative(desktop, f), Line: i + 1, Text: line)))
                .Where(l => System.Text.RegularExpressions.Regex.IsMatch(l.Text, @"\{StaticResource \w+Brush\}"))
                .Select(l => $"{l.File}:{l.Line}");
            Assert.Empty(fixedColors);
        }
    }
}
