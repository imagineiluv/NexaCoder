using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Build
{
    /// <summary>What the build tools need to know about one MSBuild project file.</summary>
    public sealed class ProjectFile
    {
        static readonly string[] TestFrameworkNames =
        {
            "Microsoft.NET.Test.Sdk", "Microsoft.VisualStudio.QualityTools.UnitTestFramework",
            "Microsoft.VisualStudio.TestPlatform.TestFramework", "MSTest.TestFramework", "MSTest",
            "nunit.framework", "NUnit", "xunit", "xunit.core", "xunit.assert",
        };

        ProjectFile(string path) => FullPath = path;

        public string FullPath { get; }

        /// <summary>A project that starts with &lt;Project Sdk="..."&gt; (built by dotnet or MSBuild 15+).</summary>
        public bool IsSdkStyle { get; private set; }

        public bool IsTestProject { get; private set; }
        public string AssemblyName { get; private set; } = "";
        public string? TargetFramework { get; private set; }
        public IReadOnlyList<string> TargetFrameworks { get; private set; } = Array.Empty<string>();

        XDocument? _document;

        public static ProjectFile Inspect(string fullPath)
        {
            var project = new ProjectFile(fullPath) { AssemblyName = Path.GetFileNameWithoutExtension(fullPath) };
            XDocument doc;
            try
            {
                doc = XDocument.Load(fullPath);
            }
            catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException)
            {
                return project;
            }

            project._document = doc;
            var root = doc.Root;
            if (root is null) return project;

            string? Prop(string name) => root.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

            project.IsSdkStyle = root.Attribute("Sdk") is not null
                || root.Elements().Any(e => e.Name.LocalName == "Sdk")
                || root.Elements().Any(e => e.Name.LocalName == "Import" && e.Attribute("Sdk") is not null);

            if (Prop("AssemblyName") is { Length: > 0 } name && name.IndexOf("$(", StringComparison.Ordinal) < 0) project.AssemblyName = name;
            project.TargetFrameworks = (Prop("TargetFramework") ?? Prop("TargetFrameworks") ?? "").Split(';')
                .Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            project.TargetFramework = project.TargetFrameworks.FirstOrDefault();

            var references = root.Descendants()
                .Where(e => e.Name.LocalName is "PackageReference" or "Reference")
                .Select(e => ((string?)e.Attribute("Include") ?? "").Split(',')[0].Trim());
            var sdk = (string?)root.Attribute("Sdk") ?? "";
            project.IsTestProject =
                string.Equals(Prop("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase)
                || sdk.IndexOf("MSTest.Sdk", StringComparison.OrdinalIgnoreCase) >= 0
                || (Prop("ProjectTypeGuids") ?? "").IndexOf("3AC096D0-A1C2-E12C-1390-A8335801FDAB", StringComparison.OrdinalIgnoreCase) >= 0
                || references.Any(r => TestFrameworkNames.Contains(r, StringComparer.OrdinalIgnoreCase))
                || PackagesConfigHasTestFramework(Path.GetDirectoryName(fullPath)!);
            return project;
        }

        /// <summary>Conservative static inclusion proof for ordinary project layouts. Complex MSBuild
        /// inclusion rules require a separate evaluated compile manifest, not a guessed receipt.</summary>
        internal bool ProvesCompileInput(string source, string root)
        {
            if (!PathUtil.IsUnder(root, FullPath) || !PathUtil.IsUnder(root, source) || _document?.Root is not { } project) return false;
            string dir = Path.GetDirectoryName(FullPath)!;
            if (!PathUtil.IsUnder(dir, source)) return false;
            // Imported repository-level build rules may override default inclusion.
            for (var at = dir; PathUtil.IsUnder(root, at); at = Path.GetDirectoryName(at)!)
            {
                if (File.Exists(Path.Combine(at, "Directory.Build.props")) || File.Exists(Path.Combine(at, "Directory.Build.targets"))) return false;
                if (PathUtil.Comparer.Equals(at, root)) break;
            }
            if (project.Descendants().Any(e => e.Name.LocalName is "Import" or "Target" or "DefaultItemExcludes" or "DefaultExcludesInProjectFolder" or "EnableDefaultItems" or "EnableDefaultCompileItems")) return false;
            var compile = project.Descendants().Where(e => e.Name.LocalName == "Compile").ToList();
            if (compile.Any(e => e.Attribute("Remove") is not null || e.Attribute("Update") is not null || e.Attribute("Exclude") is not null ||
                e.Attribute("Condition") is not null || e.Ancestors().Any(a => a.Attribute("Condition") is not null))) return false;
            if (IsSdkStyle)
                return compile.Count == 0 && !PathUtil.Relative(dir, source).Split('/').Any(p => p is "bin" or "obj" || p.StartsWith(".", StringComparison.Ordinal));
            // Classic projects: require one literal static Compile Include for this exact path.
            return compile.Count(e => e.Attribute("Include") is { } include &&
                !include.Value.Contains("*") && !include.Value.Contains("$") &&
                PathUtil.Comparer.Equals(PathUtil.Normalize(Path.Combine(dir, include.Value.Replace('\\', Path.DirectorySeparatorChar))), source)) == 1;
        }

        /// <summary>
        /// Best guess at the built assembly for vstest.console: OutputPath for the configuration (old-style projects),
        /// or bin\&lt;configuration&gt;\&lt;target framework&gt;\ (SDK-style projects).
        /// </summary>
        public string OutputAssembly(string configuration) => OutputAssembly(configuration, TargetFramework);

        public IEnumerable<string> OutputAssemblies(string configuration) => TargetFrameworks.Count == 0
            ? new[] { OutputAssembly(configuration) }
            : TargetFrameworks.Select(tfm => OutputAssembly(configuration, tfm));

        string OutputAssembly(string configuration, string? framework)
        {
            var dir = Path.GetDirectoryName(FullPath)!;
            string? outputPath = null;
            var root = _document?.Root;
            if (root is not null)
            {
                foreach (var group in root.Elements().Where(e => e.Name.LocalName == "PropertyGroup"))
                {
                    var condition = (string?)group.Attribute("Condition") ?? "";
                    var value = group.Elements().FirstOrDefault(e => e.Name.LocalName == "OutputPath")?.Value.Trim();
                    if (value is null || value.Length == 0 || value.IndexOf("$(", StringComparison.Ordinal) >= 0) continue;
                    if (condition.Length == 0)
                    {
                        outputPath ??= value;
                    }
                    else if (condition.IndexOf("'" + configuration + "|", StringComparison.OrdinalIgnoreCase) >= 0
                             || condition.IndexOf("'" + configuration + "'", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        outputPath = value;
                        break;
                    }
                }
            }

            var output = Path.Combine(dir, outputPath ?? Path.Combine("bin", configuration));
            if (IsSdkStyle && framework is not null) output = Path.Combine(output, framework);
            return Path.GetFullPath(Path.Combine(output, AssemblyName + ".dll"));
        }

        static bool PackagesConfigHasTestFramework(string directory)
        {
            var path = Path.Combine(directory, "packages.config");
            if (!File.Exists(path)) return false;
            try
            {
                var ids = XDocument.Load(path).Descendants("package").Select(p => (string?)p.Attribute("id") ?? "");
                return ids.Any(id => TestFrameworkNames.Contains(id, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is IOException or XmlException)
            {
                return false;
            }
        }
    }

    /// <summary>The solution or project the build and test tools work on.</summary>
    public sealed class BuildTarget
    {
        public static readonly string[] ProjectExtensions = { ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".sqlproj", ".wapproj" };
        public static readonly string[] SolutionExtensions = { ".sln", ".slnx" };

        static readonly Regex SolutionProjectLine = new(
            "^Project\\(\"\\{(?<type>[^}]+)\\}\"\\)\\s*=\\s*\"[^\"]*\"\\s*,\\s*\"(?<path>[^\"]+)\"",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        const string SolutionFolderType = "2150E333-8FDC-42A3-9474-1A3956D46DE8";

        BuildTarget(string fullPath, IReadOnlyList<ProjectFile> projects)
        {
            FullPath = fullPath;
            Projects = projects;
        }

        public string FullPath { get; }
        public bool IsSolution => IsSolutionFile(FullPath);
        public IReadOnlyList<ProjectFile> Projects { get; }
        public bool AllSdkStyle => Projects.Count > 0 && Projects.All(p => p.IsSdkStyle);
        public IEnumerable<ProjectFile> TestProjects => Projects.Where(p => p.IsTestProject);

        public static bool IsSolutionFile(string path) => SolutionExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        public static bool IsProjectFile(string path) => ProjectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        public static BuildTarget Load(string fullPath)
        {
            var paths = IsSolutionFile(fullPath) ? SolutionProjects(fullPath) : new List<string> { fullPath };
            return new BuildTarget(fullPath, paths.Select(ProjectFile.Inspect).ToList());
        }

        /// <summary>Project files listed in a .sln or .slnx (solution folders and missing files are skipped).</summary>
        public static List<string> SolutionProjects(string solutionPath)
        {
            var dir = Path.GetDirectoryName(solutionPath)!;
            var relative = new List<string>();
            try
            {
                if (Path.GetExtension(solutionPath).Equals(".slnx", StringComparison.OrdinalIgnoreCase))
                {
                    relative.AddRange(XDocument.Load(solutionPath).Descendants()
                        .Where(e => e.Name.LocalName == "Project")
                        .Select(e => (string?)e.Attribute("Path") ?? ""));
                }
                else
                {
                    foreach (var line in File.ReadAllLines(solutionPath))
                    {
                        var m = SolutionProjectLine.Match(line);
                        if (m.Success && !m.Groups["type"].Value.Equals(SolutionFolderType, StringComparison.OrdinalIgnoreCase))
                        {
                            relative.Add(m.Groups["path"].Value);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException)
            {
                return new List<string>();
            }

            var result = new List<string>();
            foreach (var r in relative)
            {
                if (!IsProjectFile(r)) continue;
                string full;
                try
                {
                    full = Path.GetFullPath(Path.Combine(dir, r.Replace('\\', Path.DirectorySeparatorChar)));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (File.Exists(full)) result.Add(full);
            }

            return result;
        }

        /// <summary>
        /// Finds what to build: the requested path, else build.target, else the only solution (in the root, then
        /// anywhere), else the only project. Returns null with a problem message when it cannot decide.
        /// </summary>
        public static string? Find(string root, string? requested, string? configured, FileWalker walker, out string? problem)
        {
            problem = null;
            foreach (var (value, source) in new[] { (requested, "project"), (configured, "build.target") })
            {
                if (value is null || value.Trim().Length == 0) continue;
                var full = Path.GetFullPath(Path.Combine(root, value.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar)));
                if (Directory.Exists(full))
                {
                    var inside = Candidates(full, SolutionExtensions);
                    if (inside.Count == 0) inside = Candidates(full, ProjectExtensions);
                    if (inside.Count == 1) return inside[0];
                    problem = inside.Count == 0
                        ? $"{source} '{value}' is a folder without a solution or project file."
                        : $"{source} '{value}' is a folder with several solutions or projects: {Names(inside)}. Name one of them.";
                    return null;
                }

                if (File.Exists(full) && (IsSolutionFile(full) || IsProjectFile(full))) return full;
                problem = $"{source} '{value}' is not an existing .sln, .slnx or project file.";
                return null;
            }

            var solutions = Candidates(root, SolutionExtensions);
            if (solutions.Count == 1) return solutions[0];
            if (solutions.Count > 1)
            {
                var named = solutions.Where(s => Path.GetFileNameWithoutExtension(s).Equals(Path.GetFileName(root), StringComparison.OrdinalIgnoreCase)).ToList();
                if (named.Count == 1) return named[0];
                problem = $"Several solutions in the repository root: {Names(solutions)}. Pass project, or set build.target in nexacoder.json.";
                return null;
            }

            var projects = Candidates(root, ProjectExtensions);
            if (projects.Count == 1) return projects[0];
            if (projects.Count > 1)
            {
                problem = $"Several projects and no solution in the repository root: {Names(projects)}. Pass project, or set build.target in nexacoder.json.";
                return null;
            }

            var nestedSolutions = new List<string>();
            var nestedProjects = new List<string>();
            int scanned = 0;
            foreach (var file in walker.EnumerateFiles(root))
            {
                if (++scanned > 20000) break;
                if (IsSolutionFile(file)) nestedSolutions.Add(file);
                else if (IsProjectFile(file)) nestedProjects.Add(file);
            }

            if (nestedSolutions.Count == 1) return nestedSolutions[0];
            if (nestedSolutions.Count == 0 && nestedProjects.Count == 1) return nestedProjects[0];
            if (nestedSolutions.Count + nestedProjects.Count == 0)
            {
                problem = "No solution or project file in the repository, so there is nothing to build.";
                return null;
            }

            var found = nestedSolutions.Count > 0 ? nestedSolutions : nestedProjects;
            problem = $"Found {found.Count} {(nestedSolutions.Count > 0 ? "solutions" : "projects")} ({Names(found.Take(5).Select(f => PathUtil.Relative(root, f)))}" +
                      $"{(found.Count > 5 ? ", ..." : "")}). Pass project, or set build.target in nexacoder.json.";
            return null;
        }

        static List<string> Candidates(string dir, string[] extensions)
        {
            try
            {
                return Directory.GetFiles(dir)
                    .Where(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        static string Names(IEnumerable<string> paths) => string.Join(", ", paths.Select(Path.GetFileName));
    }

    /// <summary>Finds dotnet (with an SDK), MSBuild.exe and vstest.console.exe. Results are cached for the process.</summary>
    public static class Toolchain
    {
        static readonly SemaphoreSlim Gate = new(1, 1);
        static string? _dotnet;
        static bool _dotnetSearched;
        static List<string>? _vsInstallations;

        /// <summary>dotnet.exe when at least one .NET SDK is installed (a runtime alone cannot build).</summary>
        public static async Task<string?> FindDotnetSdkAsync(CancellationToken cancellationToken)
        {
            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_dotnetSearched) return _dotnet;
                var candidates = new List<string>();
                if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot) candidates.Add(Path.Combine(dotnetRoot, ExeName("dotnet")));
                if (FindOnPath(ExeName("dotnet")) is { } onPath) candidates.Add(onPath);
                candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", ExeName("dotnet")));

                foreach (var candidate in candidates.Distinct(PathUtil.Comparer).Where(File.Exists))
                {
                    try
                    {
                        var result = await ProcessRunner.RunAsync(candidate, "--list-sdks", Path.GetTempPath(), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                        if (result.ExitCode == 0 && result.Lines.Any(l => Regex.IsMatch(l, @"^\s*\d+\.\d+\.\d+")))
                        {
                            _dotnet = candidate;
                            break;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Not runnable; try the next one.
                    }
                }

                _dotnetSearched = true;
                return _dotnet;
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>MSBuild.exe from build.msbuildPath, vswhere, the usual Visual Studio folders, or PATH.</summary>
        public static async Task<string?> FindMsBuildAsync(string? configured, CancellationToken cancellationToken)
        {
            if (configured is { Length: > 0 }) return File.Exists(configured) ? Path.GetFullPath(configured) : null;
            foreach (var install in await VisualStudioInstallationsAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var relative in new[] { @"MSBuild\Current\Bin\MSBuild.exe", @"MSBuild\15.0\Bin\MSBuild.exe" })
                {
                    var path = Path.Combine(install, relative);
                    if (File.Exists(path)) return path;
                }
            }

            return FindOnPath("MSBuild.exe");
        }

        /// <summary>vstest.console.exe from build.vsTestPath or a Visual Studio installation.</summary>
        public static async Task<string?> FindVsTestAsync(string? configured, CancellationToken cancellationToken)
        {
            if (configured is { Length: > 0 }) return File.Exists(configured) ? Path.GetFullPath(configured) : null;
            foreach (var install in await VisualStudioInstallationsAsync(cancellationToken).ConfigureAwait(false))
            {
                foreach (var relative in new[]
                         {
                             @"Common7\IDE\Extensions\TestPlatform\vstest.console.exe",
                             @"Common7\IDE\CommonExtensions\Microsoft\TestWindow\vstest.console.exe",
                         })
                {
                    var path = Path.Combine(install, relative);
                    if (File.Exists(path)) return path;
                }
            }

            return FindOnPath("vstest.console.exe");
        }

        /// <summary>Visual Studio and Build Tools installation folders, newest first.</summary>
        static async Task<List<string>> VisualStudioInstallationsAsync(CancellationToken cancellationToken)
        {
            await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_vsInstallations is not null) return _vsInstallations;
                var found = new List<string>();
                if (!Compat.IsWindows)
                {
                    _vsInstallations = found;
                    return found;
                }

                var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                var vswhere = Path.Combine(programFilesX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
                if (File.Exists(vswhere))
                {
                    try
                    {
                        var result = await ProcessRunner.RunAsync(
                            vswhere, "-all -prerelease -products * -sort -property installationPath",
                            Path.GetTempPath(), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                        if (result.ExitCode != 0)
                        {
                            // vswhere older than 2.7 has no -sort.
                            result = await ProcessRunner.RunAsync(
                                vswhere, "-all -prerelease -products * -property installationPath",
                                Path.GetTempPath(), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                        }

                        found.AddRange(result.Lines.Select(l => l.Trim()).Where(l => l.Length > 0 && Directory.Exists(l)));
                    }
                    catch (InvalidOperationException)
                    {
                        // vswhere could not start; fall back to the usual folders.
                    }
                }

                var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                foreach (var version in new[] { "2022", "2019", "2017" })
                {
                    foreach (var edition in new[] { "Enterprise", "Professional", "Community", "BuildTools", "Preview" })
                    {
                        foreach (var baseDir in new[] { programFiles, programFilesX86 }.Distinct(PathUtil.Comparer))
                        {
                            var dir = Path.Combine(baseDir, "Microsoft Visual Studio", version, edition);
                            if (Directory.Exists(dir) && !found.Contains(dir, PathUtil.Comparer)) found.Add(dir);
                        }
                    }
                }

                _vsInstallations = found;
                return found;
            }
            finally
            {
                Gate.Release();
            }
        }

        static string ExeName(string name) => Compat.IsWindows ? name + ".exe" : name;

        public static string? FindOnPath(string fileName)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(Path.PathSeparator))
            {
                var trimmed = dir.Trim().Trim('"');
                if (trimmed.Length == 0) continue;
                try
                {
                    var candidate = Path.Combine(trimmed, fileName);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // Ignore malformed PATH entries.
                }
            }

            return null;
        }
    }
}
