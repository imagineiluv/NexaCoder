using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools
{
    /// <summary>A deliberately narrow, deterministic same-directory C# class extraction. No model-generated edits.</summary>
    public sealed class MoveSymbolTool : ITool
    {
        public string Name => "move_symbol";
        public string Description => "Extract an existing top-level, non-partial C# class into a NEW .cs file in the same directory. Preserves namespace and using directives; updates a simple classic project's Compile list. Rejects unsupported layouts; never overwrite. Checks visible safe in-tree project metadata only; external, ignored/unreadable or reparse scopes are not proof of ownership. Build/test afterward.";
        public bool IsReadOnly => false;
        public JsonObject Parameters { get; } = Schema.Object(
            ("path", Schema.String("Existing source .cs file containing the class."), true),
            ("symbol", Schema.String("Exact simple class name."), true),
            ("target_path", Schema.String("New .cs file in the same directory."), true));
        public string Summarize(ToolArgs args) => $"move_symbol {args.GetString("symbol")} from {args.GetString("path")} to {args.GetString("target_path")}";

        // Injection keeps the second-write failure regression independent of OS file sharing semantics.
        readonly Action<Stream, byte[]> _write;
        public MoveSymbolTool() : this(WriteBytes) { }
        internal MoveSymbolTool(Action<Stream, byte[]> write) => _write = write;

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            string source = context.ResolvePath(args.RequireString("path")), target = context.ResolvePath(args.RequireString("target_path"));
            string symbol = args.RequireString("symbol");
            ToolResult Refuse(string reason) => ToolResult.Error(reason + " Nothing was changed.");
            if (!context.IsInsideRoot(source) || !context.IsInsideRoot(target) || !PathUtil.IsSafePath(source) || !PathUtil.IsSafePath(target)
                || !PathUtil.Comparer.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(target))
                || !string.Equals(Path.GetExtension(source), ".cs", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetExtension(target), ".cs", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileNameWithoutExtension(target), symbol, StringComparison.Ordinal)
                || !SyntaxFacts.IsValidIdentifier(symbol))
                return Refuse("Give safe repository .cs paths in the same directory and name the new file after the class.");
            if (!File.Exists(source) || File.Exists(target) || Directory.Exists(target)
                || Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target)!).Any(p => string.Equals(Path.GetFileName(p), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase)))
                return Refuse("Source must exist and destination must not exist.");

            try
            {
                var projects = ProjectItems.Nearest(context.Root, source);
                if (projects.Count != 1) return Refuse("Exactly one nearest C# project is required.");
                string project = projects[0];
                foreach (string file in new[] { source, project })
                {
                    if (!PathUtil.IsSafePath(file) || new FileInfo(file).Length > context.Limits.MaxFileBytes)
                        return Refuse("Unsafe or oversized source/project.");
                    var denied = await context.AuthorizeAsync("read", file, $"Inspect {context.Display(file)} before class move", null, cancellationToken);
                    if (denied is not null) return Refuse(denied);
                }
                if (context.Tracker.HasRead(source) && context.Tracker.CheckBeforeWrite(source, context.Display(source)) is { } stale) return Refuse(stale);
                var original = TextFile.Read(source);
                var projectFile = TextFile.Read(project);
                var scope = await ProjectScopeAsync(context, project, projectFile.SourceHash, source, target, cancellationToken);
                if (scope.Error is not null) return Refuse(scope.Error);
                var root = CSharpSyntaxTree.ParseText(original.Text).GetCompilationUnitRoot();
                if (root.ContainsDiagnostics || root.ContainsDirectives || root.AttributeLists.Count > 0
                    || root.Usings.Any(u => u.GlobalKeyword.RawKind != 0)
                    || root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Any(t => t.Modifiers.Any(SyntaxKind.FileKeyword)))
                    return Refuse("Syntax errors, directives, global attributes/usings and file-local types are unsupported.");
                BaseNamespaceDeclarationSyntax? ns = null;
                SyntaxList<MemberDeclarationSyntax> members = root.Members;
                if (members.Count == 1 && members[0] is BaseNamespaceDeclarationSyntax only)
                {
                    ns = only;
                    members = ns.Members;
                }
                if (members.Any(m => m is BaseNamespaceDeclarationSyntax or GlobalStatementSyntax))
                    return Refuse("Multiple/nested namespaces or top-level statements are not supported.");
                var matches = members.OfType<ClassDeclarationSyntax>().Where(c => c.Identifier.ValueText == symbol).ToList();
                if (matches.Count != 1 || matches[0].Modifiers.Any(SyntaxKind.PartialKeyword) || members.Count < 2)
                    return Refuse("Require a unique non-partial top-level class alongside another declaration.");
                var type = matches[0];
                var remaining = members.Remove(type);
                var extracted = SyntaxFactory.SingletonList<MemberDeclarationSyntax>(type);
                var src = (ns is null ? root.WithMembers(remaining) : root.WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(ns.WithMembers(remaining)))).ToFullString();
                var dst = (ns is null ? root.WithMembers(extracted) : root.WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(ns.WithMembers(extracted)))).ToFullString();
                if (CSharpSyntaxTree.ParseText(src).GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)
                    || CSharpSyntaxTree.ParseText(dst).GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                    return Refuse("Extraction would introduce syntax errors.");

                // Keep the two files in the identical directory and project; reject custom compile item evaluation.
                var xml = XDocument.Parse(projectFile.Text).Root!;
                var compile = xml.Descendants().Where(e => e.Name.LocalName == "Compile").ToList();
                // ProjectItems.WithCompile can safely choose a static item group only. A Target (or any
                // other nested evaluation container) can add/remove compile items at build execution time.
                if (xml.Name.LocalName != "Project" ||
                    compile.Any(e => e.Parent?.Name.LocalName != "ItemGroup" || e.Parent.Parent != xml))
                    return Refuse("Dynamic, conditional or nested Compile items are unsupported; require direct Project/ItemGroup/Compile.");
                if (xml.Descendants().Any(e => e.Name.LocalName is "Choose" or "When" or "Otherwise") ||
                    compile.Any(e => e.Attributes().Any(a => a.Name.LocalName != "Include")
                    || e.Ancestors().Any(a => a.Attribute("Condition") is not null) || e.HasElements || e.Attribute("Include") is null
                    || e.Attribute("Include")!.Value.IndexOfAny(new[] {'*','?','$','@','%',';'}) >= 0))
                    return Refuse("Custom, conditional or globbed Compile items are unsupported.");
                bool sdk = xml.Attribute("Sdk") is not null;
                string? updatedProject = null;
                // Imports and Directory.Build files can alter inclusion in ways a simple XML edit cannot establish.
                if (HasDirectoryBuildRules(project))
                    return Refuse("Custom Directory.Build rules are unsupported.");
                if (xml.Descendants().Any(e => e.Name.LocalName == "Import" && e.Attribute("Project")?.Value is not
                    ("$(MSBuildExtensionsPath)\\$(MSBuildToolsVersion)\\Microsoft.Common.props" or "$(MSBuildToolsPath)\\Microsoft.CSharp.targets")))
                    return Refuse("Custom project imports are unsupported.");
                if (sdk)
                {
                    if (compile.Count != 0 || xml.Descendants().Any(e => e.Name.LocalName is "EnableDefaultCompileItems" or "EnableDefaultItems" or "DefaultItemExcludes" or "DefaultExcludesInProjectFolder" or "Import"))
                        return Refuse("Custom SDK compile rules are unsupported.");
                }
                else
                {
                    string include = ProjectItems.Include(project, source);
                    if (!compile.Any(e => string.Equals(e.Attribute("Include")!.Value.Replace('/', '\\'), include, StringComparison.OrdinalIgnoreCase)))
                        return Refuse("Source is not explicitly compiled by the classic project.");
                    updatedProject = ProjectItems.WithCompile(projectFile.Text, project, target);
                    if (updatedProject is not null && !context.Config.Agent.AutoAddToProject) return Refuse("Automatic project item edits are disabled.");
                    if (updatedProject is not null) XDocument.Parse(updatedProject);
                    // A stale explicit target include is already enough, but only for an unconditional literal.
                    if (updatedProject is null && !compile.Any(e => string.Equals(e.Attribute("Include")!.Value.Replace('/', '\\'), ProjectItems.Include(project, target), StringComparison.OrdinalIgnoreCase)))
                        return Refuse("Could not add the destination Compile item.");
                }

                var changes = new List<Change> { new(source, original, src), new(target, null, dst, original.Format) };
                if (updatedProject is not null) changes.Add(new Change(project, projectFile, updatedProject));
                if (context.Previews is { } previews)
                {
                    foreach (var change in changes) previews.Add(new ChangePreview(context.Display(change.Path), change.Before?.Text ?? "", change.After));
                    return ToolResult.Ok("Preview of class extraction; nothing written.");
                }
                foreach (var change in changes)
                {
                    var denied = await context.AuthorizeAsync("edit", change.Path, $"Move {symbol}: {context.Display(change.Path)}",
                        LineDiff.Unified(change.Before?.Text ?? "", change.After, context.Display(change.Path)).Text, cancellationToken);
                    if (denied is not null) return Refuse(denied);
                }
                cancellationToken.ThrowIfCancellationRequested();
                // Also check the unchanged SDK project did not change while approvals were pending.
                if (!ProjectScopeUnchanged(context, scope.Hashes!) || HasDirectoryBuildRules(project))
                    return Refuse("Project scope or build rules changed while awaiting approval.");
                return Commit(changes, context, symbol);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or ArgumentException or InvalidOperationException)
            {
                return Refuse(ex.Message);
            }
        }

        const int MaxScannedFiles = 200000;
        const int MaxProjectFiles = 256;

        // A linked source may be compiled by a different project, even under another directory.
        // Inspect only visible safe in-tree project metadata; do not read all C# files or compile every project.
        // The FileWalker excludes external/reparse/tool directories; ignored names can cause refusal, but
        // these checks do not certify ownership in unenumerable ignored/unreadable or external build scopes.
        static List<string> ProjectPaths(ToolContext context)
        {
            var files = context.Walker.EnumerateFiles(context.Root).Take(MaxScannedFiles + 1).ToList();
            if (files.Count > MaxScannedFiles) throw new IOException("Repository discovery limit exceeded; project ownership could not be established.");
            if (context.Walker.UnreadableUnder(context.Root).Count != 0)
                throw new IOException("Unreadable repository directories; project ownership could not be established.");
            var skipped = context.Walker.EnumerateSkipped(context.Root).Take(MaxScannedFiles + 1).ToList();
            if (skipped.Count > MaxScannedFiles) throw new IOException("Ignored file discovery limit exceeded; project ownership could not be established.");
            // Do not open ignored project files. Their mere presence means visible project ownership is unverified.
            if (skipped.Any(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Ignored project metadata exists; linked project ownership could not be established without manual review.");
            var projects = files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
            if (projects.Count > MaxProjectFiles) throw new IOException("Project discovery limit exceeded; project ownership could not be established.");
            return projects;
        }

        static async Task<(Dictionary<string, string?>? Hashes, string? Error)> ProjectScopeAsync(
            ToolContext context, string owner, string? ownerHash, string source, string target, CancellationToken token)
        {
            var paths = ProjectPaths(context);
            if (!paths.Contains(owner, PathUtil.Comparer) || ownerHash is null || ownerHash == BackupStore.Unreadable)
                return (null, "The owner project was not found in visible repository project discovery.");
            var hashes = new Dictionary<string, string?>(PathUtil.Comparer) { [owner] = ownerHash };
            foreach (var path in paths.Where(p => !PathUtil.Comparer.Equals(p, owner)))
            {
                token.ThrowIfCancellationRequested();
                var display = context.Display(path);
                if (!PathUtil.IsSafePath(path) || new FileInfo(path).Length > context.Limits.MaxFileBytes)
                    return (null, "Unsafe or oversized project metadata: " + display);
                var denied = await context.AuthorizeAsync("read", path, $"Check {display} for linked source ownership", null, token);
                if (denied is not null) return (null, "Project ownership is unverified: " + display + ". " + denied);
                var file = TextFile.Read(path);
                var root = XDocument.Parse(file.Text).Root!;
                bool sdk = root.Attribute("Sdk") is not null || root.Descendants().Any(e => e.Name.LocalName == "Sdk" || e.Attribute("Sdk") is not null);
                if (sdk && PathUtil.IsUnder(Path.GetDirectoryName(path)!, source))
                    return (null, "Another SDK project may compile this source: " + display);
                if (HasDirectoryBuildRules(path) || root.Descendants().Any(e => e.Name.LocalName == "Import" && e.Attribute("Project")?.Value is not
                    ("$(MSBuildExtensionsPath)\\$(MSBuildToolsVersion)\\Microsoft.Common.props" or "$(MSBuildToolsPath)\\Microsoft.CSharp.targets")))
                    return (null, "Project ownership cannot be established through custom build rules in " + display);
                foreach (var item in root.Descendants().Where(e => e.Name.LocalName == "Compile" && e.Attribute("Include") is not null))
                {
                    // Include may be conditional; do not guess configuration or expansion.
                    var include = item.Attribute("Include")!.Value;
                    if (include.IndexOfAny(new[] { '*', '?', '$', '@', '%', ';' }) >= 0)
                        return (null, "Ambiguous Compile inclusion in " + display + "; linked ownership is unverified.");
                    var linked = PathUtil.Normalize(Path.Combine(Path.GetDirectoryName(path)!, include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
                    if (PathUtil.Comparer.Equals(linked, source) || PathUtil.Comparer.Equals(linked, target))
                        return (null, "Another project compiles or may compile the source/destination: " + display + ". Move it manually with all linked project items updated.");
                }
                if (file.SourceHash is null || file.SourceHash == BackupStore.Unreadable)
                    return (null, "Cannot fingerprint project metadata: " + display);
                hashes.Add(path, file.SourceHash);
            }
            return (hashes, null);
        }

        static bool ProjectScopeUnchanged(ToolContext context, Dictionary<string, string?> hashes)
        {
            var paths = ProjectPaths(context);
            return paths.Count == hashes.Count && paths.All(p => hashes.TryGetValue(p, out var hash) &&
                PathUtil.IsSafePath(p) && BackupStore.Hash(p) == hash && !HasDirectoryBuildRules(p));
        }

        // MSBuild searches above the project all the way to the volume root, not just the agent root.
        // Inspect only the two exact path entries, never their contents. GetAttributes throws on access errors;
        // only a missing file is treated as absent, so an uninspectable ancestor fails closed.
        static bool HasDirectoryBuildRules(string project)
        {
            for (var dir = Path.GetDirectoryName(project); dir is not null; dir = Path.GetDirectoryName(dir))
            {
                foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
                {
                    try
                    {
                        File.GetAttributes(Path.Combine(dir, name));
                        return true;
                    }
                    catch (FileNotFoundException) { }
                }
            }
            return false;
        }

        sealed class Change
        {
            public string Path { get; }
            public TextFileContent? Before { get; }
            public string After { get; }
            public byte[] Bytes { get; }
            public byte[]? Original { get; set; }
            public FileStream? Handle { get; set; }
            public bool Touched { get; set; }
            public Change(string path, TextFileContent? before, string after, TextFileFormat? format = null)
            {
                Path = path;
                Before = before;
                After = after;
                format ??= before!.Format;
                var encoding = (Encoding)format.Encoding.Clone();
                encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
                Bytes = (format.Bom ? encoding.GetPreamble() : Array.Empty<byte>())
                    .Concat(encoding.GetBytes(after.Replace("\n", format.NewLine))).ToArray();
            }
        }

        ToolResult Commit(List<Change> changes, ToolContext context, string symbol)
        {
            int initialCount = context.Backups.Count;
            try
            {
                // Lock and validate every existing file before creating any destination.
                foreach (var c in changes.Where(c => c.Before is not null))
                {
                    if (!PathUtil.IsSafePath(c.Path)) throw new IOException("Unsafe path.");
                    c.Handle = new FileStream(c.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    using var copy = new MemoryStream();
                    c.Handle.CopyTo(copy);
                    c.Original = copy.ToArray();
                    if (BackupStore.HashBytes(c.Original) != c.Before!.SourceHash)
                        throw new IOException("File changed while awaiting approval.");
                }
                foreach (var c in changes.Where(c => c.Before is null))
                {
                    if (!PathUtil.IsSafePath(c.Path)) throw new IOException("Unsafe destination.");
                    c.Handle = new FileStream(c.Path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    c.Touched = true;
                }
                // Record backups before changing any existing content.
                foreach (var c in changes) context.Backups.SaveObserved(c.Path, c.Original);
                foreach (var c in changes)
                {
                    c.Touched = true;
                    _write(c.Handle!, c.Bytes);
                }
                foreach (var c in changes)
                {
                    var hash = BackupStore.HashBytes(c.Bytes);
                    context.Backups.Written(c.Path, hash);
                    context.Tracker.Forget(c.Path);
                }
                foreach (var c in changes) context.Permissions.RecordFileWrite(context.Display(c.Path), true);
                return ToolResult.Ok($"Moved {symbol} into {context.Display(changes[1].Path)}; {changes.Count} file(s) changed. Build and test to verify compilation and behavior.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                var failed = new List<string>();
                foreach (var c in changes.Where(c => c.Touched))
                {
                    try
                    {
                        if (c.Original is not null) WriteBytes(c.Handle!, c.Original);
                        else
                        {
                            c.Handle!.Dispose();
                            c.Handle = null;
                            if (!PathUtil.IsSafePath(c.Path)) throw new IOException("Unsafe rollback destination.");
                            File.Delete(c.Path);
                        }
                        context.Tracker.Forget(c.Path);
                    }
                    catch (Exception restore) when (restore is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        failed.Add(context.Display(c.Path));
                    }
                }
                if (failed.Count == 0) context.Backups.RemoveAfter(initialCount);
                foreach (var c in changes.Where(c => c.Touched))
                    context.Permissions.RecordExecution(new PermissionRequest("edit", context.Display(c.Path), "", null));
                return ToolResult.Error(failed.Count == 0 ? $"Move failed: {ex.Message}. All changes rolled back."
                    : $"Move failed: {ex.Message}. Rollback incomplete for {string.Join(", ", failed)}. Inspect backups before proceeding.");
            }
            finally
            {
                foreach (var c in changes) c.Handle?.Dispose();
            }
        }

        static void WriteBytes(Stream stream, byte[] bytes)
        {
            stream.Position = 0;
            stream.Write(bytes, 0, bytes.Length);
            stream.SetLength(bytes.Length);
            stream.Flush();
        }
    }
}
