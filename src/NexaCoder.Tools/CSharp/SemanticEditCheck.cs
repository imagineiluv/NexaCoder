using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.Operations;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// Compiles the project in memory after an edit and reports the errors the edit added to that file, so a call to a
    /// member that does not exist comes back at once instead of with the build at the end of the turn.
    /// Reports confirmed errors separately from incomplete project context and reliable partial diagnostics.
    /// </summary>
    public sealed class SemanticEditCheck
    {
        const int MaxShown = 5;
        const int MaxErrorsBefore = 10;
        const int MaxSlowRuns = 2;

        readonly SemanticWorkspace _workspace;
        int _slowRuns;
        int _slowXamlRuns;

        public SemanticEditCheck(SemanticWorkspace workspace) => _workspace = workspace;

        /// <summary>A check that takes longer is given up; after two of them the check stays off for the session.</summary>
        public TimeSpan TimeLimit { get; set; } = HintTime.Seconds(15);

        /// <summary>
        /// The new errors of a file just written, as text for the model, or null when there are none or the check could
        /// not tell. <paramref name="before"/> is the old text, null for a new file. Use AnalyzeAsync to distinguish incomplete evidence.
        /// </summary>
        /// <param name="updated">The new text when it is not written yet; null: the file has it.</param>
        /// <param name="isNew">Whether a file was created by this request; null: not known.</param>
        public async Task<string?> RunAsync(string root, FileWalker walker, string file, string? before, CancellationToken cancellationToken, string? updated = null, Func<string, bool>? isNew = null)
            => (await AnalyzeAsync(root, walker, file, before, cancellationToken, updated, isNew).ConfigureAwait(false)).Errors;

        public sealed record Result(string? Errors, string? Incomplete, string? Advisory = null, bool StateAssignmentError = false)
        {
            // A synthetic loose-file workspace can support text-location voting, not a compile verdict.
            public bool LooseSourceOnly { get; init; }
        }

        /// <summary>Preserves the distinction between confirmed errors, partial diagnostics and incomplete evidence.</summary>
        public async Task<Result> AnalyzeAsync(string root, FileWalker walker, string file, string? before, CancellationToken cancellationToken, string? updated = null, Func<string, bool>? isNew = null, Func<string, bool>? canReadSource = null)
        {
            if (_slowRuns >= MaxSlowRuns) return new Result(null, "the semantic check is suspended after repeated timeouts");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                var result = await _workspace.UseAsync(root, walker, snapshot => Check(snapshot, root, file, before, updated, isNew, canReadSource), limit.Token).ConfigureAwait(false);
                _slowRuns = 0;
                return result;
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowRuns++;
                return new Result(null, "the semantic check timed out");
            }
            catch (Exception)
            {
                return new Result(null, "the in-memory compilation could not be evaluated");
            }
        }

        /// <summary>
        /// The new text of a file that is about to be written, with the using directives it lacks: those of types that only one
        /// namespace has, and that make no new error. Never throws; when it cannot tell, the text stays as it is.
        /// </summary>
        public Task<(string Text, IReadOnlyList<string> Added)> AddUsingsAsync(string root, FileWalker walker, string file, string? before, string updated, CancellationToken cancellationToken) =>
            CompletedAsync(root, walker, snapshot => AddUsings(snapshot, file, before, updated), updated, cancellationToken);

        /// <summary>The text of a window that is about to be written as a whole, with the fields of the controls that it makes and does not declare (see ControlFields). Never throws.</summary>
        public Task<(string Text, IReadOnlyList<string> Added)> DeclareControlsAsync(string root, FileWalker walker, string file, string updated, CancellationToken cancellationToken) =>
            CompletedAsync(root, walker, snapshot => DeclareControls(snapshot, file, updated), updated, cancellationToken);

        /// <summary>The new text of a designer file, with the lines that make a new control and put it on the window (see DesignerGaps.Complete). Never throws.</summary>
        /// <param name="original">The file before the request.</param>
        public Task<(string Text, IReadOnlyList<(int Line, string Name, string Code)> Added)> MakeControlsAsync(string root, FileWalker walker, string file, string original, string updated, CancellationToken cancellationToken) =>
            CompletedAsync(root, walker, snapshot =>
            {
                if (Without(snapshot, file) is not { } rest) return (updated, Array.Empty<(int, string, string)>());
                var tree = CSharpSyntaxTree.ParseText(SourceText.From(updated), rest.Options, file, snapshot.CancellationToken);
                return DesignerGaps.Complete(rest.Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree), updated, original, snapshot.CancellationToken);
            }, updated, cancellationToken);

        /// <summary>The new text of a file, with fields for the parameters of a constructor that other methods use (see KeptParameters). Never throws.</summary>
        public Task<(string Text, IReadOnlyList<(int Line, string Name, string Code)> Added)> KeepParametersAsync(string root, FileWalker walker, string file, string updated, CancellationToken cancellationToken) =>
            CompletedAsync(root, walker, snapshot =>
            {
                if (Without(snapshot, file) is not { } rest) return (updated, Array.Empty<(int, string, string)>());
                var tree = CSharpSyntaxTree.ParseText(SourceText.From(updated), rest.Options, file, snapshot.CancellationToken);
                return KeptParameters.Keep(rest.Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree), updated, snapshot.CancellationToken);
            }, updated, cancellationToken);

        async Task<(string Text, IReadOnlyList<T> Added)> CompletedAsync<T>(string root, FileWalker walker, Func<SemanticWorkspace.Snapshot, (string, IReadOnlyList<T>)> complete, string updated, CancellationToken cancellationToken)
        {
            var none = (updated, (IReadOnlyList<T>)Array.Empty<T>());
            if (_slowRuns >= MaxSlowRuns) return none;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, complete, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowRuns++;
                return none;
            }
            catch (Exception)
            {
                return none;
            }
        }

        /// <summary>
        /// The names of a WPF file just written that lead nowhere when the program runs, as lines for the model; null when there are none, or it cannot tell.
        /// Never throws.
        /// </summary>
        /// <param name="only">Not null: only bindings to these names, whatever the file had before.</param>
        public async Task<string?> XamlNamesAsync(string root, FileWalker walker, string file, string? before, CancellationToken cancellationToken, IReadOnlyCollection<string>? only = null)
        {
            if (_slowXamlRuns >= MaxSlowRuns) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, snapshot => XamlNames.Check(snapshot, root, file, before, TextFile.Read(file).Text, only), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowXamlRuns++; // the check of C# goes on
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The text of a XAML file that is about to be written, with its xmlns declarations put right (see XamlSpaces); null when there is nothing to do. Never throws.</summary>
        internal async Task<(string Text, string What)?> XamlSpacesAsync(string root, FileWalker walker, string file, string? before, string text, CancellationToken cancellationToken)
        {
            if (_slowXamlRuns >= MaxSlowRuns) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, snapshot =>
                {
                    var project = snapshot.Projects.Where(p => PathUtil.IsUnder(p.Directory, file)).OrderByDescending(p => p.Directory.Length).FirstOrDefault();
                    return XamlSpaces.Repair(text, before, project is not null && XamlNames.IsWpf(project), type => project is null ? null : XamlSpaces.SpaceOf(snapshot, project, type));
                }, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowXamlRuns++;
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The lines of a file just written that still depend on the language of the PC, where the request made the rest independent of it (see CultureLeft). Never throws.</summary>
        /// <param name="original">The file before the request, empty for a new one.</param>
        public Task<string?> CultureLeftAsync(string root, FileWalker walker, string file, string original, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, (model, token) => CultureLeft.Find(model, original, token), cancellationToken);

        /// <summary>Objects that a file just written makes a text of, and that have none (see ObjectAsText). Never throws.</summary>
        /// <param name="before">The file before the change, empty for a new one.</param>
        public Task<string?> ObjectAsTextAsync(string root, FileWalker walker, string file, string before, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, (model, token) => ObjectAsText.Find(model, before, token), cancellationToken);

        /// <summary>The same for all files a request changed, for the review before the end.</summary>
        public Task<string?> ObjectsAsTextAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => ObjectAsTextAsync(context.Root, context.Walker, file, before, cancellationToken));

        /// <summary>For the review of a request that says that nothing may change when it fails: code that changes something and can throw after it (see HalfWay). Never throws.</summary>
        public Task<string?> HalfWayAsync(ToolContext context, string request, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            !HalfWay.IsAsked(request) ? Task.FromResult<string?>(null)
                : InAsync(context, files, (file, before) => AskAsync(context.Root, context.Walker, file, (model, token) => HalfWay.Find(model, before, token), cancellationToken));

        /// <summary>A cast in a file just written from an interface back to its class (see CastBack). Never throws.</summary>
        /// <param name="before">The file before the change, empty for a new one.</param>
        public Task<string?> CastBackAsync(string root, FileWalker walker, string file, string before, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, (model, token) => CastBack.Find(model, before, token), cancellationToken);

        /// <summary>The same for all files a request changed, for the review before the end.</summary>
        public Task<string?> CastsBackAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => CastBackAsync(context.Root, context.Walker, file, before, cancellationToken));

        /// <summary>A property change in a file just written that is told with the wrong name (see RaisedName). Never throws.</summary>
        /// <param name="before">The file before the change, empty for a new one.</param>
        public Task<string?> RaisedNameAsync(string root, FileWalker walker, string file, string before, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, (model, token) => RaisedName.Find(model, before, token), cancellationToken);

        /// <summary>The same for all files a request changed, for the review before the end.</summary>
        public Task<string?> RaisedNamesAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => RaisedNameAsync(context.Root, context.Walker, file, before, cancellationToken));

        /// <summary>For the review: a class that the request tells to take something out of, and that the changed code never does it for (see TakenOut). Never throws.</summary>
        public async Task<string?> NotTakenOutAsync(ToolContext context, string request, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            var found = new List<string>();
            foreach (var (type, words) in TakenOut.Names(request))
            {
                string? missing = null;
                foreach (var file in files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target) && context.IsInsideRoot(f.Target) && !CodingAgent.IsTestFile(context.Display(f.Target))))
                {
                    var said = await AskAsync(context.Root, context.Walker, file.Target, (model, token) => TakenOut.Look(model, type, context.Display, token), cancellationToken).ConfigureAwait(false);
                    if (said is null || missing is { Length: 0 }) continue;
                    if (said.Length == 0 || missing is null || said.Length > missing.Length) missing = said;
                }

                if (missing is { Length: > 0 }) found.Add($"The request says \"{words}\", and the changed code takes nothing out of {type}. {missing}");
            }

            return found.Count == 0 ? null : string.Join("\n", found);
        }

        /// <summary>For the review: methods that the request added and that nothing calls (see NeverCalled). Never throws.</summary>
        public Task<string?> NeverCalledAsync(ToolContext context, string request, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => before.Length == 0 ? Task.FromResult<string?>(null)
                : AskAsync(context.Root, context.Walker, file, (model, token) => NeverCalled.Find(model, request, before, context.Walker.EnumerateFiles(context.Root), token), cancellationToken));

        /// <summary>The C# version of the project that a file belongs to; null when there is none or it cannot be told. Never throws.</summary>
        public async Task<LanguageVersion?> LanguageVersionAsync(string root, FileWalker walker, string file, CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, snapshot => snapshot.Projects.Where(p => PathUtil.IsUnder(p.Directory, file)).OrderByDescending(p => p.Directory.Length).FirstOrDefault() is { } project
                    ? SemanticWorkspace.LanguageVersionOf(project) : (LanguageVersion?)null, limit.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <summary>DataBoundItem in a file just written, of a grid that has no DataSource (see UnboundRow). Never throws.</summary>
        /// <param name="before">The file before the change, empty for a new one.</param>
        public Task<string?> UnboundRowAsync(string root, FileWalker walker, string file, string before, CancellationToken cancellationToken) =>
            !UnboundRow.MayHave(TextFile.Read(file).Text) ? Task.FromResult<string?>(null)
                : AskAsync(root, walker, file, (model, token) => UnboundRow.Find(model, before, token), cancellationToken);

        /// <summary>The same for all files a request changed, for the review before the end.</summary>
        public Task<string?> UnboundRowsAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => UnboundRowAsync(context.Root, context.Walker, file, before, cancellationToken));

        /// <summary>A decimal in a file just written that loses digits the request says nothing about (see UnaskedDigits). Never throws.</summary>
        /// <param name="before">The file before the change, empty for a new one.</param>
        public Task<string?> UnaskedDigitsAsync(string root, FileWalker walker, string request, string file, string before, CancellationToken cancellationToken) =>
            UnaskedDigits.IsAsked(request) || CodingAgent.IsTestFile(PathUtil.Relative(root, file)) ? Task.FromResult<string?>(null)
                : AskAsync(root, walker, file, (model, token) => UnaskedDigits.Find(model, request, before, token), cancellationToken);

        /// <summary>The same for all files a request changed, for the review before the end.</summary>
        public Task<string?> UnaskedDigitsAsync(ToolContext context, string request, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => UnaskedDigitsAsync(context.Root, context.Walker, request, file, before, cancellationToken));

        /// <summary>Code in a file just written that has only a comment in it (see EmptyBody). Never throws.</summary>
        /// <param name="before">The file before the change, empty for a new one.</param>
        public Task<string?> EmptyBodyAsync(string root, FileWalker walker, string file, string before, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, (model, token) => EmptyBody.Find(model, before, token), cancellationToken);

        /// <summary>The same for all files a request changed, for the review before the end.</summary>
        public Task<string?> EmptyBodiesAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => EmptyBodyAsync(context.Root, context.Walker, file, before, cancellationToken));

        /// <summary>For the review: a filter of a list that is not asked again when what it looks for changes (see FilterRefresh). Never throws.</summary>
        public Task<string?> FilterRefreshAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => AskAsync(context.Root, context.Walker, file, (model, token) => FilterRefresh.Find(model, before, token), cancellationToken));

        /// <summary>For the review: properties that a window shows now, and that change without telling it (see SilentProperty). Never throws.</summary>
        public async Task<string?> SilentPropertiesAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var asked = new List<string>();
            try
            {
                var now = files.Where(f => f.Exists && context.IsInsideRoot(f.Target) && !CodingAgent.IsTestFile(context.Display(f.Target))).ToList();
                foreach (var file in now.Where(f => XamlNames.IsXaml(f.Target)))
                {
                    var shown = SilentProperty.Bound(TextFile.Read(file.Target).Text);
                    shown.ExceptWith(SilentProperty.Bound(Before(file)));
                    names.UnionWith(shown);
                    if (File.Exists(file.Target + ".cs")) asked.Add(file.Target + ".cs");
                }

                var computed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in now.Where(f => SyntaxChecker.IsCSharp(f.Target)))
                {
                    var added = SilentProperty.Computed(TextFile.Read(file.Target).Text);
                    added.ExceptWith(SilentProperty.Computed(Before(file)));
                    computed.UnionWith(added);
                    asked.Add(file.Target);
                }

                if (computed.Count > 0) names.UnionWith(context.Walker.EnumerateFiles(context.Root).Where(XamlNames.IsXaml).SelectMany(p => SilentProperty.Bound(TextFile.Read(p).Text)).Where(computed.Contains).ToList());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null; // only a hint
            }

            if (names.Count == 0) return null;
            var found = new List<string>();
            foreach (var file in asked.Distinct(PathUtil.Comparer))
            {
                if (await AskAsync(context.Root, context.Walker, file, (model, token) => SilentProperty.Find(model, names, context.Display, token), cancellationToken).ConfigureAwait(false) is { } text) found.AddRange(text.Split('\n'));
            }

            return found.Count == 0 ? null : string.Join("\n", found.Distinct());

            static string Before(ChangedFile file) => file.Original is null || !File.Exists(file.Original) ? "" : TextFile.Read(file.Original).Text;
        }

        /// <summary>For the review: keys that changed code tells apart, and that are one where they are looked up (see KeyComparer). Never throws.</summary>
        public Task<string?> OtherComparerAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken) =>
            InAsync(context, files, (file, before) => AskAsync(context.Root, context.Walker, file, (model, token) => KeyComparer.Find(model, before, token), cancellationToken));

        /// <summary>What a check finds in the changed C# files that are no tests, given the path of one and what it was before.</summary>
        static async Task<string?> InAsync(ToolContext context, IReadOnlyList<ChangedFile> files, Func<string, string, Task<string?>> check)
        {
            var found = new List<string>();
            try
            {
                foreach (var file in files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target) && context.IsInsideRoot(f.Target) && !CodingAgent.IsTestFile(context.Display(f.Target))))
                {
                    var before = file.Original is null || !File.Exists(file.Original) ? "" : TextFile.Read(file.Original).Text;
                    if (await check(file.Target, before).ConfigureAwait(false) is { } text) found.Add($"{context.Display(file.Target)}, {text}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only a hint.
            }

            return found.Count == 0 ? null : string.Join("\n", found);
        }

        /// <summary>The members of a new interface in a file just written that the class it is named after has in another form (see InterfaceGaps). Never throws.</summary>
        public Task<string?> NewInterfaceAsync(string root, FileWalker walker, string file, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, InterfaceGaps.OfNew, cancellationToken);

        /// <summary>What is left half done in the window of a file just written (see DesignerGaps). Never throws.</summary>
        /// <param name="original">A file before the request: null when the request did not change it, empty for a new one.</param>
        public Task<string?> DesignerGapsAsync(string root, FileWalker walker, string file, Func<string, string?> original, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, (model, token) => DesignerGaps.Find(model, original, token), cancellationToken);

        /// <summary>The same for all files a request changed, for the review before the end and for the result of a build.</summary>
        public async Task<string?> DesignerGapsAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            string? Original(string path) => files.FirstOrDefault(f => PathUtil.Comparer.Equals(f.Target, path)) is not { } file ? null
                : file.Original is null || !File.Exists(file.Original) ? "" : TextFile.Read(file.Original).Text;
            var found = new List<string>();
            try
            {
                foreach (var file in files.Where(f => SyntaxChecker.IsCSharp(f.Target) && f.Exists && context.IsInsideRoot(f.Target) && DesignerGaps.MayHave(TextFile.Read(f.Target).Text)))
                {
                    if (await DesignerGapsAsync(context.Root, context.Walker, file.Target, Original, cancellationToken).ConfigureAwait(false) is { } gaps && !found.Contains(gaps)) found.Add(gaps);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only a hint.
            }

            return found.Count == 0 ? null : string.Join("\n", found);
        }

        /// <summary>Whether a file has no compile error at all; false also when it cannot tell. Never throws.</summary>
        public async Task<bool> CompilesAsync(string root, FileWalker walker, string file, CancellationToken cancellationToken)
        {
            var evidence = await AnalyzeAsync(root, walker, file, null, cancellationToken).ConfigureAwait(false);
            return evidence.Errors is null && evidence.Advisory is null && evidence.Incomplete is null;
        }

        /// <summary>What the compiler says about each changed C# file (see CompileState). Never throws.</summary>
        public async Task<List<CompiledFile>> CompileStatesAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            const int MaxFiles = 6;
            var states = new List<CompiledFile>();
            foreach (var file in files.Where(f => f.Exists && SyntaxChecker.IsCSharp(f.Target) && context.IsInsideRoot(f.Target)))
            {
                var name = context.Display(file.Target);
                var codes = states.Count >= MaxFiles || !await CompilesAsync(context.Root, context.Walker, file.Target, cancellationToken).ConfigureAwait(false) ? null : await AskAsync(context.Root, context.Walker, file.Target, (model, token) =>
                    Errors(model, token).Count > 0 ? null : string.Join(" ", model.GetDiagnostics(null, token).Select(d => d.Id).Distinct()), cancellationToken).ConfigureAwait(false);
                var errors = codes is not null || states.Count >= MaxFiles ? null : await RunAsync(context.Root, context.Walker, file.Target, null, cancellationToken).ConfigureAwait(false);
                states.Add(new CompiledFile(name, codes is not null, errors, codes is null ? Array.Empty<string>() : codes.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)));
            }

            return states;
        }

        Task<string?> AskAsync(string root, FileWalker walker, string file, Func<SemanticModel, CancellationToken, string?> ask, CancellationToken cancellationToken) =>
            AskAsync(root, walker, file, (_, model, token) => ask(model, token), cancellationToken);

        async Task<string?> AskAsync(string root, FileWalker walker, string file, Func<SemanticWorkspace.Snapshot, SemanticModel, CancellationToken, string?> ask, CancellationToken cancellationToken)
        {
            if (_slowRuns >= MaxSlowRuns) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, snapshot =>
                {
                    if (snapshot.ProjectsContaining(file).FirstOrDefault() is not { } project) return null;
                    var compilation = snapshot.Compile(project);
                    return compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file)) is { } tree
                        ? ask(snapshot, compilation.GetSemanticModel(tree), snapshot.CancellationToken) : null;
                }, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowRuns++;
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// What the changes of a request leave wrong in XAML: names in the files that changed, and bindings elsewhere to a property that the code
        /// had before and has no more. Null when there is nothing.
        /// </summary>
        public async Task<string?> XamlAfterAsync(ToolContext context, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            const int MaxOthers = 200;
            string? Old(ChangedFile f) => f.Original is null || !File.Exists(f.Original) ? null : TextFile.Read(f.Original).Text;
            var found = new List<string>();
            try
            {
                var changed = files.Where(f => XamlNames.IsXaml(f.Target) && f.Exists).ToList();
                foreach (var file in changed)
                {
                    if (await XamlNamesAsync(context.Root, context.Walker, file.Target, Old(file), cancellationToken).ConfigureAwait(false) is { } names) found.Add(context.Display(file.Target) + "\n" + names);
                }

                var gone = new HashSet<string>(files.Where(f => SyntaxChecker.IsCSharp(f.Target)).SelectMany(f => Properties(Old(f)).Except(Properties(f.Exists ? TextFile.Read(f.Target).Text : null))), StringComparer.Ordinal);
                if (gone.Count > 0)
                {
                    foreach (var path in context.Walker.EnumerateFiles(context.Root).Where(XamlNames.IsXaml).Where(p => !changed.Any(c => PathUtil.Comparer.Equals(c.Target, p))).Take(MaxOthers))
                    {
                        var text = TextFile.Read(path).Text;
                        if (!gone.Any(n => text.IndexOf(n, StringComparison.Ordinal) >= 0)) continue;
                        if (await XamlNamesAsync(context.Root, context.Walker, path, null, cancellationToken, gone).ConfigureAwait(false) is { } names) found.Add(context.Display(path) + "\n" + names);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Only a hint.
            }

            return found.Count == 0 ? null : "The build does not check this in XAML, but it does not work when the program runs:\n" + string.Join("\n", found);
        }

        static IEnumerable<string> Properties(string? code) =>
            code is null ? Enumerable.Empty<string>() : CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes().OfType<PropertyDeclarationSyntax>().Select(p => p.Identifier.ValueText);

        /// <summary>The calls that were refused because another file uses what they remove: sent again, they are meant.</summary>
        internal HashSet<string> Refused { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Which of these declarations of a file other files use, and where. A declaration that another file has too is left out: it was moved
        /// there. Empty when it cannot tell. Never throws.
        /// </summary>
        internal async Task<IReadOnlyList<(CodeSymbol Symbol, IReadOnlyList<ReferenceHit> Hits)>> UsesElsewhereAsync(string root, FileWalker walker, string file, IReadOnlyList<CodeSymbol> declarations, CancellationToken cancellationToken)
        {
            var none = Array.Empty<(CodeSymbol, IReadOnlyList<ReferenceHit>)>();
            if (_slowRuns >= MaxSlowRuns) return none;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, snapshot => UsesElsewhere(snapshot, file, declarations), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowRuns++;
                return none;
            }
            catch (Exception)
            {
                return none;
            }
        }

        /// <summary>The calls in other files that give one of these methods a number of arguments which it would not take any more. Empty when it cannot tell. Never throws.</summary>
        /// <param name="takes">Whether the new form of a method, or an overload, takes this many arguments.</param>
        internal async Task<IReadOnlyList<(CodeSymbol Symbol, IReadOnlyList<ReferenceHit> Hits)>> CallsElsewhereAsync(string root, FileWalker walker, string file, IReadOnlyList<CodeSymbol> methods, Func<CodeSymbol, int, bool> takes, CancellationToken cancellationToken)
        {
            var none = Array.Empty<(CodeSymbol, IReadOnlyList<ReferenceHit>)>();
            if (_slowRuns >= MaxSlowRuns) return none;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeLimit);
            try
            {
                return await _workspace.UseAsync(root, walker, snapshot => UsesElsewhere(snapshot, file, methods)
                    .Select(u => (u.Item1, (IReadOnlyList<ReferenceHit>)u.Item2.Where(h => Given(snapshot, h) is { } given && !takes(u.Item1, given)).ToList()))
                    .Where(u => u.Item2.Count > 0).ToList(), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _slowRuns++;
                return none;
            }
            catch (Exception)
            {
                return none;
            }
        }

        /// <summary>How many arguments the call at this place gives; null when the name is not called there.</summary>
        static int? Given(SemanticWorkspace.Snapshot snapshot, ReferenceHit hit)
        {
            var tree = snapshot.ProjectsContaining(hit.File).Select(snapshot.Compile).SelectMany(c => c.SyntaxTrees).FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, hit.File));
            if (tree is null || hit.Line > tree.GetText(snapshot.CancellationToken).Lines.Count) return null;
            var at = tree.GetRoot(snapshot.CancellationToken).FindToken(tree.GetText(snapshot.CancellationToken).Lines[hit.Line - 1].Start + Math.Max(0, hit.Column - 1));
            foreach (var node in at.Parent?.AncestorsAndSelf() ?? Enumerable.Empty<SyntaxNode>())
            {
                if (node is InvocationExpressionSyntax call) return call.Expression.Span.Contains(at.Span) ? call.ArgumentList.Arguments.Count : null;
                if (node is BaseObjectCreationExpressionSyntax made) return made.ArgumentList is null || !made.ArgumentList.Span.Contains(at.Span) ? made.ArgumentList?.Arguments.Count ?? 0 : null;
                if (node is ArgumentSyntax or StatementSyntax or MemberDeclarationSyntax) return null;
            }

            return null;
        }

        static IReadOnlyList<(CodeSymbol, IReadOnlyList<ReferenceHit>)> UsesElsewhere(SemanticWorkspace.Snapshot snapshot, string file, IReadOnlyList<CodeSymbol> declarations)
        {
            const int MaxDeclarations = 10, MaxHits = 20;
            var found = new List<(CodeSymbol, IReadOnlyList<ReferenceHit>)>();
            if (snapshot.ProjectsContaining(file).FirstOrDefault() is not { } project) return found;
            var compilation = snapshot.Compile(project);
            if (compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file)) is not { } tree) return found;
            var model = compilation.GetSemanticModel(tree);
            foreach (var declaration in declarations.Take(MaxDeclarations))
            {
                var target = Enumerable.Range(declaration.StartLine, declaration.EndLine - declaration.StartLine + 1)
                    .SelectMany(line => ReferenceFinder.SymbolsAt(model, line, null, declaration.Name, out _, snapshot.CancellationToken))
                    .FirstOrDefault(s => s.Name == declaration.Name && s.Locations.Any(l => l.SourceTree == tree) || declaration.Kind == "ctor" && s is IMethodSymbol { MethodKind: MethodKind.Constructor });
                if (target is null) continue;
                bool moved = declaration.Kind != "ctor" && compilation.GetSymbolsWithName(target.Name, SymbolFilter.TypeAndMember, snapshot.CancellationToken)
                    .Any(s => s.Kind == target.Kind && s.ContainingType?.TypeKind != TypeKind.Interface && !SymbolEqualityComparer.Default.Equals(s, target) && s.Locations.Any(l => l.SourceTree is not null && l.SourceTree != tree));
                if (moved) continue;
                var hits = ReferenceFinder.Find(snapshot, new[] { target }, MaxHits).References.Where(h => !h.Candidate && !PathUtil.Comparer.Equals(h.File, file)).ToList();
                if (hits.Count > 0) found.Add((declaration, hits));
            }

            return found;
        }

        /// <summary>The project of a file without that file, for a new text of it.</summary>
        static (CSharpCompilation Compilation, CSharpParseOptions Options)? Without(SemanticWorkspace.Snapshot snapshot, string file)
        {
            // A new file is in no project yet: the nearest one above it.
            var projects = snapshot.ProjectsContaining(file);
            if (projects.Count > 1) return null; // do not auto-edit a linked source based on only one context
            var project = projects.FirstOrDefault()
                ?? snapshot.Projects.Where(p => PathUtil.IsUnder(p.Directory, file)).OrderByDescending(p => p.Directory.Length).FirstOrDefault();
            if (project is null || !IsComplete(snapshot, project)) return null;
            var compilation = snapshot.Compile(project);
            if (compilation.SyntaxTrees.FirstOrDefault() is not { } sample) return null;
            var options = (CSharpParseOptions)sample.Options;
            return (compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file)) is { } old ? compilation.RemoveSyntaxTrees(old) : compilation, options);
        }

        static (string, IReadOnlyList<string>) DeclareControls(SemanticWorkspace.Snapshot snapshot, string file, string updated)
        {
            if (Without(snapshot, file) is not { } rest) return (updated, Array.Empty<string>());
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(updated), rest.Options, file, snapshot.CancellationToken);
            return ControlFields.Declare(rest.Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree), updated, snapshot.CancellationToken);
        }

        static (string, IReadOnlyList<string>) AddUsings(SemanticWorkspace.Snapshot snapshot, string file, string? before, string updated)
        {
            const int MaxAdded = 5;
            var added = new List<string>();
            var token = snapshot.CancellationToken;
            if (Without(snapshot, file) is not { } rest) return (updated, added);
            var (compilation, options) = rest;

            List<Diagnostic> ErrorsOf(string text, out SyntaxTree tree, out CSharpCompilation with)
            {
                tree = CSharpSyntaxTree.ParseText(SourceText.From(text), options, file, token);
                with = compilation.AddSyntaxTrees(tree);
                return Errors(with.GetSemanticModel(tree), token);
            }

            var known = new HashSet<string>(before is null ? Enumerable.Empty<string>() : ErrorsOf(before, out _, out _).Select(Key), StringComparer.Ordinal);
            var errors = ErrorsOf(updated, out var now, out var compiled);
            var tried = new HashSet<string>(StringComparer.Ordinal);
            while (added.Count < MaxAdded)
            {
                token.ThrowIfCancellationRequested();
                var root = now.GetRoot(token);
                string? space = null;
                foreach (var error in errors.Where(e => MissingUsings.CanCause(e) && !known.Contains(Key(e))))
                {
                    if (!tried.Add(Key(error))) continue;
                    var spaces = MissingUsings.Candidates(compiled, root.FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true), error, token);
                    if (spaces.Count != 1) continue;
                    space = spaces[0];
                    break;
                }

                if (space is null) break;
                var text = MissingUsings.Insert(updated, (CompilationUnitSyntax)root, space);
                var left = ErrorsOf(text, out var tree, out var with);
                var had = new HashSet<string>(errors.Select(Key), StringComparer.Ordinal);

                // Knowing the type may show a wrong use of it, which is the model's error; an ambiguous name is ours.
                if (left.Any(e => e.Id is "CS0104" or "CS0121" or "CS1022" or "CS1529" && !had.Contains(Key(e)))) continue;
                (updated, errors, now, compiled) = (text, left, tree, with);
                added.Add(space);
            }

            return (updated, added);
        }

        static Result Check(SemanticWorkspace.Snapshot snapshot, string root, string file, string? before, string? updated, Func<string, bool>? isNew, Func<string, bool>? canReadSource)
        {
            var projects = snapshot.ProjectsContaining(file);
            if (projects.Count == 0 && before is null && updated is not null)
            {
                var owners = snapshot.Projects.Where(p => p.SdkStyle && PathUtil.IsUnder(p.Directory, file)).OrderByDescending(p => p.Directory.Length).ToList();
                if (owners.Count == 1) projects = new[] { owners[0] };
            }
            if (projects.Count == 0) return new Result(null, "no project compiling this file was found");

            var errors = new List<string>();
            bool stateAssignmentError = false;
            var incomplete = new List<string>();
            var advisory = new List<string>();
            foreach (var project in projects)
            {
                snapshot.CancellationToken.ThrowIfCancellationRequested();
                var name = PathUtil.Relative(root, project.Path);
                var why = IncompleteReason(snapshot, project);
                if (why is not null) incomplete.Add(name + ": " + why);

                var result = CheckProject(snapshot, project, root, file, before, updated, isNew, canReadSource, why is null);
                stateAssignmentError |= result.StateAssignmentError;
                var heading = projects.Count > 1 ? "Project " + name + ":\n" : "";
                if (result.Errors is not null) (why is null ? errors : advisory).Add(heading + result.Errors);
                if (result.Incomplete is not null) incomplete.Add(name + ": " + result.Incomplete);
            }

            return new Result(errors.Count == 0 ? null : string.Join("\n", errors),
                incomplete.Count == 0 ? null : string.Join("; ", incomplete),
                advisory.Count == 0 ? null : string.Join("\n", advisory), stateAssignmentError)
            {
                LooseSourceOnly = projects.Count == 1 && PathUtil.Comparer.Equals(projects[0].Path, Path.Combine(root, SemanticWorkspace.LooseFilesProject))
            };
        }

        static Result CheckProject(SemanticWorkspace.Snapshot snapshot, ProjectInfo project, string root, string file, string? before, string? updated, Func<string, bool>? isNew, Func<string, bool>? canReadSource, bool complete)
        {
            var token = snapshot.CancellationToken;
            List<Diagnostic> ErrorsOf(SemanticModel m) => complete ? Errors(m, token) : Errors(m, token).Where(d => IsSure(m, d, token)).ToList();
            var compilation = snapshot.Compile(project);
            var tree = compilation.SyntaxTrees.FirstOrDefault(t => PathUtil.Comparer.Equals(t.FilePath, file));
            if (tree is null && before is null && updated is not null && compilation.SyntaxTrees.FirstOrDefault() is { } sample)
            {
                tree = CSharpSyntaxTree.ParseText(SourceText.From(updated), (CSharpParseOptions)sample.Options, file, token);
                compilation = compilation.AddSyntaxTrees(tree);
                updated = null;
            }
            if (tree is null) return new Result(null, "the source file was missing from the in-memory compilation");
            if (updated is not null)
            {
                var newTree = CSharpSyntaxTree.ParseText(SourceText.From(updated), (CSharpParseOptions)tree.Options, file, token);
                compilation = compilation.ReplaceSyntaxTree(tree, newTree);
                tree = newTree;
            }

            var known = new Dictionary<string, int>(StringComparer.Ordinal);
            if (before is not null)
            {
                var oldTree = CSharpSyntaxTree.ParseText(SourceText.From(before), (CSharpParseOptions)tree.Options, file, token);
                var old = ErrorsOf(compilation.ReplaceSyntaxTree(tree, oldTree).GetSemanticModel(oldTree));
                if (old.Count > MaxErrorsBefore) return new Result(null, "the previous source has too many compilation errors for a reliable comparison");
                foreach (var d in old)
                {
                    known.TryGetValue(Key(d), out var n);
                    known[Key(d)] = n + 1;
                }
            }

            var model = compilation.GetSemanticModel(tree);
            var added = new List<Diagnostic>();
            bool generated = false;
            foreach (var d in ErrorsOf(model))
            {
                if (known.TryGetValue(Key(d), out var n) && n > 0) known[Key(d)] = n - 1;
                else if (!MayBeGenerated(model, d, token)) added.Add(d);
                else generated = true;
            }

            var unknown = generated ? "a newly referenced member may be supplied by generated code not available to this check" : null;
            if (added.Count == 0) return new Result(null, unknown);
            var twice = added.Where(d => d.Id == "CS0101").Select(d => NodeAt(model, d, token).FirstAncestorOrSelf<BaseTypeDeclarationSyntax>()).Where(t => t is not null).ToList();
            added.RemoveAll(d => d.Id is "CS0102" or "CS0111" or "CS0229" && twice.Any(t => t!.Span.Contains(d.Location.SourceSpan))); // they go with it
            var lines = tree.GetText(token).Lines;
            var sb = new StringBuilder();
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in added.Take(MaxShown))
            {
                int line = d.Location.GetLineSpan().StartLinePosition.Line;
                sb.Append($"  line {line + 1}: {d.Id} {d.GetMessage()}\n");
                var code = lines[line].ToString().Trim();
                sb.Append("    > ").Append(code.Length > 160 ? code.Substring(0, 160) + "..." : code).Append('\n');
                if (HintFor(snapshot, model, d, root, listed, isNew, token, canReadSource) is { } hint && listed.Add(hint)) sb.Append("    ").Append(hint).Append('\n');
            }

            if (added.Count > MaxShown) sb.Append($"  ... and {added.Count - MaxShown} more\n");
            return new Result(sb.ToString().TrimEnd(), unknown, StateAssignmentError: added.Any(d => d.Id is "CS0200" or "CS0272" or "CS8852"));
        }

        static string? HintFor(SemanticWorkspace.Snapshot snapshot, SemanticModel model, Diagnostic d, string root, ISet<string> listed, Func<string, bool>? isNew, CancellationToken token, Func<string, bool>? canReadSource = null) =>
            d.Id == "CS0101" ? DeclaredTwice(model, d, root, token)
            : MemberTwice.Explains(d) && MemberTwice.Hint(model, d, NodeAt(model, d, token), root, token) is { } twice ? twice
            : InterfaceGaps.Explains(d) ? InterfaceGaps.Hint(model, d, NodeAt(model, d, token), isNew, token)
            : WhoSets.Explains(d) ? string.Join(" ", new[] { WhoSets.Hint(snapshot, model, NodeAt(model, d, token), token), Suggestion(model, d, root, listed, token, canReadSource) }.Where(h => !string.IsNullOrEmpty(h)))
            : Suggestion(model, d, root, listed, token, canReadSource);

        /// <summary>What to do about errors that a build found, as "line 9: ...", or null when nothing is known about them. Never throws.</summary>
        /// <param name="errors">The line (from 1) and the code of each error in the file.</param>
        public Task<string?> HintsAsync(string root, FileWalker walker, string file, IReadOnlyCollection<(int Line, string Code)> errors, CancellationToken cancellationToken, Func<string, bool>? isNew = null) =>
            AskAsync(root, walker, file, (snapshot, model, token) =>
            {
                const int MaxHints = 3;
                var listed = new HashSet<string>(StringComparer.Ordinal);
                var hints = new List<string>();
                foreach (var d in Errors(model, token))
                {
                    int line = d.Location.GetLineSpan().StartLinePosition.Line + 1;
                    if (hints.Count == MaxHints || !errors.Any(e => e.Line == line && IsSameError(e.Code, d.Id)) || HintFor(snapshot, model, d, root, listed, isNew, token) is not { } hint || !listed.Add(hint)) continue;
                    hints.Add($"line {line}: {hint}");
                }

                return hints.Count == 0 ? null : string.Join("\n", hints);
            }, cancellationToken);

        /// <summary>
        /// Whether a build and this check mean the same error. A build sees another project as its DLL, without the internal members: a setter that is internal
        /// is one that is not there (CS0200), and an internal method does not exist (CS1061, CS0117). From the source they are there and out of reach.
        /// </summary>
        static bool IsSameError(string ofBuild, string ofCheck) => ofBuild == ofCheck || ofCheck switch
        {
            "CS0272" => ofBuild == "CS0200",
            "CS0122" => ofBuild is "CS1061" or "CS0117",
            _ => false,
        };

        /// <summary>Whether everything the project needs was found; otherwise every use of a missing package looks like an error.</summary>
        static bool IsComplete(SemanticWorkspace.Snapshot snapshot, ProjectInfo project) => IncompleteReason(snapshot, project) is null;

        static string? IncompleteReason(SemanticWorkspace.Snapshot snapshot, ProjectInfo project)
        {
            var queue = new Queue<ProjectInfo>(new[] { project });
            var seen = new HashSet<string>(PathUtil.Comparer) { project.Path };
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                if (p.Problems.Count > 0) return p.Name + ": " + string.Join("; ", p.Problems.Take(3));
                if (p.MultipleTargets) return p.Name + ": multiple target frameworks are configured; the in-memory check evaluates only one target";
                foreach (var path in p.ProjectReferences)
                {
                    if (!seen.Add(path)) continue;
                    if (snapshot.Find(path) is not { } dependency) return "project reference not found: " + Path.GetFileName(path);
                    queue.Enqueue(dependency);
                }
            }

            return null;
        }

        static List<Diagnostic> Errors(SemanticModel model, CancellationToken token) =>
            model.GetDiagnostics(null, token).Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.IsInSource).OrderBy(d => d.Location.SourceSpan.Start).ToList();

        /// <summary>
        /// An error that is one whatever the missing references have: it is about a member of a type whose source is here, down to its last base type.
        /// A method that is not found may be an extension method of a missing library (order.Should()), so that is not one.
        /// </summary>
        static bool IsSure(SemanticModel model, Diagnostic d, CancellationToken token)
        {
            var node = NodeAt(model, d, token);
            switch (d.Id)
            {
                case "CS1061" when node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().Any(i => i.Expression.Span.End == node.Span.End):
                    return false;
                case "CS1061" or "CS0117":
                    return Receiver(node, model, token) is INamedTypeSymbol type && IsKnown(type);
                case "CS0200" or "CS0272":
                    return Symbols(node).FirstOrDefault() is IPropertySymbol property && IsKnown(property.ContainingType);
                case "CS7036" or "CS1501" or "CS1729": // the number of arguments
                    var call = node.AncestorsAndSelf().FirstOrDefault(n => n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax);
                    return call is not null && Symbols(call) is { Count: > 0 } methods && methods.All(m => IsKnown(m.ContainingType));
                default:
                    return EveryPath.Explains(d.Id);
            }

            IReadOnlyList<ISymbol> Symbols(SyntaxNode n)
            {
                var info = model.GetSymbolInfo(n, token);
                return info.Symbol is { } symbol ? new[] { symbol } : info.CandidateSymbols;
            }

            static bool IsKnown(INamedTypeSymbol? type)
            {
                if (type is null || type.DeclaringSyntaxReferences.Length == 0) return false;
                for (; type is not null; type = type.BaseType) if (type.TypeKind == TypeKind.Error) return false;
                return true;
            }
        }

        static string Key(Diagnostic d) => d.Id + "|" + d.GetMessage();

        static bool IsMissingMember(Diagnostic d) => d.Id is "CS1061" or "CS0117";

        /// <summary>
        /// A name missing from a partial type of which only one part is in the project: the other part comes from XAML or a
        /// source generator, which the in-memory compilation does not run.
        /// </summary>
        static bool MayBeGenerated(SemanticModel model, Diagnostic d, CancellationToken token)
        {
            if (!IsMissingMember(d) && d.Id is not ("CS0103" or "CS8795" or "CS0535")) return false;
            var node = NodeAt(model, d, token);
            var type = IsMissingMember(d) ? Receiver(node, model, token) as INamedTypeSymbol : null;
            type ??= node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Select(t => model.GetDeclaredSymbol(t, token)).FirstOrDefault(t => t is not null);
            for (; type is not null; type = type.BaseType)
            {
                var parts = type.DeclaringSyntaxReferences;
                if (parts.Length == 1 && parts[0].GetSyntax(token) is TypeDeclarationSyntax part && part.Modifiers.Any(SyntaxKind.PartialKeyword)) return true;
            }

            return false;
        }

        static SyntaxNode NodeAt(SemanticModel model, Diagnostic d, CancellationToken token) =>
            model.SyntaxTree.GetRoot(token).FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true);

        /// <summary>The type whose member was not found: of the expression before the dot, or the type named there.</summary>
        static ITypeSymbol? Receiver(SyntaxNode node, SemanticModel model, CancellationToken token)
        {
            var expression = node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault(m => m.Name.Span.Contains(node.Span))?.Expression;
            if (expression is null && node.AncestorsAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault() is { } binding)
            {
                expression = binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression;
            }

            // new Order { Totl = 1 }
            if (expression is null) expression = node.AncestorsAndSelf().OfType<BaseObjectCreationExpressionSyntax>().FirstOrDefault();
            if (expression is null) return null;
            return model.GetSymbolInfo(expression, token).Symbol as INamedTypeSymbol ?? model.GetTypeInfo(expression, token).Type;
        }

        /// <summary>Where else the type is declared: the message of the compiler does not say it.</summary>
        static string? DeclaredTwice(SemanticModel model, Diagnostic d, string root, CancellationToken token)
        {
            if (NodeAt(model, d, token).FirstAncestorOrSelf<BaseTypeDeclarationSyntax>() is not { } type || model.GetDeclaredSymbol(type, token) is not { } symbol) return null;
            if (symbol.DeclaringSyntaxReferences.FirstOrDefault(r => r.SyntaxTree != model.SyntaxTree) is not { } other) return null;
            var span = other.SyntaxTree.GetLineSpan(other.Span, token);
            var display = PathUtil.Relative(root, other.SyntaxTree.FilePath);
            return $"{symbol.Name} is also declared in {display}, lines {span.StartLinePosition.Line + 1}-{span.EndLinePosition.Line + 1}. If it was moved here, {MovedTypes.HowToDelete(symbol.Name, display)}. If they are two different types, rename the new one.";
        }

        // Source-grounded API candidates; no claim that a method sets any particular value.
        internal static string StateMutators(SemanticModel model, IPropertySymbol property, CancellationToken token, Func<string, bool>? canReadSource = null)
        {
            var compilations = new[] { model.Compilation }.Concat(model.Compilation.References.OfType<CompilationReference>().Select(r => r.Compilation));
            var hints = new List<string>();
            foreach (var compilation in compilations.Take(8))
            {
                foreach (var tree in compilation.SyntaxTrees.Take(100))
                {
                    if (tree != model.SyntaxTree && (canReadSource is null || !canReadSource(tree.FilePath))) continue;
                    token.ThrowIfCancellationRequested();
                    var semantic = compilation.GetSemanticModel(tree);
                    foreach (var assignment in tree.GetRoot(token).DescendantNodes().OfType<AssignmentExpressionSyntax>())
                    {
                        var target = semantic.GetSymbolInfo(assignment.Left, token).Symbol as IPropertySymbol;
                        if (target is null || target.ToDisplayString() != property.ToDisplayString() ||
                            !target.ContainingAssembly.Identity.Equals(property.ContainingAssembly.Identity)) continue;
                        var declaration = assignment.FirstAncestorOrSelf<MethodDeclarationSyntax>() as SyntaxNode ?? assignment.FirstAncestorOrSelf<ConstructorDeclarationSyntax>();
                        if (declaration is null || semantic.GetDeclaredSymbol(declaration, token) is not IMethodSymbol method ||
                            method.DeclaredAccessibility != Accessibility.Public || method.ContainingType.DeclaredAccessibility != Accessibility.Public) continue;
                        var hint = method.ToDisplayString() + " (" + Path.GetFileName(tree.FilePath) + ":" +
                            (declaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1) + ")";
                        if (!hints.Contains(hint)) hints.Add(hint);
                        if (hints.Count == 3) return "Existing public methods assigning this property (inspect their contract): " + string.Join("; ", hints) + ".";
                    }
                }
            }
            return hints.Count == 0 ? "No direct public assigning method was found in the bounded source scan; inspect constructors and callers." :
                "Existing public methods assigning this property (inspect their contract): " + string.Join("; ", hints) + ".";
        }

        static string? Suggestion(SemanticModel model, Diagnostic d, string root, ISet<string> listed, CancellationToken token, Func<string, bool>? canReadSource)
        {
            var node = NodeAt(model, d, token);
            if (d.Id is "CS0200" or "CS0272" or "CS8852")
            {
                var access = node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault();
                var symbol = model.GetSymbolInfo(access ?? node, token);
                var property = symbol.Symbol as IPropertySymbol ?? symbol.CandidateSymbols.OfType<IPropertySymbol>().FirstOrDefault();
                if (property is not null)
                {
                    var declaration = property.DeclaringSyntaxReferences.FirstOrDefault();
                    var location = declaration is null ? property.ContainingType.Name : Path.GetFileName(declaration.SyntaxTree.FilePath) + ", line " +
                        (declaration.SyntaxTree.GetLineSpan(declaration.Span, token).StartLinePosition.Line + 1);
                    return property.ToDisplayString() + " is declared at " + location +
                        ". Prefer an existing constructor or domain method to establish the value if one is available. " +
                        StateMutators(model, property, token, canReadSource) + " Do not make the setter public merely to satisfy this edit.";
                }

                return "Prefer an existing constructor or domain method to establish the value if one is available. Do not make the setter public merely to satisfy this edit.";
            }
            if (MissingUsings.CanCause(d) && MissingUsings.Candidates((CSharpCompilation)model.Compilation, node, d, token) is { Count: > 0 } spaces)
            {
                return $"{(d.Id is "CS1061" or "CS1935" ? "An extension method" : "A type")} of that name is in {string.Join(", ", spaces.Take(5))}: add the using directive you mean.";
            }

            if (FrameworkGaps.Hint(model, d, node, token) is { } gap) return gap;
            if (!IsMissingMember(d)) return ScopeHints.Hint(model, d, node, root, token);
            var name = node switch
            {
                MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
                SimpleNameSyntax s => s.Identifier.ValueText,
                _ => node.DescendantTokens().LastOrDefault(t => t.IsKind(SyntaxKind.IdentifierToken)).ValueText,
            };
            if (string.IsNullOrEmpty(name) || Receiver(node, model, token) is not { } receiver) return null;
            if (AfterSelect(node, name!, receiver, model, token) is { } selected) return selected;

            var members = model.LookupSymbols(d.Location.SourceSpan.Start, receiver, includeReducedExtensionMethods: true)
                .Where(m => m.CanBeReferencedByName).Select(m => m.Name).Distinct(StringComparer.Ordinal).ToList();
            var close = NameSimilarity.Closest(name!, members);
            var on = node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault(m => m.Name.Span.Contains(node.Span))?.Expression;
            if (on is null && node.AncestorsAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault() is { } binding) on = binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression;
            var hint = on is not null && FoundFromHere.Given(model, d.Location.SourceSpan.Start, on, name!, token) is { } given ? given
                : on is not null && receiver is INamedTypeSymbol keeper && FoundFromHere.Kept(model, d.Location.SourceSpan.Start, keeper, on, name!, token) is { } kept ? kept
                : on is IdentifierNameSyntax && FoundFromHere.InReach(model, d.Location.SourceSpan.Start, receiver, on, name!, token) is { } there ? there
                : close.Count > 0 ? "Did you mean " + string.Join(", ", close) + "?" : null;
            var found = hint is null && receiver is INamedTypeSymbol owner ? FoundFromHere.Hint(model, d.Location.SourceSpan.Start, owner, name!, token) : null;

            // A similar name is often not the member that does what was meant: GetByCustomerId is like Get, but Unpaid(customerId) was
            // there. So for a type of this repository what it has is always said, once.
            var own = listed.Add(receiver.ToDisplayString()) ? OwnMembers(receiver, members) : new List<string>();
            if (own.Count == 0) return hint ?? found;
            var file = receiver.DeclaringSyntaxReferences[0].SyntaxTree.FilePath;
            var list = new StringBuilder($"{receiver.Name} ({Path.GetFileName(file)}) has: ");
            int shown = 0;
            foreach (var member in own)
            {
                if (shown == MaxMembers || (shown > 0 && list.Length + member.Length > MaxMemberChars)) break;
                list.Append(shown++ == 0 ? "" : "; ").Append(member);
            }

            list.Append(shown < own.Count ? "; ..." : ".");
            if (found is not null) list.Append(' ').Append(found);
            return hint is null ? list.ToString() : hint + " " + list;
        }

        // They give the elements on as they are.
        static readonly HashSet<string> KeepElements = new(StringComparer.Ordinal)
        {
            "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Distinct", "Skip", "SkipWhile", "Take", "TakeWhile", "Reverse",
            "ToList", "ToArray", "AsEnumerable", "AsQueryable", "Concat", "Union", "Except", "Intersect",
        };

        /// <summary>
        /// "pair.Key" in _stock.Select(pair => pair.Key).OrderBy(pair => pair.Key): the second pair is the key already. The compiler
        /// says only that string has no Key; a small model took that for a mistake of the compiler.
        /// </summary>
        static string? AfterSelect(SyntaxNode node, string name, ITypeSymbol type, SemanticModel model, CancellationToken token)
        {
            if (node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault(m => m.Name.Span.Contains(node.Span))?.Expression is not IdentifierNameSyntax used ||
                model.GetSymbolInfo(used, token).Symbol is not IParameterSymbol { DeclaringSyntaxReferences: { Length: 1 } declared } ||
                declared[0].GetSyntax(token).FirstAncestorOrSelf<LambdaExpressionSyntax>() is not { Parent: ArgumentSyntax { Parent: { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } } } })
            {
                return null;
            }

            var source = call.Expression;
            while (source is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax before } earlier)
            {
                if (before.Name.Identifier.ValueText == "Select" && earlier.ArgumentList.Arguments.Count == 1 && earlier.ArgumentList.Arguments[0].Expression is LambdaExpressionSyntax lambda)
                {
                    var element = used.Identifier.ValueText;
                    var select = $".Select({string.Join(" ", lambda.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))})";
                    if (select.Length > 100) select = "the .Select(...)";
                    return $"{element} is a {type.ToMinimalDisplayString(model, used.SpanStart)} here: {select} before it gives that. " +
                           (lambda.Body is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax } taken && taken.Name.Identifier.ValueText == name
                               ? $"It is the {name} already: write {element} instead of {element}.{name}."
                               : $"Put .{call.Name.Identifier.ValueText}(...) before the .Select, or use {element} as it is now.");
                }

                if (!KeepElements.Contains(before.Name.Identifier.ValueText)) return null;
                source = before.Expression;
            }

            return null;
        }

        const int MaxMembers = 16;
        const int MaxMemberChars = 700;

        static readonly SymbolDisplayFormat MemberFormat = new(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions: SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters,
            parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        /// <summary>The members of a type of this repository with their types, its own first, then those of its base types that are of this repository too.</summary>
        static List<string> OwnMembers(ITypeSymbol type, ICollection<string> usable)
        {
            var found = new List<string>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (ITypeSymbol? t = type; t is not null && t.DeclaringSyntaxReferences.Length > 0; t = t.BaseType)
            {
                foreach (var m in t.GetMembers().Where(m => m.CanBeReferencedByName && !m.IsImplicitlyDeclared && m is not ITypeSymbol && usable.Contains(m.Name)))
                {
                    var text = m.ToDisplayString(MemberFormat);
                    if (names.Add(text)) found.Add(text);
                }
            }

            return found;
        }
    }
}
