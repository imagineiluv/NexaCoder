using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Permissions;

namespace NexaCoder.Core.Files
{
    public sealed record OwnedWorktreeReport(string TaskId, string State, string SourceRoot, string Path, string Branch,
        string BaseCommit, bool SourceDirty, bool SourceMoved, bool WorktreeDirty, bool WorktreeUnmerged, string Detail);

    /// <summary>
    /// Explicit operator-only Git task worktrees. They share Git objects/refs, but have their own checkout and index.
    /// This is not an OS sandbox. No automatic takeover, cleanup, merge, reset, force, fetch or branch deletion.
    /// </summary>
    public static class OwnedWorktreeCoordinator
    {
        const string ReceiptFolder = "owned-worktrees";
        static readonly Regex IdPattern = new(@"\A[a-z][a-z0-9_-]{0,31}\z", RegexOptions.CultureInvariant);
        static readonly Regex CommitPattern = new(@"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z", RegexOptions.CultureInvariant);
        static readonly Regex ReservedTaskId = new(@"\A(?:con|prn|aux|nul|com[1-9]|lpt[1-9])\z", RegexOptions.CultureInvariant);

        sealed record Intent(int Version, string TaskId, string SourceRoot, string Path, string Branch, string BaseCommit);

        public static async Task<OwnedWorktreeReport> CreateAsync(string root, string taskId, PermissionEngine permissions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            root = CheckRoot(root, taskId);
            string target = Destination(root, taskId);
            string branch = Branch(taskId);
            string receipt = ReceiptPath(root, taskId);
            CheckDestination(root, target, receipt);
            CheckDestinationPolicy(permissions, root, target);
            CheckStatePolicy(permissions, root, true, StatePaths(root, receipt));
            var git = await GitCommands.OpenAsync(root, permissions, cancellationToken).ConfigureAwait(false);
            var before = await git.IdentityAsync(root, cancellationToken).ConfigureAwait(false);
            CheckPrimary(root, before);
            await CheckCleanAndFreeAsync(git, root, branch, cancellationToken).ConfigureAwait(false);

            // Pin the explicit committed snapshot. The caller cannot provide Git flags, revision expressions or paths.
            var add = new[] { "worktree", "add", "--no-track", "-b", branch, target, before.Head };
            git.CheckAllowed(add);
            if (permissions.Evaluate(PermissionEngine.ExternalReadAction, PathUtil.ToSlash(target)) == PermissionEffect.Deny)
                throw new InvalidOperationException("The destination cannot be inspected under the current permission policy.");
            if (CompanyPolicy.Current.RefusePath(target, write: true) is { } forbidden)
                throw new InvalidOperationException(forbidden);
            var preview = $"Git-only task checkout. Source: {root}\nBase: {before.Head}\nBranch: {branch}\nDestination: {target}\nNo merge, reset, deletion, or automatic run. This is not an OS sandbox.";
            var directory = await permissions.RequestAsync(new PermissionRequest("external_directory",
                PathUtil.ToSlash(target), $"Create independent task checkout: {target}", preview) { EveryTime = true }, cancellationToken).ConfigureAwait(false);
            if (!directory.Allowed) throw new InvalidOperationException(directory.Reason ?? "Worktree destination was refused.");
            var command = await permissions.RequestAsync(new PermissionRequest(PermissionEngine.CommandAction, GitCommands.Display(add),
                $"Create Git worktree for {taskId}", preview) { Scope = root, EveryTime = true }, cancellationToken).ConfigureAwait(false);
            if (!command.Allowed) throw new InvalidOperationException(command.Reason ?? "Worktree command was refused.");

            cancellationToken.ThrowIfCancellationRequested();
            // The receipt is app-owned state, not a source edit. Never overwrite an existing .gitignore.
            var folder = await PrepareReceiptFolderAsync(git, permissions, root, receipt, cancellationToken).ConfigureAwait(false);
            var intent = new Intent(1, taskId, root, target, branch, before.Head);
            using (await AcquireLeaseAsync(root, folder, cancellationToken).ConfigureAwait(false))
            {
                // Another process or the owner may have changed things while approval or the coordination lease was pending.
                CheckDestination(root, target, receipt);
                CheckDestinationPolicy(permissions, root, target);
                CheckStatePolicy(permissions, root, true, StatePaths(root, receipt));
                var current = await git.IdentityAsync(root, cancellationToken).ConfigureAwait(false);
                CheckPrimary(root, current);
                if (current.Head != before.Head) throw new InvalidOperationException("Source HEAD changed during approval; request a new worktree.");
                await git.DisableFiltersAsync(root, cancellationToken).ConfigureAwait(false);
                await CheckCleanAndFreeAsync(git, root, branch, cancellationToken).ConfigureAwait(false);
                git.CheckAllowed(add);
                cancellationToken.ThrowIfCancellationRequested();
                WriteIntent(root, receipt, intent);

                // Once intent is durable, leave it on exception/cancellation. Never retry or remove anyone's checkout.
                await git.RunAsync(root, add, cancellationToken).ConfigureAwait(false);
            }
            // Status is read-only; release the mutation lease before inspecting this checkout.
            return await StatusCoreAsync(git, intent, cancellationToken).ConfigureAwait(false);
        }

        public static async Task<OwnedWorktreeReport> StatusAsync(string root, string taskId, PermissionEngine permissions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            root = CheckRoot(root, taskId);
            var receipt = ReceiptPath(root, taskId);
            CheckStatePolicy(permissions, root, false, new[] { receipt });
            if (!PathUtil.IsUnder(root, receipt) || !File.Exists(receipt))
                throw new InvalidOperationException("No owned worktree receipt for this task. Existing Git branches and folders are not adopted.");
            var intent = ReadIntent(root, taskId, receipt);
            var read = await permissions.RequestAsync(new PermissionRequest(PermissionEngine.ExternalReadAction,
                PathUtil.ToSlash(intent.Path), $"Inspect task checkout: {intent.Path}", null), cancellationToken).ConfigureAwait(false);
            if (!read.Allowed) throw new InvalidOperationException(read.Reason ?? "Worktree inspection was refused.");
            var git = await GitCommands.OpenAsync(root, permissions, cancellationToken).ConfigureAwait(false);
            return await StatusCoreAsync(git, intent, cancellationToken).ConfigureAwait(false);
        }

        static async Task<OwnedWorktreeReport> StatusCoreAsync(GitCommands git, Intent intent, CancellationToken cancellationToken)
        {
            var source = await git.IdentityAsync(intent.SourceRoot, cancellationToken).ConfigureAwait(false);
            CheckPrimary(intent.SourceRoot, source);
            bool sourceMoved = source.Head != intent.BaseCommit;
            bool sourceDirty = (await git.InspectAsync(intent.SourceRoot, cancellationToken).ConfigureAwait(false)).Dirty;
            OwnedWorktreeReport Report(string state, bool dirty, bool unmerged, string detail) =>
                new(intent.TaskId, state, intent.SourceRoot, intent.Path, intent.Branch, intent.BaseCommit,
                    sourceDirty, sourceMoved, dirty, unmerged, detail +
                    (git.HasSuppressedFilters ? " Configured checkout filters were suppressed; committed pointer files (such as LFS) may remain and require separate provisioning." : "") +
                    (git.HasSymlinkEntries ? " Symlink entries are not activated; the checkout can contain link text rather than links." : ""));

            if (!PathUtil.IsSafePath(intent.Path))
                return Report("conflict", false, false, "Destination path no longer passes safety checks; do not adopt or remove it.");
            if (!Directory.Exists(intent.Path))
                return Report("interrupted", false, false, "Owned intent exists but the checkout is unavailable. Inspect Git registration and files manually; no retry or cleanup was attempted.");
            string marker = Path.Combine(intent.Path, ".git");
            if (!PathUtil.IsUnder(intent.Path, marker) || !File.Exists(marker))
                return Report("conflict", false, false, "Destination exists without the expected linked-worktree Git file. It has not been adopted.");
            var child = await git.IdentityAsync(intent.Path, cancellationToken).ConfigureAwait(false);
            var expected = Path.Combine(intent.SourceRoot, ".git");
            if (!PathUtil.Comparer.Equals(child.Top, intent.Path) || !PathUtil.Comparer.Equals(child.Common, expected))
                return Report("conflict", false, false, "Destination does not belong to the intended Git repository.");

            // Git's registration is independently checked, rather than trusting a .git pointer supplied by a folder.
            var registered = await git.RunAsync(intent.SourceRoot, new[] { "worktree", "list", "--porcelain", "-z" }, cancellationToken).ConfigureAwait(false);
            if (!RegistrationMatches(registered.Text, intent))
                return Report("conflict", false, false, "No matching worktree registration and branch were found.");
            await git.DisableFiltersAsync(intent.Path, cancellationToken).ConfigureAwait(false);
            var workspace = await git.InspectAsync(intent.Path, cancellationToken).ConfigureAwait(false);
            bool dirty = workspace.Dirty, unmerged = workspace.Unmerged;
            if (child.Head != intent.BaseCommit)
            {
                var ancestry = await git.RunAsync(intent.Path, new[] { "merge-base", "--is-ancestor", intent.BaseCommit, child.Head }, cancellationToken, 1).ConfigureAwait(false);
                if (ancestry.ExitCode == 1)
                    return Report("needs-review", dirty, unmerged, "The task HEAD no longer descends from its recorded base commit. Review history; no repair or takeover was performed.");
            }
            if (unmerged || sourceMoved || sourceDirty)
                return Report("needs-review", dirty, unmerged, "Source drift, local changes, or an unmerged index requires review. Nothing has been merged, reset or removed.");
            if (dirty)
                return Report("needs-review", true, false, "Task changes remain in their independent checkout. Review/commit there; no takeover has been performed.");
            return Report("ready", false, false, "Independent task checkout ready. Open it using nexacoder -C <Path>. Review and integrate changes explicitly.");
        }

        static bool RegistrationMatches(string text, Intent intent)
        {
            // Porcelain -z uses NUL-delimited unquoted fields, with an empty field between entries.
            bool path = false, branch = false;
            foreach (var field in text.Split('\0'))
            {
                if (field.Length == 0)
                {
                    if (path && branch) return true;
                    path = branch = false;
                }
                else if (field.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    path = PathUtil.Comparer.Equals(PathUtil.Normalize(field.Substring(9)), intent.Path);
                    branch = false;
                }
                else if (field == "branch refs/heads/" + intent.Branch) branch = true;
            }
            return path && branch;
        }

        static async Task CheckCleanAndFreeAsync(GitCommands git, string root, string branch, CancellationToken cancellationToken)
        {
            if ((await git.InspectAsync(root, cancellationToken).ConfigureAwait(false)).Dirty)
                throw new InvalidOperationException("The source is dirty (including untracked files or unmerged entries). Commit or preserve the work yourself before creating a task worktree.");
            var existing = await git.RunAsync(root, new[] { "show-ref", "--verify", "--quiet", "refs/heads/" + branch }, cancellationToken, 1).ConfigureAwait(false);
            if (existing.ExitCode == 0) throw new InvalidOperationException("That task branch already exists; it will not be adopted or overwritten.");
        }

        static string CheckRoot(string root, string taskId)
        {
            if (string.IsNullOrEmpty(taskId) || !IdPattern.IsMatch(taskId) || ReservedTaskId.IsMatch(taskId))
                throw new ArgumentException("Task ID must be 1-32 lowercase letters, digits, '-' or '_', starting with a letter; reserved device names are not allowed.");
            root = PathUtil.Normalize(root);
            if (!Directory.Exists(root) || !PathUtil.IsSafePath(root) || Path.GetDirectoryName(root) is null ||
                !Directory.Exists(Path.Combine(root, ".git")) || !PathUtil.IsUnder(root, Path.Combine(root, ".git", "config")))
                throw new InvalidOperationException("Git-only: a safe primary Git checkout with its own .git directory and committed HEAD is required. SVN-only and linked roots are not supported.");
            if (CompanyPolicy.Current.RefuseRoot(root) is { } refused) throw new InvalidOperationException(refused);
            return root;
        }

        static string Destination(string root, string id) => root + ".nexacoder-" + id;
        static string Branch(string id) => "nexacoder/task/" + id;
        static string ReceiptPath(string root, string id) => Path.Combine(root, StateDirectory.Name, ReceiptFolder, id + ".json");

        static void CheckDestination(string root, string target, string receipt)
        {
            var parent = Path.GetDirectoryName(root)!;
            if (!PathUtil.IsUnder(parent, target) || PathUtil.IsAtOrBelow(root, target) || !PathUtil.IsUnder(root, receipt))
                throw new InvalidOperationException("Unsafe task checkout or receipt path.");
            if (Directory.Exists(target) || File.Exists(target) || File.Exists(receipt) || Directory.Exists(receipt))
                throw new InvalidOperationException("A task destination or intent already exists. Review status; nothing will be overwritten or adopted.");
        }

        static void CheckDestinationPolicy(PermissionEngine permissions, string root, string target)
        {
            var relative = PathUtil.Relative(root, target);
            var full = PathUtil.ToSlash(target);
            if (permissions.CustomRules.Any(r => r.Effect == PermissionEffect.Deny && Glob.IsMatch(r.Action, "edit") &&
                (Glob.IsMatch(r.Path, relative) || Glob.IsMatch(r.Path, full) ||
                 Glob.IsMatch(r.Path, relative + "/") || Glob.IsMatch(r.Path, full + "/"))))
                throw new InvalidOperationException("Worktree destination is blocked by explicit owner edit policy.");
            if (CompanyPolicy.Current.RefusePath(target, write: true) is { } refused)
                throw new InvalidOperationException("Worktree destination is blocked by company policy: " + refused);
        }
        static string[] StatePaths(string root, string receipt)
        {
            var state = Path.Combine(root, StateDirectory.Name);
            var folder = Path.GetDirectoryName(receipt)!;
            return new[] { state, Path.Combine(state, ".gitignore"), folder, Path.Combine(folder, ".create.lock"), receipt };
        }

        // App-owned state is not an LLM edit of protected .nexacoder files, but explicit owner/company denies still win.
        static void CheckStatePolicy(PermissionEngine permissions, string root, bool write, IEnumerable<string> paths)
        {
            string action = write ? "edit" : "read";
            foreach (var path in paths)
            {
                if (!PathUtil.IsUnder(root, path)) throw new InvalidOperationException("Unsafe worktree state path.");
                if (CompanyPolicy.Current.RefusePath(path, write) is { } refused) throw new InvalidOperationException("Worktree state is blocked: " + refused);
                var relative = PathUtil.Relative(root, path);
                var full = PathUtil.ToSlash(path);
                if ((permissions.DefaultEffects.TryGetValue(action, out var effect) && effect == PermissionEffect.Deny) ||
                    permissions.CustomRules.Any(r => r.Effect == PermissionEffect.Deny && Glob.IsMatch(r.Action, action) &&
                        (Glob.IsMatch(r.Path, relative) || Glob.IsMatch(r.Path, full))))
                    throw new InvalidOperationException("Worktree state is blocked by an explicit owner permission denial.");
            }
        }

        static async Task<string> PrepareReceiptFolderAsync(GitCommands git, PermissionEngine permissions, string root, string receipt, CancellationToken cancellationToken)
        {
            var state = Path.Combine(root, StateDirectory.Name);
            var ignore = Path.Combine(state, ".gitignore");
            var folder = Path.GetDirectoryName(receipt)!;
            var lockPath = Path.Combine(folder, ".create.lock");
            if (!PathUtil.IsUnder(root, ignore) || !PathUtil.IsUnder(root, lockPath))
                throw new InvalidOperationException("Unsafe worktree state path.");
            if (!File.Exists(ignore))
            {
                // Same ignore file StateDirectory creates. Publish without replacing an owner's existing file.
                var temp = ignore + "." + Guid.NewGuid().ToString("N") + ".tmp";
                CheckStatePolicy(permissions, root, true, new[] { temp });
                Directory.CreateDirectory(state);
                try
                {
                    WriteNew(temp, "*\n");
                    try { File.Move(temp, ignore); }
                    catch (IOException) when (File.Exists(ignore)) { }
                }
                finally
                {
                    if (PathUtil.IsUnder(root, temp) && File.Exists(temp)) File.Delete(temp);
                }
            }
            // Don't create receipts/locks as untracked source content in repositories with a different ignore policy.
            var relativePaths = new[] { PathUtil.Relative(root, receipt), PathUtil.Relative(root, lockPath) };
            var ignored = await git.RunAsync(root, new[] { "check-ignore", "--" }.Concat(relativePaths).ToArray(), cancellationToken, 1).ConfigureAwait(false);
            if (ignored.ExitCode != 0 || relativePaths.Any(path => !ignored.Lines.Contains(path, StringComparer.Ordinal)))
                throw new InvalidOperationException("The repository does not ignore NexaCoder worktree state. Review its ignore rules first.");
            Directory.CreateDirectory(folder);
            return folder;
        }

        static async Task<FileStream> AcquireLeaseAsync(string root, string folder, CancellationToken cancellationToken)
        {
            var path = Path.Combine(folder, ".create.lock");
            var clock = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!PathUtil.IsUnder(root, path)) throw new InvalidOperationException("Unsafe worktree coordination lock.");
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (clock.Elapsed < TimeSpan.FromSeconds(90))
                { await Task.Delay(150, cancellationToken).ConfigureAwait(false); }
                catch (IOException ex) { throw new InvalidOperationException("Worktree creation coordination is busy. Recheck status; no additional checkout was started.", ex); }
            }
        }

        static void WriteIntent(string root, string path, Intent intent)
        {
            if (!PathUtil.IsUnder(root, path)) throw new InvalidOperationException("Unsafe worktree receipt.");
            WriteNew(path, JsonSerializer.Serialize(intent));
        }

        static void WriteNew(string path, string text)
        {
            var bytes = new UTF8Encoding(false).GetBytes(text);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }

        static Intent ReadIntent(string root, string id, string path)
        {
            if (!PathUtil.IsUnder(root, path) || new FileInfo(path).Length > 32_768)
                throw new InvalidDataException("Invalid worktree receipt; inspect manually.");
            Intent? intent;
            try { intent = JsonSerializer.Deserialize<Intent>(File.ReadAllText(path)); }
            catch (JsonException ex) { throw new InvalidDataException("Unreadable worktree receipt; inspect manually.", ex); }
            if (intent is null || intent.Version != 1 || intent.TaskId != id || !PathUtil.Comparer.Equals(intent.SourceRoot, root) ||
                !PathUtil.Comparer.Equals(intent.Path, Destination(root, id)) || intent.Branch != Branch(id) ||
                !CommitPattern.IsMatch(intent.BaseCommit ?? ""))
                throw new InvalidDataException("Worktree receipt is inconsistent with this task; no folder or branch was adopted.");
            return intent;
        }

        static void CheckPrimary(string root, GitIdentity identity)
        {
            if (!PathUtil.Comparer.Equals(root, identity.Top) || !PathUtil.Comparer.Equals(Path.Combine(root, ".git"), identity.Common))
                throw new InvalidOperationException("Git primary root could not be verified.");
        }

        sealed record GitIdentity(string Top, string Common, string Head);

        sealed class GitCommands
        {
            readonly string _exe;
            readonly PermissionEngine _permissions;
            readonly List<string> _fixed = new();
            readonly HashSet<string> _disabledFilters = new(StringComparer.OrdinalIgnoreCase);
            public bool HasSuppressedFilters => _disabledFilters.Count != 0;
            public bool HasSymlinkEntries { get; private set; }
            static readonly IReadOnlyDictionary<string, string> EnvironmentForGit = new Dictionary<string, string>
            {
                ["GIT_NO_LAZY_FETCH"] = "1",
                ["GIT_ALLOW_PROTOCOL"] = "",
                ["GIT_OPTIONAL_LOCKS"] = "0",
                ["LC_ALL"] = "C",
            };
            static readonly Regex FilterKey = new(@"^filter\.([A-Za-z0-9_-]{1,64})\.(?:clean|smudge|process|required)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

            GitCommands(string exe, PermissionEngine permissions)
            {
                _exe = exe;
                _permissions = permissions;
                foreach (var option in new[] { "core.hooksPath=" + (Compat.IsWindows ? "NUL" : "/dev/null"), "core.fsmonitor=false",
                    "core.untrackedCache=false", "core.quotePath=false", "maintenance.auto=false", "gc.auto=0",
                    "protocol.allow=never", "submodule.recurse=false", "fetch.recurseSubmodules=false", "core.symlinks=false" })
                    AddConfig(option);
            }

            void AddConfig(string setting) { _fixed.Add("-c"); _fixed.Add(setting); }

            public static async Task<GitCommands> OpenAsync(string root, PermissionEngine permissions, CancellationToken cancellationToken)
            {
                foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
                    if (entry.Key is string key && key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) &&
                        !key.Equals("GIT_PAGER", StringComparison.OrdinalIgnoreCase) && !key.Equals("GIT_TERMINAL_PROMPT", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Custom Git environment settings can redirect repository operations. Use a normal Git environment for task worktrees.");
                var git = new GitCommands(InstalledGit(root), permissions);
                await git.DisableFiltersAsync(root, cancellationToken).ConfigureAwait(false);
                return git;
            }

            public async Task DisableFiltersAsync(string root, CancellationToken cancellationToken)
            {
                // Read names only, never filter command values. Neutralize checkout/status filters for this operation.
                var keys = await RunAsync(root, new[] { "config", "--name-only", "--get-regexp", "^(filter\\.|extensions\\.partialclone$|remote\\..*\\.(promisor|partialclonefilter)$)" }, cancellationToken, 1).ConfigureAwait(false);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in keys.Lines)
                {
                    var match = FilterKey.Match(line);
                    if (!match.Success)
                    {
                        if (!line.StartsWith("filter.", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Partial or promisor repositories are not supported. Use a complete local Git repository; no lazy fetch is permitted.");
                        throw new InvalidOperationException("A configured Git filter cannot be safely disabled for task checkout.");
                    }
                    names.Add(match.Groups[1].Value);
                }
                if (names.Union(_disabledFilters, StringComparer.OrdinalIgnoreCase).Count() > 32) throw new InvalidOperationException("Too many Git filters to verify safely.");
                foreach (var name in names.Where(_disabledFilters.Add))
                    foreach (var value in new[] { "clean=", "smudge=", "process=", "required=false" })
                        AddConfig("filter." + name + "." + value);
            }

            static string InstalledGit(string source)
            {
                foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                {
                    string dir = entry.Trim().Trim('"');
                    if (dir.Length == 0 || !Path.IsPathRooted(dir)) continue;
                    string exe = Path.Combine(dir, Compat.IsWindows ? "git.exe" : "git");
                    if (File.Exists(exe) && PathUtil.IsSafePath(exe) && !PathUtil.IsUnder(source, exe) &&
                        !exe.StartsWith(source + ".nexacoder-", PathUtil.Comparison))
                        return PathUtil.Normalize(exe);
                }
                throw new InvalidOperationException("An installed Git executable on an absolute safe PATH directory is required.");
            }

            static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(ProcessRunner.QuoteArgument));
            public static string Display(string[] args) => "git " + Join(args);

            public void CheckAllowed(string[] args)
            {
                if (_permissions.Evaluate(PermissionEngine.CommandAction, Display(args)) == PermissionEffect.Deny ||
                    _permissions.Evaluate(PermissionEngine.CommandAction, Display(_fixed.Concat(args).ToArray())) == PermissionEffect.Deny)
                    throw new InvalidOperationException("Git worktree operation is blocked by execution policy.");
            }

            public async Task<ProcessResult> RunAsync(string directory, string[] args, CancellationToken cancellationToken, params int[] alsoAllowed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!PathUtil.IsSafePath(directory)) throw new InvalidOperationException("Unsafe Git working directory.");
                CheckAllowed(args);
                var result = await ProcessRunner.RunAsync(_exe, Join(_fixed.Concat(args)), directory, TimeSpan.FromSeconds(45),
                    cancellationToken, EnvironmentForGit).ConfigureAwait(false);
                if (result.TimedOut || result.Truncated || (result.ExitCode != 0 && !alsoAllowed.Contains(result.ExitCode)))
                    throw new InvalidOperationException($"Git {args[0]} could not be verified (exit {result.ExitCode}). Inspect the repository; no automatic retry or cleanup was performed.");
                return result;
            }

            public async Task<GitIdentity> IdentityAsync(string dir, CancellationToken cancellationToken)
            {
                var result = await RunAsync(dir, new[] { "rev-parse", "--show-toplevel", "--git-common-dir", "HEAD" }, cancellationToken).ConfigureAwait(false);
                if (result.Lines.Count != 3 || !CommitPattern.IsMatch(result.Lines[2].Trim()))
                    throw new InvalidOperationException("The Git repository has no verified committed HEAD.");
                var top = PathUtil.Normalize(Path.Combine(dir, result.Lines[0].Trim()));
                var common = PathUtil.Normalize(Path.Combine(dir, result.Lines[1].Trim()));
                return new GitIdentity(top, common, result.Lines[2].Trim());
            }

            public async Task<(bool Dirty, bool Unmerged)> InspectAsync(string dir, CancellationToken cancellationToken)
            {
                // Do not recurse into unverified submodule config/filter programs. Inspect the index first,
                // also identifying symlink entries and real unmerged stages without running a merge.
                var index = await RunAsync(dir, new[] { "ls-files", "--stage" }, cancellationToken).ConfigureAwait(false);
                bool unmerged = false;
                foreach (string line in index.Lines)
                {
                    int tab = line.IndexOf('\t');
                    var header = tab < 0 ? "" : line.Substring(0, tab);
                    if (!Regex.IsMatch(header, @"\A[0-9]{6} (?:[0-9a-f]{40}|[0-9a-f]{64}) [0-3]\z"))
                        throw new InvalidOperationException("Git index could not be verified.");
                    if (header.StartsWith("160000 ", StringComparison.Ordinal))
                        throw new InvalidOperationException("Nested Git submodules/gitlink entries are not supported by this coordinator.");
                    HasSymlinkEntries |= header.StartsWith("120000 ", StringComparison.Ordinal);
                    unmerged |= !header.EndsWith(" 0", StringComparison.Ordinal);
                }
                var result = await RunAsync(dir, new[] { "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=all" }, cancellationToken).ConfigureAwait(false);
                return (result.Lines.Count != 0 || unmerged, unmerged);
            }
        }
    }
}
