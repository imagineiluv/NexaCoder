using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>The parts of obj/project.assets.json (written by restore) that compiling needs.</summary>
    public sealed class AssetsFile
    {
        static readonly ConcurrentDictionary<string, (DateTime WriteTime, string Framework, AssetsFile File, List<string> Problems)> Cache = new(PathUtil.Comparer);

        readonly Dictionary<string, string> _packageFolders = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Compile-time assemblies of the packages, as files that exist.</summary>
        public List<string> CompileAssemblies { get; } = new();

        /// <summary>Shared frameworks the project uses, e.g. Microsoft.AspNetCore.App.</summary>
        public List<string> FrameworkReferences { get; } = new();

        /// <summary>The folder of a restored package, or null.</summary>
        public string? PackageFolder(string id) => _packageFolders.TryGetValue(id, out var folder) ? folder : null;

        public static AssetsFile? TryRead(string path, string targetFramework, List<string> problems)
        {
            DateTime stamp;
            try
            {
                stamp = File.GetLastWriteTimeUtc(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (Cache.TryGetValue(path, out var cached) && cached.WriteTime == stamp && cached.Framework == targetFramework)
            {
                problems.AddRange(cached.Problems);
                return cached.File;
            }

            var own = new List<string>();
            AssetsFile? result;
            try
            {
                result = Parse(File.ReadAllText(path), targetFramework, own);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
            {
                own.Add("could not read obj/project.assets.json: " + ex.Message);
                result = null;
            }

            if (result is not null) Cache[path] = (stamp, targetFramework, result, own);
            problems.AddRange(own);
            return result;
        }

        internal static AssetsFile Parse(string json, string targetFramework, List<string> problems)
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
            var root = doc.RootElement;
            var file = new AssetsFile();

            var folders = new List<string>();
            if (root.TryGetProperty("packageFolders", out var packageFolders) && packageFolders.ValueKind == JsonValueKind.Object)
            {
                folders.AddRange(packageFolders.EnumerateObject().Select(p => p.Name));
            }

            var libraryPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Object)
            {
                foreach (var library in libraries.EnumerateObject())
                {
                    if (library.Value.TryGetProperty("type", out var type) && type.GetString() == "package"
                        && library.Value.TryGetProperty("path", out var libraryPath) && libraryPath.GetString() is { Length: > 0 } p)
                    {
                        libraryPaths[library.Name] = p;
                    }
                }
            }

            string? Locate(string relative)
            {
                foreach (var folder in folders)
                {
                    var full = Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
                    if (File.Exists(full) || Directory.Exists(full)) return PathUtil.Normalize(full);
                }

                return null;
            }

            foreach (var library in libraryPaths)
            {
                var folder = Locate(library.Value);
                if (folder is not null) file._packageFolders[library.Key.Split('/')[0]] = folder;
            }

            if (root.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Object)
            {
                var longName = ProjectReader.LongName(targetFramework);
                JsonElement? chosen = null;
                foreach (var target in targets.EnumerateObject())
                {
                    if (target.Name.Contains('/')) continue; // runtime-specific copy of a target
                    bool exact = target.Name.Equals(longName, StringComparison.OrdinalIgnoreCase) || target.Name.Equals(targetFramework, StringComparison.OrdinalIgnoreCase);
                    if (chosen is null || exact) chosen = target.Value;
                    if (exact) break;
                }

                if (chosen is { } entries)
                {
                    var missing = new List<string>();
                    foreach (var entry in entries.EnumerateObject())
                    {
                        if (!entry.Value.TryGetProperty("type", out var type) || type.GetString() != "package") continue;
                        if (!entry.Value.TryGetProperty("compile", out var compile) || compile.ValueKind != JsonValueKind.Object) continue;
                        if (!libraryPaths.TryGetValue(entry.Name, out var libraryPath)) continue;
                        foreach (var asset in compile.EnumerateObject())
                        {
                            if (asset.Name.EndsWith("/_._", StringComparison.Ordinal) || asset.Name == "_._") continue;
                            if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                            var full = Locate(libraryPath.TrimEnd('/') + "/" + asset.Name);
                            if (full is not null) file.CompileAssemblies.Add(full);
                            else missing.Add(entry.Name);
                        }
                    }

                    if (missing.Count > 0) problems.Add("restored packages missing from the package folders: " + string.Join(", ", missing.Distinct().Take(5)));
                }
            }

            if (root.TryGetProperty("project", out var project) && project.TryGetProperty("frameworks", out var frameworks) && frameworks.ValueKind == JsonValueKind.Object)
            {
                JsonElement? chosen = null;
                foreach (var framework in frameworks.EnumerateObject())
                {
                    bool exact = framework.Name.Equals(targetFramework, StringComparison.OrdinalIgnoreCase);
                    if (chosen is null || exact) chosen = framework.Value;
                    if (exact) break;
                }

                if (chosen is { } f && f.TryGetProperty("frameworkReferences", out var references) && references.ValueKind == JsonValueKind.Object)
                {
                    file.FrameworkReferences.AddRange(references.EnumerateObject().Select(r => r.Name));
                }
            }

            return file;
        }
    }

    /// <summary>Finds the framework's reference assemblies on this machine, without MSBuild.</summary>
    public static class FrameworkReferences
    {
        static string ProgramFilesX86 =>
            Environment.GetEnvironmentVariable("ProgramFiles(x86)") is { Length: > 0 } x86 ? x86 : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        static string ProgramFiles64 =>
            Environment.GetEnvironmentVariable("ProgramW6432") is { Length: > 0 } w ? w : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        /// <summary>Folder with the reference assemblies of .NET Framework versions (overridable for tests).</summary>
        public static string NetFrameworkRoot { get; set; } = Path.Combine(ProgramFilesX86, "Reference Assemblies", "Microsoft", "Framework", ".NETFramework");

        /// <summary>The dotnet installation with its packs folder (overridable for tests).</summary>
        public static string DotnetRoot { get; set; } =
            Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root ? root : Path.Combine(ProgramFiles64, "dotnet");

        /// <summary>net48 to 4.8, net472 to 4.7.2.</summary>
        public static string NetFrameworkVersion(string tf)
        {
            var digits = new string(tf.Split('-')[0].Skip(3).TakeWhile(char.IsDigit).ToArray());
            return digits.Length == 0 ? "4.0" : string.Join(".", digits.Select(c => c.ToString())) + (digits.Length == 1 ? ".0" : "");
        }

        public static List<string> NetFramework(string tf, IEnumerable<string> names, AssetsFile? assets, List<string> problems)
        {
            var version = NetFrameworkVersion(tf);
            var folders = new List<string>();
            var referenceFolder = Path.Combine(NetFrameworkRoot, "v" + version);
            if (!Directory.Exists(referenceFolder))
            {
                // SDK projects on machines without the targeting pack use the Microsoft.NETFramework.ReferenceAssemblies package.
                var package = assets?.PackageFolder("Microsoft.NETFramework.ReferenceAssemblies." + tf.Split('-')[0]);
                var packaged = package is null ? null : Path.Combine(package, "build", ".NETFramework", "v" + version);
                if (packaged is not null && Directory.Exists(packaged))
                {
                    referenceFolder = packaged;
                }
                else
                {
                    var nearest = NearestInstalled(version);
                    problems.Add(nearest is null
                        ? $".NET Framework {version} reference assemblies are not installed; using the assemblies of the installed runtime"
                        : $".NET Framework {version} reference assemblies are not installed; using those of {Path.GetFileName(nearest)}");
                    referenceFolder = nearest;
                }
            }

            if (referenceFolder is not null) folders.Add(referenceFolder);
            var runtime = RuntimeEnvironment.GetRuntimeDirectory();
            folders.Add(runtime);
            folders.Add(Path.Combine(runtime, "WPF"));

            var result = new List<string>();
            var unresolved = new List<string>();
            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var file = folders.Select(f => Path.Combine(f, name + ".dll")).FirstOrDefault(File.Exists);
                if (file is not null) result.Add(PathUtil.Normalize(file));
                else unresolved.Add(name);
            }

            // Facades (System.Runtime, netstandard, ...) let .NET Standard packages bind, as MSBuild does.
            var facades = referenceFolder is null ? null : Path.Combine(referenceFolder, "Facades");
            if (facades is not null && Directory.Exists(facades))
            {
                result.AddRange(Directory.GetFiles(facades, "*.dll").Select(PathUtil.Normalize));
            }
            else
            {
                foreach (var facade in new[] { "netstandard", "System.Runtime" })
                {
                    var file = Path.Combine(runtime, facade + ".dll");
                    if (File.Exists(file)) result.Add(PathUtil.Normalize(file));
                }
            }

            if (unresolved.Count > 0) problems.Add("framework references not found: " + string.Join(", ", unresolved.Take(8)));
            return result;
        }

        public static List<string> NetStandard(string tf, AssetsFile? assets, List<string> problems)
        {
            var t = tf.Split('-')[0].ToLowerInvariant();
            string? folder = null;
            if (t == "netstandard2.1")
            {
                folder = HighestPack("NETStandard.Library.Ref", "netstandard2.1");
            }
            else if (t.StartsWith("netstandard2", StringComparison.Ordinal))
            {
                var package = assets?.PackageFolder("NETStandard.Library");
                folder = package is null ? null : Path.Combine(package, "build", "netstandard2.0", "ref");
            }
            else
            {
                return new List<string>(); // netstandard1.x: the packages in project.assets.json are the framework
            }

            if (folder is null || !Directory.Exists(folder))
            {
                problems.Add($"{tf} reference assemblies not found (restore the project, or install the .NET SDK)");
                return new List<string>();
            }

            return Directory.GetFiles(folder, "*.dll").Select(PathUtil.Normalize).ToList();
        }

        public static List<string> NetCore(string tf, IEnumerable<string> frameworks, List<string> problems)
        {
            var moniker = tf.Split('-')[0].ToLowerInvariant();
            var result = new List<string>();
            foreach (var framework in frameworks)
            {
                var folder = HighestPack(framework + ".Ref", moniker);
                if (folder is null)
                {
                    problems.Add($"{framework} reference pack for {moniker} not found under {Path.Combine(DotnetRoot, "packs")} (install the matching .NET SDK)");
                    continue;
                }

                result.AddRange(Directory.GetFiles(folder, "*.dll").Select(PathUtil.Normalize));
            }

            return result;
        }

        /// <summary>packs/&lt;pack&gt;/&lt;version&gt;/ref/&lt;moniker&gt; of the highest version that has it.</summary>
        static string? HighestPack(string pack, string moniker)
        {
            var packDir = Path.Combine(DotnetRoot, "packs", pack);
            if (!Directory.Exists(packDir)) return null;
            return Directory.GetDirectories(packDir)
                .Select(d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d).Split('-')[0], out var v) ? v : new Version(0, 0)))
                .OrderByDescending(x => x.Version)
                .Select(x => Path.Combine(x.Dir, "ref", moniker))
                .FirstOrDefault(Directory.Exists);
        }

        static string? NearestInstalled(string version)
        {
            if (!Directory.Exists(NetFrameworkRoot) || !Version.TryParse(version, out var wanted)) return null;
            var installed = Directory.GetDirectories(NetFrameworkRoot, "v*")
                .Select(d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d).Substring(1), out var v) ? v : null))
                .Where(x => x.Version is not null && File.Exists(Path.Combine(x.Dir, "mscorlib.dll")))
                .OrderBy(x => x.Version)
                .ToList();
            var below = installed.LastOrDefault(x => x.Version! <= wanted);
            return below.Dir ?? installed.LastOrDefault().Dir;
        }
    }
}
