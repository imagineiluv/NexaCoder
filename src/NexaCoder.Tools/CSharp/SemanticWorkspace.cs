using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using NexaCoder.Core.Files;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// The repository's C# projects as in-memory Roslyn compilations, for semantic questions such as find_references.
    /// Projects are read from their .csproj files on every use (cheap); syntax trees are parsed once and parsed again
    /// only when a file's timestamp or size changes; a compilation is reused while nothing it depends on changed.
    /// </summary>
    public sealed class SemanticWorkspace
    {
        /// <summary>Name of the stand-in project for repositories without a .csproj.</summary>
        public const string LooseFilesProject = "(C# files without a project)";

        static readonly ConcurrentDictionary<string, (DateTime WriteTime, MetadataReference Reference)> Metadata = new(PathUtil.Comparer);

        sealed class ParsedFile
        {
            public DateTime WriteTime;
            public long Length;
            public string Text = "";
            public SyntaxTree Tree = null!;
        }

        sealed class ProjectState
        {
            public ProjectInfo Info = null!;
            public CSharpParseOptions? ParseOptions;
            public readonly Dictionary<string, ParsedFile> Files = new(PathUtil.Comparer);
            public SyntaxTree? GlobalUsings;
            public CSharpCompilation? Compilation;
            public List<object> Inputs = new();
            public MetadataReference? AsReference;
        }

        readonly Dictionary<string, ProjectState> _states = new(PathUtil.Comparer);
        readonly SemaphoreSlim _gate = new(1, 1);

        public long MaxFileBytes { get; set; } = 2_000_000;

        /// <summary>Runs work with exclusive use of the workspace, off the calling thread.</summary>
        public async Task<T> UseAsync<T>(string root, FileWalker walker, Func<Snapshot, T> work, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => work(new Snapshot(this, root, walker, cancellationToken)), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>The projects as they are on disk right now; compilations are built on demand.</summary>
        public sealed class Snapshot
        {
            readonly SemanticWorkspace _workspace;
            readonly string _root;
            readonly FileWalker _walker;
            readonly Dictionary<string, CSharpCompilation> _compiled = new(PathUtil.Comparer);
            readonly HashSet<string> _compiling = new(PathUtil.Comparer);
            List<ProjectInfo>? _projects;
            List<string>? _files;

            internal Snapshot(SemanticWorkspace workspace, string root, FileWalker walker, CancellationToken cancellationToken)
            {
                _workspace = workspace;
                _root = root;
                _walker = walker;
                CancellationToken = cancellationToken;
            }

            public CancellationToken CancellationToken { get; }

            /// <summary>The files of the repository, listed once.</summary>
            internal IReadOnlyList<string> Files => _files ??= _walker.EnumerateFiles(_root).Take(200_000).ToList();

            /// <summary>Every .csproj in the repository (or one stand-in project for loose .cs files).</summary>
            public IReadOnlyList<ProjectInfo> Projects
            {
                get
                {
                    if (_projects is not null) return _projects;
                    var files = Files;
                    _projects = ProjectReader.LinkByAssembly(files
                        .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .Select(f => ProjectReader.Read(f, _root))
                        .ToList());
                    if (_projects.Count == 0)
                    {
                        var problems = new List<string> { "no .csproj found: all .cs files are compiled together against the .NET Framework" };
                        var sources = files.Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToList();
                        _projects.Add(new ProjectInfo
                        {
                            Path = Path.Combine(_root, LooseFilesProject),
                            AssemblyName = "LooseFiles",
                            TargetFramework = "net48",
                            SourceFiles = sources,
                            References = FrameworkReferences.NetFramework("net48", new[] { "mscorlib", "System", "System.Core", "System.Xml", "System.Xml.Linq", "System.Data" }, null, problems),
                            Problems = problems,
                        });
                    }

                    return _projects;
                }
            }

            public ProjectInfo? Find(string projectPath) => Projects.FirstOrDefault(p => PathUtil.Comparer.Equals(p.Path, projectPath));

            /// <summary>Projects that compile the file (a linked file can be in several).</summary>
            public IReadOnlyList<ProjectInfo> ProjectsContaining(string file) =>
                Projects.Where(p => p.SourceFiles.Contains(file, PathUtil.Comparer)).ToList();

            /// <summary>The project and every project that references it, directly or not.</summary>
            public IReadOnlyList<ProjectInfo> WithDependents(ProjectInfo project)
            {
                var result = new List<ProjectInfo> { project };
                var seen = new HashSet<string>(PathUtil.Comparer) { project.Path };
                for (int i = 0; i < result.Count; i++)
                {
                    foreach (var p in Projects)
                    {
                        if (!seen.Contains(p.Path) && p.ProjectReferences.Contains(result[i].Path, PathUtil.Comparer))
                        {
                            seen.Add(p.Path);
                            result.Add(p);
                        }
                    }
                }

                return result;
            }

            /// <summary>The project whose compilation defines an assembly name, or null.</summary>
            public ProjectInfo? ProjectForAssembly(string assemblyName) =>
                Projects.FirstOrDefault(p => string.Equals(p.AssemblyName, assemblyName, StringComparison.OrdinalIgnoreCase));

            /// <summary>True when any of the project's files contains the text (a cheap filter before compiling).</summary>
            public bool Mentions(ProjectInfo project, IEnumerable<string> words)
            {
                var list = words.ToList();
                return AnyFile(project, text => list.Any(w => text.IndexOf(w, StringComparison.Ordinal) >= 0));
            }

            /// <summary>True when the text of any of the project's files is what is asked for.</summary>
            public bool AnyFile(ProjectInfo project, Func<string, bool> isMeant)
            {
                foreach (var file in project.SourceFiles)
                {
                    CancellationToken.ThrowIfCancellationRequested();
                    var parsed = _workspace.TextOf(project, file);
                    if (parsed is not null && isMeant(parsed)) return true;
                }

                return false;
            }

            /// <summary>The text of a file of the project, or null when it cannot be read.</summary>
            public string? TextOf(ProjectInfo project, string file) => _workspace.TextOf(project, file);

            public CSharpCompilation Compile(ProjectInfo project)
            {
                if (_compiled.TryGetValue(project.Path, out var done)) return done;
                _compiling.Add(project.Path);
                try
                {
                    var references = new List<MetadataReference>();
                    foreach (var path in project.ProjectReferences)
                    {
                        // A cycle or a project outside the repository: skipped (its symbols stay unresolved).
                        var dependency = Find(path);
                        if (dependency is null || _compiling.Contains(dependency.Path)) continue;
                        Compile(dependency);
                        references.Add(_workspace._states[dependency.Path].AsReference!);
                    }

                    var compilation = _workspace.Build(project, references, CancellationToken);
                    _compiled[project.Path] = compilation;
                    return compilation;
                }
                finally
                {
                    _compiling.Remove(project.Path);
                }
            }
        }

        string? TextOf(ProjectInfo project, string file)
        {
            var state = StateFor(project);
            return Parse(state, file)?.Text;
        }

        ProjectState StateFor(ProjectInfo project)
        {
            if (!_states.TryGetValue(project.Path, out var state))
            {
                state = new ProjectState();
                _states[project.Path] = state;
            }

            if (!ReferenceEquals(state.Info, project))
            {
                state.Info = project;
                var options = new CSharpParseOptions(LanguageVersionOf(project), DocumentationMode.Parse, SourceCodeKind.Regular, project.PreprocessorSymbols);
                if (state.ParseOptions is null
                    || state.ParseOptions.LanguageVersion != options.LanguageVersion
                    || !state.ParseOptions.PreprocessorSymbolNames.SequenceEqual(options.PreprocessorSymbolNames))
                {
                    state.ParseOptions = options;
                    state.Files.Clear();
                }
            }

            return state;
        }

        /// <summary>
        /// The project's LangVersion, or the default of its target framework, as the compiler picks it. It matters for
        /// binding, not only parsing: with C# 14 span conversions, array.Reverse() binds to MemoryExtensions.Reverse.
        /// </summary>
        public static LanguageVersion LanguageVersionOf(ProjectInfo project)
        {
            if (project.LangVersion is { } written && LanguageVersionFacts.TryParse(written, out var parsed)) return parsed;
            var tf = project.TargetFramework.Split('-')[0].ToLowerInvariant();
            if (tf.Length == 0 || tf.StartsWith("net4", StringComparison.Ordinal) || tf.StartsWith("net3", StringComparison.Ordinal)
                || tf.StartsWith("net2", StringComparison.Ordinal) || tf.StartsWith("netstandard1", StringComparison.Ordinal) || tf == "netstandard2.0")
            {
                return project.Path.EndsWith(LooseFilesProject, StringComparison.Ordinal) ? LanguageVersion.Latest : LanguageVersion.CSharp7_3;
            }

            if (tf == "netstandard2.1" || tf.StartsWith("netcoreapp3", StringComparison.Ordinal)) return LanguageVersion.CSharp8;
            var number = tf.StartsWith("netcoreapp", StringComparison.Ordinal) ? tf.Substring("netcoreapp".Length) : tf.StartsWith("net", StringComparison.Ordinal) ? tf.Substring(3) : "";
            if (!Version.TryParse(number, out var version) || version.Major < 5) return LanguageVersion.CSharp7_3;
            return version.Major switch
            {
                5 => LanguageVersion.CSharp9,
                6 => LanguageVersion.CSharp10,
                7 => LanguageVersion.CSharp11,
                8 => LanguageVersion.CSharp12,
                9 => LanguageVersion.CSharp13,
                _ => LanguageVersion.Latest,
            };
        }

        ParsedFile? Parse(ProjectState state, string file)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(file);
                if (!info.Exists || info.Length > MaxFileBytes) return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (state.Files.TryGetValue(file, out var parsed) && parsed.WriteTime == info.LastWriteTimeUtc && parsed.Length == info.Length) return parsed;
            try
            {
                var text = TextFile.Read(file).Text;
                parsed = new ParsedFile
                {
                    WriteTime = info.LastWriteTimeUtc,
                    Length = info.Length,
                    Text = text,
                    Tree = CSharpSyntaxTree.ParseText(SourceText.From(text), state.ParseOptions, file),
                };
                state.Files[file] = parsed;
                return parsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        CSharpCompilation Build(ProjectInfo project, List<MetadataReference> projectReferences, CancellationToken cancellationToken)
        {
            var state = StateFor(project);
            var trees = new List<SyntaxTree>();
            var wanted = new HashSet<string>(project.SourceFiles, PathUtil.Comparer);
            foreach (var stale in state.Files.Keys.Where(k => !wanted.Contains(k)).ToList()) state.Files.Remove(stale);
            foreach (var file in project.SourceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Parse(state, file) is { } parsed) trees.Add(parsed.Tree);
            }

            if (project.GlobalUsings.Count > 0)
            {
                var text = string.Join("\n", project.GlobalUsings);
                if (state.GlobalUsings is null || state.GlobalUsings.ToString() != text)
                {
                    state.GlobalUsings = CSharpSyntaxTree.ParseText(text, state.ParseOptions, "");
                }

                trees.Add(state.GlobalUsings);
            }

            var references = project.References.Select(MetadataFor).Where(r => r is not null).Select(r => r!).Concat(projectReferences).ToList();
            var inputs = trees.Cast<object>().Concat(references).ToList();
            if (state.Compilation is not null && inputs.SequenceEqual(state.Inputs, ReferenceEqualityComparer.Instance)) return state.Compilation;

            var kind = project.OutputType.ToLowerInvariant() switch
            {
                "exe" => OutputKind.ConsoleApplication,
                "winexe" => OutputKind.WindowsApplication,
                _ => OutputKind.DynamicallyLinkedLibrary,
            };
            var options = new CSharpCompilationOptions(
                kind,
                nullableContextOptions: project.NullableEnabled ? NullableContextOptions.Enable : NullableContextOptions.Disable,
                allowUnsafe: true,
                concurrentBuild: true);
            if (project.IsNetFramework) options = options.WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default);

            state.Compilation = CSharpCompilation.Create(project.AssemblyName, trees, references, options);
            state.Inputs = inputs;
            state.AsReference = state.Compilation.ToMetadataReference();
            return state.Compilation;
        }

        static MetadataReference? MetadataFor(string path)
        {
            try
            {
                var stamp = File.GetLastWriteTimeUtc(path);
                if (Metadata.TryGetValue(path, out var cached) && cached.WriteTime == stamp) return cached.Reference;
                var reference = MetadataReference.CreateFromFile(path);
                Metadata[path] = (stamp, reference);
                return reference;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                return null;
            }
        }

        sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new();

            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }
    }
}
