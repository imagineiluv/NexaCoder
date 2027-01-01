using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using Xunit;

namespace NexaCoder.Tests
{
    public sealed class OwnedWorktreeTests
    {
        sealed class ApprovalPrompt : IApprovalPrompt
        {
            readonly ApprovalAnswer _answer;
            public List<PermissionRequest> Requests { get; } = new();
            public ApprovalPrompt(ApprovalAnswer answer = ApprovalAnswer.Yes) => _answer = answer;
            public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return Task.FromResult(new ApprovalDecision(_answer));
            }
        }

        sealed class GitFixture : IDisposable
        {
            readonly TempRepo _temp = new();
            public string Root { get; }
            public ApprovalPrompt Prompt { get; } = new();
            public PermissionEngine Permissions { get; }
            public GitFixture()
            {
                Root = _temp.Path_("source");
                Directory.CreateDirectory(Root);
                File.WriteAllText(Path.Combine(Root, "sample.txt"), "original\n");
                // Fixed commands in an isolated fixture; one shell avoids per-process drain overhead in RED/GREEN.
                var initialized = ProcessRunner.RunShellAsync(
                    "git -c core.hooksPath=NUL init -b main && git config core.autocrlf false && git add -- sample.txt && git -c core.hooksPath=NUL -c user.name=NexaTest -c user.email=nexa-test@example.invalid -c commit.gpgsign=false commit -m baseline",
                    Root, TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal(0, initialized.ExitCode);
                Permissions = new PermissionEngine(Array.Empty<PermissionRule>(), Prompt, true) { Root = Root };
            }

            public ProcessResult Git(string arguments, string? where = null, bool succeeds = true)
            {
                var r = ProcessRunner.RunAsync("git", "-c core.hooksPath=NUL -c core.fsmonitor=false -c core.autocrlf=false -c user.name=NexaTest -c user.email=nexa-test@example.invalid -c commit.gpgsign=false " + arguments, where ?? Root,
                    TimeSpan.FromSeconds(20), CancellationToken.None).GetAwaiter().GetResult();
                if (succeeds) Assert.Equal(0, r.ExitCode);
                return r;
            }

            public string Target(string id) => Root + ".nexacoder-" + id;
            public string Receipt(string id) => Path.Combine(Root, ".nexacoder", "owned-worktrees", id + ".json");
            public void Dispose()
            {
                // Git object files are read-only on Windows. Only the private synthetic fixture is cleaned.
                foreach (var file in Directory.EnumerateFiles(_temp.Root, "*", SearchOption.AllDirectories))
                    if (PathUtil.IsUnder(_temp.Root, file) && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                _temp.Dispose();
            }
        }

        [Fact]
        public void Worktree_is_an_explicit_command_not_a_chat_prompt()
        {
            var options = CliOptions.Parse(new[]{"worktree", "create", "task1"});
            Assert.Equal("worktree", options.Command);
            Assert.Equal(new[]{"create", "task1"}, options.Arguments);
        }

        [Fact]
        public async Task Creates_an_owned_checkout_from_committed_head_and_keeps_source_untouched()
        {
            using var f = new GitFixture();
            string before = f.Git("rev-parse HEAD").Text.Trim();
            var report = await OwnedWorktreeCoordinator.CreateAsync(f.Root, "task1", f.Permissions, CancellationToken.None);
            Assert.Equal("ready", report.State);
            Assert.Equal(before, report.BaseCommit);
            Assert.Equal(f.Target("task1"), report.Path);
            Assert.Equal("nexacoder/task/task1", report.Branch);
            Assert.True(File.Exists(f.Receipt("task1")));
            Assert.All(f.Prompt.Requests, r => Assert.True(r.EveryTime));
            Assert.Contains(f.Prompt.Requests, r => r.Action == "external_directory");
            Assert.Contains(f.Prompt.Requests, r => r.Action == PermissionEngine.CommandAction);
            Assert.Equal("original\n", File.ReadAllText(Path.Combine(report.Path, "sample.txt")));
            File.WriteAllText(Path.Combine(report.Path, "sample.txt"), "child only");
            var status = await OwnedWorktreeCoordinator.StatusAsync(f.Root, "task1", f.Permissions, CancellationToken.None);
            Assert.True(status.WorktreeDirty);
            Assert.False(status.SourceDirty);
            Assert.False(status.SourceMoved);
            Assert.Equal(before, f.Git("rev-parse HEAD").Text.Trim());
            Assert.Equal("original\n", File.ReadAllText(Path.Combine(f.Root, "sample.txt")));
        }

        [Fact]
        public async Task Clean_branch_with_unrelated_commit_requires_review()
        {
            using var f = new GitFixture();
            var report = await OwnedWorktreeCoordinator.CreateAsync(f.Root, "lineage", f.Permissions, CancellationToken.None);
            var tree = f.Git("rev-parse HEAD^{tree}", report.Path).Text.Trim();
            var unrelated = f.Git("commit-tree " + tree + " -m unrelated", report.Path).Text.Trim();
            // Change only this disposable synthetic worktree, as an operator could outside NexaCoder.
            f.Git("reset --hard " + unrelated, report.Path);
            var status = await OwnedWorktreeCoordinator.StatusAsync(f.Root, "lineage", f.Permissions, CancellationToken.None);
            Assert.NotEqual("ready", status.State);
            Assert.Contains("base", status.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(unrelated, f.Git("rev-parse HEAD", report.Path).Text.Trim());
            Assert.Equal(report.BaseCommit, f.Git("rev-parse HEAD").Text.Trim());
        }

        [Fact]
        public async Task Explicit_destination_edit_deny_stops_before_approval()
        {
            using var f = new GitFixture();
            var prompt = new ApprovalPrompt(ApprovalAnswer.No);
            var deny = new PermissionRule("edit", PathUtil.ToSlash(f.Target("destination")), PermissionEffect.Deny);
            var permissions = new PermissionEngine(new[]{deny}, prompt, true) { Root = f.Root };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "destination", permissions, CancellationToken.None));
            Assert.Contains("destination", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("policy", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(prompt.Requests);
            Assert.False(File.Exists(f.Receipt("destination")));
            Assert.False(Directory.Exists(f.Target("destination")));
        }

        [Fact]
        public async Task Dirty_source_is_refused_before_receipt_or_destination()
        {
            using var f = new GitFixture();
            File.WriteAllText(Path.Combine(f.Root, "untracked.txt"), "local work");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "dirty", f.Permissions, CancellationToken.None));
            Assert.False(File.Exists(f.Receipt("dirty")));
            Assert.False(Directory.Exists(f.Target("dirty")));
            Assert.Empty(f.Prompt.Requests);
        }

        [Fact]
        public async Task Fresh_denial_and_command_policy_deny_leave_no_receipt_or_checkout()
        {
            using var f = new GitFixture();
            var deniedPrompt = new ApprovalPrompt(ApprovalAnswer.No);
            var denied = new PermissionEngine(Array.Empty<PermissionRule>(), deniedPrompt, true) { Root = f.Root };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "denied", denied, CancellationToken.None));
            Assert.Single(deniedPrompt.Requests);
            Assert.True(deniedPrompt.Requests[0].EveryTime);
            Assert.False(File.Exists(f.Receipt("denied")));
            Assert.False(Directory.Exists(f.Target("denied")));

            var policy = new PermissionEngine(new[]{ new PermissionRule("command", "git worktree add*", PermissionEffect.Deny) },
                f.Prompt, true) { Root = f.Root };
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "policy", policy, CancellationToken.None));
            Assert.False(File.Exists(f.Receipt("policy")));
            Assert.False(Directory.Exists(f.Target("policy")));
        }

        [Fact]
        public async Task Parallel_tasks_are_distinct_and_duplicate_id_never_overwrites()
        {
            using var f = new GitFixture();
            var a = OwnedWorktreeCoordinator.CreateAsync(f.Root, "alpha", f.Permissions, CancellationToken.None);
            var b = OwnedWorktreeCoordinator.CreateAsync(f.Root, "beta", f.Permissions, CancellationToken.None);
            var both = await Task.WhenAll(a, b);
            Assert.NotEqual(both[0].Path, both[1].Path);
            Assert.NotEqual(both[0].Branch, both[1].Branch);
            foreach (var item in both) Assert.Equal("ready", item.State);
            var receipt = File.ReadAllText(f.Receipt("alpha"));
            File.WriteAllText(Path.Combine(both[0].Path, "sample.txt"), "owned edit");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "alpha", f.Permissions, CancellationToken.None));
            Assert.Equal(receipt, File.ReadAllText(f.Receipt("alpha")));
            Assert.Equal("owned edit", File.ReadAllText(Path.Combine(both[0].Path, "sample.txt")));
        }

        [Fact]
        public async Task Reports_real_conflict_and_source_head_drift_without_merging_or_cleanup()
        {
            using var f = new GitFixture();
            var report = await OwnedWorktreeCoordinator.CreateAsync(f.Root, "branch", f.Permissions, CancellationToken.None);
            File.WriteAllText(Path.Combine(f.Root, "sample.txt"), "source changed\n");
            f.Git("add -- sample.txt"); f.Git("commit -m source");
            File.WriteAllText(Path.Combine(report.Path, "sample.txt"), "child changed\n");
            f.Git("add -- sample.txt", report.Path); f.Git("commit -m child", report.Path);
            var merge = f.Git("merge main", report.Path, succeeds: false);
            Assert.NotEqual(0, merge.ExitCode);
            var status = await OwnedWorktreeCoordinator.StatusAsync(f.Root, "branch", f.Permissions, CancellationToken.None);
            Assert.True(status.SourceMoved);
            Assert.True(status.WorktreeUnmerged);
            Assert.True(status.WorktreeDirty);
            Assert.NotEqual("ready", status.State);
            Assert.Equal("source changed\n", File.ReadAllText(Path.Combine(f.Root, "sample.txt")));
            Assert.Contains("<<<<<<<", File.ReadAllText(Path.Combine(report.Path, "sample.txt")));
        }

        [Fact]
        public async Task Interrupted_receipt_is_read_only_and_foreign_destination_is_not_adopted()
        {
            using var f = new GitFixture();
            var report = await OwnedWorktreeCoordinator.CreateAsync(f.Root, "saved", f.Permissions, CancellationToken.None);
            // Simulate a lost worktree directory, preserving the Git registration and durable intent.
            Directory.Move(report.Path, f.Target("saved") + ".moved");
            var status = await OwnedWorktreeCoordinator.StatusAsync(f.Root, "saved", f.Permissions, CancellationToken.None);
            Assert.Equal("interrupted", status.State);
            Assert.False(Directory.Exists(report.Path));
            Assert.True(File.Exists(f.Receipt("saved")));
            Assert.True(Directory.Exists(report.Path + ".moved"));

            var foreign = f.Target("foreign");
            Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign, "owner.txt"), "keep");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "foreign", f.Permissions, CancellationToken.None));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(foreign, "owner.txt")));
            Assert.False(File.Exists(f.Receipt("foreign")));
        }

        [Fact]
        public async Task Svn_only_root_is_refused_without_touching_its_working_files()
        {
            using var temp = new TempRepo();
            var root = temp.Path_("svn-root");
            Directory.CreateDirectory(Path.Combine(root, ".svn"));
            var file = Path.Combine(root, "local.txt");
            File.WriteAllText(file, "uncommitted work");
            var prompt = new ApprovalPrompt();
            var permissions = new PermissionEngine(Array.Empty<PermissionRule>(), prompt, true) { Root = root };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(root, "svn", permissions, CancellationToken.None));
            Assert.Contains("Git", error.Message);
            Assert.Equal("uncommitted work", File.ReadAllText(file));
            Assert.False(Directory.Exists(Path.Combine(root, ".nexacoder")));
            Assert.False(Directory.Exists(root + ".nexacoder-svn"));
            Assert.Empty(prompt.Requests);
        }

        [Fact]
        public async Task Explicit_metadata_deny_stops_before_state_or_prompt()
        {
            using var f = new GitFixture();
            var prompt = new ApprovalPrompt(ApprovalAnswer.No);
            var permissions = new PermissionEngine(new[]{ new PermissionRule("edit", ".nexacoder/**", PermissionEffect.Deny) },
                prompt, true) { Root = f.Root };
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "metadata", permissions, CancellationToken.None));
            Assert.Contains("state", denied.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(prompt.Requests);
            Assert.False(Directory.Exists(Path.Combine(f.Root, ".nexacoder")));
            Assert.False(Directory.Exists(f.Target("metadata")));
        }

        [Fact]
        public async Task Promisor_repository_is_refused_before_approval_or_intent()
        {
            using var f = new GitFixture();
            f.Git("config remote.origin.promisor true");
            var prompt = new ApprovalPrompt(ApprovalAnswer.No);
            var permissions = new PermissionEngine(Array.Empty<PermissionRule>(), prompt, true) { Root = f.Root };
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "promisor", permissions, CancellationToken.None));
            Assert.Contains("partial", denied.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(prompt.Requests);
            Assert.False(File.Exists(f.Receipt("promisor")));
            Assert.False(Directory.Exists(f.Target("promisor")));
        }

        [Theory]
        [InlineData("con")]
        [InlineData("nul")]
        [InlineData("com1")]
        [InlineData("task\n")]
        public async Task Reserved_device_names_and_nonterminal_matches_are_rejected_before_git(string id)
        {
            using var temp = new TempRepo();
            var prompt = new ApprovalPrompt();
            var permissions = new PermissionEngine(Array.Empty<PermissionRule>(), prompt, true) { Root = temp.Root };
            await Assert.ThrowsAsync<ArgumentException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(temp.Root, id, permissions, CancellationToken.None));
            Assert.Empty(prompt.Requests);
            Assert.False(Directory.Exists(Path.Combine(temp.Root, ".nexacoder")));
        }

        [Fact]
        public async Task A_locked_branch_ref_leaves_durable_intent_without_retry_or_cleanup()
        {
            using var f = new GitFixture();
            var lockDir = Path.Combine(f.Root, ".git", "refs", "heads", "nexacoder", "task");
            Directory.CreateDirectory(lockDir);
            var lockFile = Path.Combine(lockDir, "locked.lock");
            File.WriteAllText(lockFile, "synthetic existing lock");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(f.Root, "locked", f.Permissions, CancellationToken.None));
            Assert.True(File.Exists(f.Receipt("locked")));
            Assert.Equal("synthetic existing lock", File.ReadAllText(lockFile));
            string receipt = File.ReadAllText(f.Receipt("locked"));
            var report = await OwnedWorktreeCoordinator.StatusAsync(f.Root, "locked", f.Permissions, CancellationToken.None);
            Assert.NotEqual("ready", report.State);
            Assert.Equal(receipt, File.ReadAllText(f.Receipt("locked")));
            Assert.Equal("synthetic existing lock", File.ReadAllText(lockFile));
            Assert.Equal("original\n", File.ReadAllText(Path.Combine(f.Root, "sample.txt")));
        }

        [Fact]
        public async Task Configured_checkout_filter_and_hook_are_not_executed_by_coordination()
        {
            using var f = new GitFixture();
            const string pointer = "version https://git-lfs.github.com/spec/v1\noid sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\nsize 123\n";
            File.WriteAllText(Path.Combine(f.Root, "sample.txt"), pointer);
            File.WriteAllText(Path.Combine(f.Root, ".gitattributes"), "sample.txt filter=fixture\n");
            f.Git("add -- .gitattributes sample.txt");
            f.Git("commit -m attributes");
            // An active required filter or failing post-checkout hook would make a normal checkout fail.
            f.Git("config filter.fixture.clean false");
            f.Git("config filter.fixture.smudge false");
            f.Git("config filter.fixture.required true");
            File.WriteAllText(Path.Combine(f.Root, ".git", "hooks", "post-checkout"), "#!/bin/sh\nexit 1\n");
            var report = await OwnedWorktreeCoordinator.CreateAsync(f.Root, "safe", f.Permissions, CancellationToken.None);
            Assert.Equal("ready", report.State);
            Assert.Equal(pointer, File.ReadAllText(Path.Combine(report.Path, "sample.txt")));
            Assert.Contains("filter", report.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("pointer", report.Detail, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("../escape")]
        [InlineData("UPPER")]
        [InlineData("x;echo")]
        public async Task Invalid_task_ids_and_pre_cancel_are_refused(string id)
        {
            using var temp = new TempRepo();
            var prompt = new ApprovalPrompt();
            var permissions = new PermissionEngine(Array.Empty<PermissionRule>(), prompt, true) { Root = temp.Root };
            await Assert.ThrowsAsync<ArgumentException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(temp.Root, id, permissions, CancellationToken.None));
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OwnedWorktreeCoordinator.CreateAsync(temp.Root, "cancel", permissions, stop.Token));
            Assert.False(Directory.Exists(Path.Combine(temp.Root, ".nexacoder")));
            Assert.False(Directory.Exists(temp.Root + ".nexacoder-cancel"));
            Assert.Empty(prompt.Requests);
        }
    }
}
