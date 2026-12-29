using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>What NexaCoder needs from a .csproj to compile it in memory: sources, references and symbols.</summary>
    public sealed class ProjectInfo
    {
        public string Path { get; init; } = "";

        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

        public string Directory => System.IO.Path.GetDirectoryName(Path) ?? "";

        public string AssemblyName { get; init; } = "";

        public bool SdkStyle { get; init; }

        /// <summary>Short form: net48, net8.0, netstandard2.0, or "" when unknown.</summary>
        public string TargetFramework { get; init; } = "";

        public IReadOnlyList<string> SourceFiles { get; init; } = Array.Empty<string>();

        /// <summary>Assembly files that exist.</summary>
        public IReadOnlyList<string> References { get; init; } = Array.Empty<string>();

        /// <summary>Full paths of referenced .csproj files.</summary>
        public IReadOnlyList<string> ProjectReferences { get; init; } = Array.Empty<string>();

        /// <summary>Assemblies that are referenced by their file (HintPath), also those that do not exist: "..\bin\Shop.Data.dll".</summary>
        public IReadOnlyList<string> AssemblyFiles { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string> PreprocessorSymbols { get; init; } = Array.Empty<string>();

        /// <summary>Lines of C# such as "global using global::System;" from implicit usings and Using items.</summary>
        public IReadOnlyList<string> GlobalUsings { get; init; } = Array.Empty<string>();

        public bool NullableEnabled { get; init; }

        /// <summary>The LangVersion property as written ("9.0", "latest"), or null for the target framework's default.</summary>
        public string? LangVersion { get; init; }

        /// <summary>Exe, WinExe or Library.</summary>
        public string OutputType { get; init; } = "Library";

        /// <summary>What could not be resolved, for the user and the model ("packages not restored", ...).</summary>
        public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();

        // ProjectReader evaluates a single target/configuration; semantic verification must not claim all targets.
        public bool MultipleTargets { get; init; }

        /// <summary>Files whose change means the project must be read again.</summary>
        public IReadOnlyList<string> InputFiles { get; init; } = Array.Empty<string>();

        public bool IsNetFramework => TargetFramework.StartsWith("net4", StringComparison.OrdinalIgnoreCase) || TargetFramework.Length == 0;

        /// <summary>The same project with other references.</summary>
        internal ProjectInfo With(IReadOnlyList<string> references, IReadOnlyList<string> projectReferences, IReadOnlyList<string> problems) => new()
        {
            Path = Path,
            AssemblyName = AssemblyName,
            SdkStyle = SdkStyle,
            TargetFramework = TargetFramework,
            SourceFiles = SourceFiles,
            References = references,
            ProjectReferences = projectReferences,
            AssemblyFiles = AssemblyFiles,
            PreprocessorSymbols = PreprocessorSymbols,
            GlobalUsings = GlobalUsings,
            NullableEnabled = NullableEnabled,
            LangVersion = LangVersion,
            OutputType = OutputType,
            Problems = problems,
            MultipleTargets = MultipleTargets,
            InputFiles = InputFiles,
        };
    }

    /// <summary>
    /// Reads SDK-style and classic .csproj files without MSBuild: properties (with simple conditions, Debug|AnyCPU),
    /// Compile items and the SDK's default globs, references (restore output, HintPath, framework assemblies) and
    /// project references. It covers what find_references needs; it is not a full MSBuild evaluation.
    /// </summary>
    public static class ProjectReader
    {
        static readonly string[] ImplicitUsingsCore = { "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks" };
        static readonly string[] ImplicitUsingsWeb = { "System.Net.Http.Json", "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Http", "Microsoft.AspNetCore.Routing", "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging" };
        static readonly string[] ImplicitUsingsWorker = { "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging" };

        /// <summary>Framework assemblies the .NET SDK references for .NET Framework targets.</summary>
        static readonly string[] SdkNetFrameworkReferences =
        {
            "mscorlib", "System", "System.Core", "System.Data", "System.Drawing", "System.IO.Compression.FileSystem",
            "System.Numerics", "System.Runtime.Serialization", "System.Xml", "System.Xml.Linq",
        };

        sealed class Evaluation
        {
            public readonly Dictionary<string, string> Properties = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<(string Kind, string Value, string Dir, XElement Element)> Items = new();
        }

        public static ProjectInfo Read(string projectPath, string? repositoryRoot = null)
        {
            projectPath = PathUtil.Normalize(projectPath);
            var dir = System.IO.Path.GetDirectoryName(projectPath)!;
            var problems = new List<string>();
            var inputs = new List<string> { projectPath };

            XElement root;
            try
            {
                root = XDocument.Load(projectPath).Root ?? throw new XmlException("empty document");
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return new ProjectInfo { Path = projectPath, AssemblyName = System.IO.Path.GetFileNameWithoutExtension(projectPath), Problems = new[] { "could not read the project file: " + ex.Message }, InputFiles = inputs };
            }

            var sdk = (string?)root.Attribute("Sdk") ?? root.Elements().Where(e => e.Name.LocalName == "Sdk").Select(e => (string?)e.Attribute("Name")).FirstOrDefault()
                ?? root.Elements().Where(e => e.Name.LocalName == "Import").Select(e => (string?)e.Attribute("Sdk")).FirstOrDefault(s => s is not null);
            bool sdkStyle = sdk is not null;

            // Directory.Build.props: imported by the SDK and by Microsoft.Common.props, so by most classic projects too.
            var documents = new List<(XElement Root, string File)>();
            var buildProps = FindUpwards(dir, "Directory.Build.props", repositoryRoot);
            if (buildProps is not null)
            {
                inputs.Add(buildProps);
                try
                {
                    if (XDocument.Load(buildProps).Root is { } propsRoot) documents.Add((propsRoot, buildProps));
                }
                catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
                {
                    problems.Add("could not read " + buildProps + ": " + ex.Message);
                }
            }

            // A shared project: its files belong to the projects that import it.
            foreach (var import in root.Elements().Where(e => e.Name.LocalName == "Import").Select(e => (string?)e.Attribute("Project")).Where(p => p is not null && p.EndsWith(".projitems", StringComparison.OrdinalIgnoreCase) && p.IndexOf('$') < 0))
            {
                var shared = PathUtil.Normalize(System.IO.Path.Combine(dir, NativeBuildPath(import!)));
                if (!File.Exists(shared)) continue;
                inputs.Add(shared);
                try
                {
                    if (XDocument.Load(shared).Root is { } sharedRoot) documents.Add((sharedRoot, shared));
                }
                catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
                {
                    problems.Add("could not read " + shared + ": " + ex.Message);
                }
            }

            documents.Add((root, projectPath));

            var name = System.IO.Path.GetFileNameWithoutExtension(projectPath);
            Evaluation Evaluate(string? targetFramework)
            {
                var e = new Evaluation();
                var p = e.Properties;
                p["Configuration"] = "Debug";
                p["Platform"] = "AnyCPU";
                p["MSBuildProjectDirectory"] = dir;
                p["MSBuildProjectName"] = name;
                p["MSBuildProjectFile"] = System.IO.Path.GetFileName(projectPath);
                p["MSBuildProjectFullPath"] = projectPath;
                p["ProjectDir"] = dir + "\\";
                p["SolutionDir"] = (repositoryRoot ?? dir).TrimEnd('\\', '/') + "\\";
                p["BaseIntermediateOutputPath"] = "obj\\";
                p["MSBuildProjectExtensionsPath"] = "obj\\";
                if (targetFramework is not null) p["TargetFramework"] = targetFramework;
                if (sdkStyle) p["DefineConstants"] = "DEBUG;TRACE";

                foreach (var (docRoot, file) in documents)
                {
                    var docDir = System.IO.Path.GetDirectoryName(file)!;
                    p["MSBuildThisFileDirectory"] = docDir + "\\";
                    foreach (var group in docRoot.Elements())
                    {
                        if (!Holds(group, p, docDir)) continue;
                        if (group.Name.LocalName == "PropertyGroup")
                        {
                            foreach (var prop in group.Elements())
                            {
                                if (!Holds(prop, p, docDir)) continue;
                                if (prop.Name.LocalName == "TargetFramework" && targetFramework is not null) continue;
                                p[prop.Name.LocalName] = Expand(prop.Value.Trim(), p);
                            }
                        }
                        else if (group.Name.LocalName == "ItemGroup")
                        {
                            foreach (var item in group.Elements())
                            {
                                if (!Holds(item, p, docDir)) continue;
                                var include = (string?)item.Attribute("Include");
                                var remove = (string?)item.Attribute("Remove");
                                if (include is not null) e.Items.Add((item.Name.LocalName, Expand(include, p), docDir, item));
                                if (remove is not null) e.Items.Add((item.Name.LocalName + ":Remove", Expand(remove, p), docDir, item));
                            }
                        }
                    }
                }

                return e;
            }

            var first = Evaluate(null);
            var tf = first.Properties.TryGetValue("TargetFramework", out var single) && single.Length > 0 ? single
                : first.Properties.TryGetValue("TargetFrameworks", out var many) ? many.Split(';').Select(t => t.Trim()).FirstOrDefault(t => t.Length > 0) ?? ""
                : first.Properties.TryGetValue("TargetFrameworkVersion", out var version) ? ShortName(version)
                : "";
            if (!sdkStyle && tf.Length == 0) tf = "net40";
            var ev = tf.Length > 0 ? Evaluate(tf) : first;
            var props = ev.Properties;

            var objDir = System.IO.Path.Combine(dir, NativeBuildPath(props.TryGetValue("BaseIntermediateOutputPath", out var obj) ? obj : "obj"));
            var sources = CollectSources(dir, sdkStyle, props, ev.Items, objDir);
            var references = new List<string>();
            var projectReferences = new List<string>();
            var assemblyFiles = new List<string>();
            foreach (var (kind, value, itemDir, _) in ev.Items.Where(i => i.Kind == "ProjectReference"))
            {
                foreach (var part in SplitList(value))
                {
                    var full = PathUtil.Normalize(System.IO.Path.Combine(itemDir, part));
                    if (!projectReferences.Contains(full, PathUtil.Comparer)) projectReferences.Add(full);
                }
            }

            ResolveReferences(dir, tf, sdk, sdkStyle, props, ev.Items, objDir, references, assemblyFiles, problems, inputs);

            var symbols = new List<string>();
            if (props.TryGetValue("DefineConstants", out var defines)) symbols.AddRange(defines.Split(';', ',').Select(s => s.Trim()).Where(s => s.Length > 0 && !s.StartsWith("$(", StringComparison.Ordinal)));
            if (sdkStyle) symbols.AddRange(FrameworkSymbols(tf));
            var usings = GlobalUsings(sdk, props, ev.Items);

            return new ProjectInfo
            {
                Path = projectPath,
                AssemblyName = props.TryGetValue("AssemblyName", out var assemblyName) && assemblyName.Length > 0 ? assemblyName : name,
                SdkStyle = sdkStyle,
                TargetFramework = tf,
                MultipleTargets = documents.Any(d => d.Root.Descendants().Any(e => e.Name.LocalName == "TargetFrameworks" &&
                    (e.Value.IndexOf(';') >= 0 || e.Value.IndexOf('$') >= 0 || e.Value.IndexOf('@') >= 0))),
                SourceFiles = sources,
                References = references.Distinct(PathUtil.Comparer).ToList(),
                ProjectReferences = projectReferences,
                AssemblyFiles = assemblyFiles,
                PreprocessorSymbols = symbols.Distinct(StringComparer.Ordinal).ToList(),
                GlobalUsings = usings,
                NullableEnabled = props.TryGetValue("Nullable", out var nullable) && nullable.Trim().Equals("enable", StringComparison.OrdinalIgnoreCase),
                LangVersion = props.TryGetValue("LangVersion", out var langVersion) && langVersion.Trim().Length > 0 ? langVersion.Trim() : null,
                OutputType = props.TryGetValue("OutputType", out var outputType) && outputType.Trim().Length > 0 ? outputType.Trim() : "Library",
                Problems = problems,
                InputFiles = inputs.Distinct(PathUtil.Comparer).ToList(),
            };
        }

        /// <summary>".NETFramework,Version=v4.7.2" or "v4.7.2" to net472; "net8.0-windows" stays as it is.</summary>
        public static string ShortName(string framework)
        {
            var f = framework.Trim();
            var comma = f.IndexOf(",Version=v", StringComparison.OrdinalIgnoreCase);
            if (comma > 0)
            {
                var id = f.Substring(0, comma);
                var ver = f.Substring(comma + ",Version=v".Length);
                return id.ToUpperInvariant() switch
                {
                    ".NETFRAMEWORK" => "net" + ver.Replace(".", ""),
                    ".NETSTANDARD" => "netstandard" + ver,
                    ".NETCOREAPP" => Version.TryParse(ver, out var v) && v.Major >= 5 ? "net" + ver : "netcoreapp" + ver,
                    _ => f,
                };
            }

            if (f.StartsWith("v", StringComparison.OrdinalIgnoreCase) && f.Length > 1 && char.IsDigit(f[1])) return "net" + f.Substring(1).Replace(".", "");
            return f;
        }

        /// <summary>The long name restore uses in project.assets.json for a short target framework.</summary>
        public static string LongName(string shortName)
        {
            var tf = shortName.Split('-')[0].ToLowerInvariant();
            if (tf.StartsWith("netstandard", StringComparison.Ordinal)) return ".NETStandard,Version=v" + tf.Substring("netstandard".Length);
            if (tf.StartsWith("netcoreapp", StringComparison.Ordinal)) return ".NETCoreApp,Version=v" + tf.Substring("netcoreapp".Length);
            if (tf.StartsWith("net", StringComparison.Ordinal) && !tf.Contains('.'))
            {
                var digits = tf.Substring(3);
                return ".NETFramework,Version=v" + string.Join(".", digits.Select(c => c.ToString()));
            }

            return tf.StartsWith("net", StringComparison.Ordinal) ? ".NETCoreApp,Version=v" + tf.Substring(3) : shortName;
        }

        /// <summary>Symbols the SDK defines for a target framework, e.g. NET48, NETFRAMEWORK, NET8_0_OR_GREATER.</summary>
        public static IEnumerable<string> FrameworkSymbols(string tf)
        {
            var t = tf.Split('-')[0].ToLowerInvariant();
            if (t.StartsWith("netstandard", StringComparison.Ordinal))
            {
                yield return "NETSTANDARD";
                yield return t.ToUpperInvariant().Replace('.', '_');
                yield break;
            }

            if (t.StartsWith("net", StringComparison.Ordinal) && !t.Contains('.') && t.Length >= 5)
            {
                yield return "NETFRAMEWORK";
                yield return t.ToUpperInvariant();
                foreach (var v in new[] { "20", "30", "35", "40", "45", "451", "452", "46", "461", "462", "47", "471", "472", "48", "481" })
                {
                    if (string.CompareOrdinal(v.PadRight(3, '0'), t.Substring(3).PadRight(3, '0')) <= 0) yield return "NET" + v + "_OR_GREATER";
                }

                yield break;
            }

            var number = t.StartsWith("netcoreapp", StringComparison.Ordinal) ? t.Substring("netcoreapp".Length) : t.StartsWith("net", StringComparison.Ordinal) ? t.Substring(3) : "";
            if (!Version.TryParse(number, out var version)) yield break;
            yield return "NETCOREAPP";
            if (version.Major >= 5) yield return "NET";
            yield return (version.Major >= 5 ? "NET" : "NETCOREAPP") + version.Major + "_" + Math.Max(0, version.Minor);
            for (int major = 5; major <= version.Major; major++) yield return $"NET{major}_0_OR_GREATER";
            if (version.Major < 5) yield return $"NETCOREAPP{version.Major}_{Math.Max(0, version.Minor)}_OR_GREATER";
        }

        // MSBuild property values may use Windows separators even on a portable SDK host.
        static string NativeBuildPath(string path) => path.Replace('\\', System.IO.Path.DirectorySeparatorChar).Replace('/', System.IO.Path.DirectorySeparatorChar);

        static List<string> CollectSources(string dir, bool sdkStyle, Dictionary<string, string> props, List<(string Kind, string Value, string Dir, XElement Element)> items, string objDir)
        {
            var files = new List<string>();
            var seen = new HashSet<string>(PathUtil.Comparer);
            bool defaults = sdkStyle
                && !IsFalse(props, "EnableDefaultItems")
                && !IsFalse(props, "EnableDefaultCompileItems");
            if (defaults)
            {
                var outDir = System.IO.Path.Combine(dir, NativeBuildPath(props.TryGetValue("BaseOutputPath", out var bin) ? bin : "bin"));
                foreach (var file in EnumerateCSharp(dir, outDir, objDir))
                {
                    if (seen.Add(file)) files.Add(file);
                }
            }

            foreach (var (kind, value, itemDir, _) in items)
            {
                if (kind == "Compile")
                {
                    foreach (var file in ExpandItem(value, itemDir).Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (seen.Add(file)) files.Add(file);
                    }
                }
                else if (kind == "Compile:Remove")
                {
                    foreach (var pattern in SplitList(value))
                    {
                        var regex = GlobRegex(System.IO.Path.Combine(itemDir, pattern));
                        files.RemoveAll(f => regex.IsMatch(Slash(f)));
                    }
                }
            }

            // WPF: InitializeComponent and named elements live in generated files under obj.
            bool wpf = IsTrue(props, "UseWPF") || items.Any(i => i.Kind is "Page" or "ApplicationDefinition");
            if (wpf) files.AddRange(GeneratedWpfFiles(objDir).Where(seen.Add));
            return files.Where(File.Exists).ToList();
        }

        static IEnumerable<string> GeneratedWpfFiles(string objDir)
        {
            var debug = System.IO.Path.Combine(objDir, "Debug");
            if (!System.IO.Directory.Exists(debug)) return Enumerable.Empty<string>();
            try
            {
                var generated = System.IO.Directory.EnumerateFiles(debug, "*.g.cs", SearchOption.AllDirectories).ToList();
                if (generated.Count == 0) generated = System.IO.Directory.EnumerateFiles(debug, "*.g.i.cs", SearchOption.AllDirectories).ToList();
                return generated.Select(PathUtil.Normalize);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Enumerable.Empty<string>();
            }
        }

        static IEnumerable<string> EnumerateCSharp(string dir, string outDir, string objDir)
        {
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                string[] files, subdirs;
                try
                {
                    files = System.IO.Directory.GetFiles(current, "*.cs");
                    subdirs = System.IO.Directory.GetDirectories(current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var f in files) yield return PathUtil.Normalize(f);
                foreach (var sub in subdirs)
                {
                    var leaf = System.IO.Path.GetFileName(sub);
                    if (leaf.StartsWith(".", StringComparison.Ordinal) || leaf.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
                    if (PathUtil.Comparer.Equals(PathUtil.Normalize(sub), PathUtil.Normalize(outDir)) || PathUtil.Comparer.Equals(PathUtil.Normalize(sub), PathUtil.Normalize(objDir))) continue;
                    stack.Push(sub);
                }
            }
        }

        static void ResolveReferences(
            string dir, string tf, string? sdk, bool sdkStyle, Dictionary<string, string> props, List<(string Kind, string Value, string Dir, XElement Element)> items,
            string objDir, List<string> references, List<string> assemblyFiles, List<string> problems, List<string> inputs)
        {
            var assetsPath = System.IO.Path.Combine(objDir, "project.assets.json");
            var assets = File.Exists(assetsPath) ? AssetsFile.TryRead(assetsPath, tf, problems) : null;
            if (assets is not null) inputs.Add(assetsPath);
            bool hasPackages = items.Any(i => i.Kind == "PackageReference");
            if (assets is not null) references.AddRange(assets.CompileAssemblies);
            else if (hasPackages || tf.StartsWith("netstandard2.0", StringComparison.OrdinalIgnoreCase)) problems.Add("obj/project.assets.json not found (packages not restored): build or restore the project once so package references resolve");

            var named = new List<string>();
            foreach (var (kind, value, itemDir, element) in items.Where(i => i.Kind == "Reference"))
            {
                var hint = element.Elements().FirstOrDefault(e => e.Name.LocalName == "HintPath")?.Value.Trim();
                if (!string.IsNullOrEmpty(hint))
                {
                    var full = PathUtil.Normalize(System.IO.Path.Combine(itemDir, Expand(hint!, props)));
                    assemblyFiles.Add(full);
                    if (File.Exists(full))
                    {
                        references.Add(full);
                        continue;
                    }

                    problems.Add(NotFound(full, value, hint!));
                    continue;
                }

                var simple = value.Split(',')[0].Trim();
                if (File.Exists(System.IO.Path.Combine(itemDir, simple))) references.Add(PathUtil.Normalize(System.IO.Path.Combine(itemDir, simple)));
                else named.Add(simple);
            }

            if (tf.StartsWith("net4", StringComparison.OrdinalIgnoreCase) || tf.Length == 0 || tf.StartsWith("net3", StringComparison.OrdinalIgnoreCase) || tf.StartsWith("net2", StringComparison.OrdinalIgnoreCase))
            {
                var wanted = new List<string> { "mscorlib" };
                if (sdkStyle) wanted.AddRange(SdkNetFrameworkReferences);

                // MSBuild adds it to classic projects by itself (AdditionalExplicitAssemblyReferences), so many do not name it.
                else if (!tf.StartsWith("net2", StringComparison.OrdinalIgnoreCase) && !tf.StartsWith("net30", StringComparison.OrdinalIgnoreCase)) wanted.Add("System.Core");
                if (IsTrue(props, "UseWPF")) wanted.AddRange(new[] { "PresentationCore", "PresentationFramework", "WindowsBase", "System.Xaml" });
                if (IsTrue(props, "UseWindowsForms")) wanted.AddRange(new[] { "System.Windows.Forms" });
                wanted.AddRange(named);
                var resolved = FrameworkReferences.NetFramework(tf, wanted, assets, problems);
                references.AddRange(resolved);
                return;
            }

            if (tf.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase))
            {
                references.AddRange(FrameworkReferences.NetStandard(tf, assets, problems));
                return;
            }

            // .NET Core / .NET 5+: framework reference packs from the dotnet installation.
            var frameworks = new List<string>();
            if (assets is not null) frameworks.AddRange(assets.FrameworkReferences);
            frameworks.AddRange(items.Where(i => i.Kind == "FrameworkReference").Select(i => i.Value));
            frameworks.Add("Microsoft.NETCore.App");
            if (sdk is not null && sdk.IndexOf("Web", StringComparison.OrdinalIgnoreCase) >= 0) frameworks.Add("Microsoft.AspNetCore.App");
            if (IsTrue(props, "UseWPF") || IsTrue(props, "UseWindowsForms")) frameworks.Add("Microsoft.WindowsDesktop.App");
            references.AddRange(FrameworkReferences.NetCore(tf, frameworks.Distinct(StringComparer.OrdinalIgnoreCase), problems));
            if (named.Count > 0) problems.Add("references without a path are ignored for " + tf + ": " + string.Join(", ", named.Take(5)));
        }

        static string NotFound(string file, string value, string hint) => $"reference {value.Split(',')[0]}: {hint} not found ({(IsPackage(file) ? "packages folder not restored?" : "not built yet?")})";

        static bool IsPackage(string file) => PathUtil.ToSlash(file).IndexOf("/packages/", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Solutions from before project references share a folder of DLLs: "..\bin\Shop.Data.dll" is what the project Shop.Data of the
        /// same repository builds. Taken as a reference to that project, its code is found whether it was built or not.
        /// </summary>
        public static List<ProjectInfo> LinkByAssembly(IReadOnlyList<ProjectInfo> projects)
        {
            var built = projects.Where(p => p.AssemblyName.Length > 0).GroupBy(p => p.AssemblyName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
            return projects.Select(p =>
            {
                var linked = p.AssemblyFiles.Where(f => !IsPackage(f))
                    .Select(f => (File: f, Project: built.TryGetValue(System.IO.Path.GetFileNameWithoutExtension(f), out var of) && of != p ? of : null)).Where(l => l.Project is not null).ToList();
                if (linked.Count == 0) return p;
                var files = new HashSet<string>(linked.Select(l => l.File), PathUtil.Comparer);
                var solved = new HashSet<string>(linked.Select(l => "reference " + System.IO.Path.GetFileNameWithoutExtension(l.File) + ":"), StringComparer.OrdinalIgnoreCase);
                return p.With(
                    p.References.Where(r => !files.Contains(r)).ToList(),
                    p.ProjectReferences.Concat(linked.Select(l => l.Project!.Path)).Distinct(PathUtil.Comparer).ToList(),
                    p.Problems.Where(t => !solved.Any(s => t.StartsWith(s, StringComparison.OrdinalIgnoreCase))).ToList());
            }).ToList();
        }

        static IReadOnlyList<string> GlobalUsings(string? sdk, Dictionary<string, string> props, List<(string Kind, string Value, string Dir, XElement Element)> items)
        {
            var lines = new List<string>();
            if (props.TryGetValue("ImplicitUsings", out var implicitUsings) && implicitUsings.Trim().ToLowerInvariant() is "enable" or "true")
            {
                var namespaces = new List<string>(ImplicitUsingsCore);
                if (sdk is not null && sdk.IndexOf("Web", StringComparison.OrdinalIgnoreCase) >= 0) namespaces.AddRange(ImplicitUsingsWeb);
                else if (sdk is not null && sdk.IndexOf("Worker", StringComparison.OrdinalIgnoreCase) >= 0) namespaces.AddRange(ImplicitUsingsWorker);
                lines.AddRange(namespaces.Select(n => $"global using global::{n};"));
            }

            foreach (var (kind, value, _, element) in items)
            {
                if (kind == "Using")
                {
                    var alias = (string?)element.Attribute("Alias");
                    var isStatic = string.Equals((string?)element.Attribute("Static"), "true", StringComparison.OrdinalIgnoreCase);
                    lines.Add(alias is { Length: > 0 } ? $"global using {alias} = global::{value};" : isStatic ? $"global using static global::{value};" : $"global using global::{value};");
                }
                else if (kind == "Using:Remove")
                {
                    lines.Remove($"global using global::{value};");
                }
            }

            return lines.Distinct(StringComparer.Ordinal).ToList();
        }

        // ---- MSBuild expressions ----

        static readonly Regex PropertyReference = new(@"\$\(([A-Za-z_][\w.]*)\)", RegexOptions.Compiled);

        internal static string Expand(string text, Dictionary<string, string> props) =>
            text.IndexOf("$(", StringComparison.Ordinal) < 0 ? text : PropertyReference.Replace(text, m => props.TryGetValue(m.Groups[1].Value, out var v) ? v : "");

        static bool Holds(XElement element, Dictionary<string, string> props, string dir)
        {
            var condition = (string?)element.Attribute("Condition");
            return string.IsNullOrWhiteSpace(condition) || Condition.Evaluate(Expand(condition!, props), dir);
        }

        static bool IsTrue(Dictionary<string, string> props, string name) =>
            props.TryGetValue(name, out var v) && v.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

        static bool IsFalse(Dictionary<string, string> props, string name) =>
            props.TryGetValue(name, out var v) && v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);

        static IEnumerable<string> SplitList(string value) => value.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0);

        /// <summary>Files an item Include names: plain paths, or globs with * ? **.</summary>
        static IEnumerable<string> ExpandItem(string value, string dir)
        {
            foreach (var part in SplitList(value))
            {
                var full = System.IO.Path.Combine(dir, part);
                if (part.IndexOfAny(new[] { '*', '?' }) < 0)
                {
                    yield return PathUtil.Normalize(full);
                    continue;
                }

                // Enumerate from the part before the first wildcard.
                var normalized = full.Replace('/', '\\');
                int wildcard = normalized.IndexOfAny(new[] { '*', '?' });
                var baseDir = normalized.Substring(0, normalized.LastIndexOf('\\', wildcard) + 1);
                if (!System.IO.Directory.Exists(baseDir)) continue;
                baseDir = System.IO.Path.GetFullPath(baseDir); // "..\Shared\*.cs": the files must come back without ".."
                var regex = GlobRegex(full);
                IEnumerable<string> candidates;
                try
                {
                    candidates = System.IO.Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var file in candidates)
                {
                    if (regex.IsMatch(Slash(file))) yield return PathUtil.Normalize(file);
                }
            }
        }

        static string Slash(string path) => path.Replace('\\', '/');

        internal static Regex GlobRegex(string pattern)
        {
            // Only the folder before the first wildcard is made absolute: .NET Framework rejects * and ? in paths.
            var raw = pattern.Replace('/', '\\');
            int wildcard = raw.IndexOfAny(new[] { '*', '?' });
            string head = raw, tail = "";
            if (wildcard >= 0)
            {
                int cut = raw.LastIndexOf('\\', wildcard);
                head = cut < 0 ? "" : raw.Substring(0, cut + 1);
                tail = raw.Substring(cut + 1);
            }

            var full = head.Length == 0 ? "" : System.IO.Path.GetFullPath(head);
            if (wildcard < 0) full = PathUtil.Normalize(full);
            else if (full.Length > 0 && !full.EndsWith("\\", StringComparison.Ordinal)) full += "\\";
            var p = Slash(full + tail);
            var sb = new StringBuilder("^");
            for (int i = 0; i < p.Length; i++)
            {
                char c = p[i];
                if (c == '*' && i + 1 < p.Length && p[i + 1] == '*')
                {
                    bool slashAfter = i + 2 < p.Length && p[i + 2] == '/';
                    sb.Append(slashAfter ? "(.*/)?" : ".*");
                    i += slashAfter ? 2 : 1;
                }
                else if (c == '*') sb.Append("[^/]*");
                else if (c == '?') sb.Append("[^/]");
                else sb.Append(Regex.Escape(c.ToString()));
            }

            return new Regex(sb.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        static string? FindUpwards(string dir, string fileName, string? stopAt)
        {
            for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
            {
                var candidate = System.IO.Path.Combine(d.FullName, fileName);
                if (File.Exists(candidate)) return PathUtil.Normalize(candidate);
                if (stopAt is not null && PathUtil.Comparer.Equals(PathUtil.Normalize(d.FullName), PathUtil.Normalize(stopAt))) break;
            }

            return null;
        }

        /// <summary>
        /// MSBuild conditions as projects use them: '...' == '...', !=, and, or, !, parentheses, Exists('...').
        /// Anything else counts as true, so an unknown condition never hides sources or references.
        /// </summary>
        internal static class Condition
        {
            public static bool Evaluate(string text, string dir)
            {
                try
                {
                    var tokens = Tokenize(text);
                    int position = 0;
                    var result = ParseOr(tokens, ref position, dir);
                    return position == tokens.Count ? result : true;
                }
                catch (FormatException)
                {
                    return true;
                }
            }

            static List<string> Tokenize(string text)
            {
                var tokens = new List<string>();
                int i = 0;
                while (i < text.Length)
                {
                    char c = text[i];
                    if (char.IsWhiteSpace(c))
                    {
                        i++;
                    }
                    else if (c == '\'')
                    {
                        int end = text.IndexOf('\'', i + 1);
                        if (end < 0) throw new FormatException();
                        tokens.Add(text.Substring(i, end - i + 1));
                        i = end + 1;
                    }
                    else if ((c == '=' || c == '!' || c == '<' || c == '>') && i + 1 < text.Length && text[i + 1] == '=')
                    {
                        tokens.Add(text.Substring(i, 2));
                        i += 2;
                    }
                    else if (c is '(' or ')' or '!' or '<' or '>')
                    {
                        tokens.Add(c.ToString());
                        i++;
                    }
                    else
                    {
                        int start = i;
                        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '.' or '$' or ':' or '[' or ']')) i++;
                        if (i == start) throw new FormatException();
                        tokens.Add(text.Substring(start, i - start));
                    }
                }

                return tokens;
            }

            static bool ParseOr(List<string> t, ref int p, string dir)
            {
                bool value = ParseAnd(t, ref p, dir);
                while (p < t.Count && t[p].Equals("or", StringComparison.OrdinalIgnoreCase))
                {
                    p++;
                    value = ParseAnd(t, ref p, dir) | value;
                }

                return value;
            }

            static bool ParseAnd(List<string> t, ref int p, string dir)
            {
                bool value = ParseUnary(t, ref p, dir);
                while (p < t.Count && t[p].Equals("and", StringComparison.OrdinalIgnoreCase))
                {
                    p++;
                    value = ParseUnary(t, ref p, dir) & value;
                }

                return value;
            }

            static bool ParseUnary(List<string> t, ref int p, string dir)
            {
                if (p >= t.Count) throw new FormatException();
                if (t[p] == "!")
                {
                    p++;
                    return !ParseUnary(t, ref p, dir);
                }

                if (t[p] == "(")
                {
                    p++;
                    var inner = ParseOr(t, ref p, dir);
                    if (p >= t.Count || t[p] != ")") throw new FormatException();
                    p++;
                    return inner;
                }

                if (t[p].Equals("Exists", StringComparison.OrdinalIgnoreCase) && p + 3 < t.Count && t[p + 1] == "(" && t[p + 3] == ")")
                {
                    var path = Unquote(t[p + 2]);
                    p += 4;
                    if (path.Length == 0) return false;
                    var full = System.IO.Path.Combine(dir, path);
                    return File.Exists(full) || System.IO.Directory.Exists(full);
                }

                var left = t[p++];
                if (p < t.Count && t[p] is "==" or "!=" or "<" or ">" or "<=" or ">=")
                {
                    var op = t[p++];
                    if (p >= t.Count) throw new FormatException();
                    var right = t[p++];
                    if (!left.StartsWith("'", StringComparison.Ordinal) && !right.StartsWith("'", StringComparison.Ordinal) && left.Contains("$")) throw new FormatException();
                    var a = Unquote(left);
                    var b = Unquote(right);
                    switch (op)
                    {
                        case "==": return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
                        case "!=": return !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
                        default:
                            if (!Version.TryParse(Pad(a), out var va) || !Version.TryParse(Pad(b), out var vb)) throw new FormatException();
                            int cmp = va.CompareTo(vb);
                            return op switch { "<" => cmp < 0, ">" => cmp > 0, "<=" => cmp <= 0, _ => cmp >= 0 };
                    }
                }

                var single = Unquote(left);
                if (single.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (single.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                throw new FormatException(); // $([MSBuild]::...) and other functions: unknown
            }

            static string Pad(string v) => v.Contains('.') ? v : v + ".0";

            static string Unquote(string token) =>
                token.Length >= 2 && token[0] == '\'' && token[token.Length - 1] == '\'' ? token.Substring(1, token.Length - 2).Trim() : token;
        }
    }
}
