using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Text;
using Xunit;

namespace NexaCoder.Tests
{
    public class NativeFileOperationTests
    {
        [Fact]
        public async Task Stat_without_shell_or_content_and_copy_preserves_exact_bytes_and_tracks_creation()
        {
            using var repo = new TempRepo();
            var source=repo.Write("fixtures/source.xml", "<x/>\r\n<!-- test -->\n", new UTF8Encoding(true));
            var context=repo.Context();
            var tools=NexaCoder.Tools.StandardTools.Create();
            var stat=tools.Find("file_info");
            Assert.NotNull(stat);
            var info=await stat!.Run(context,new {path="fixtures/source.xml"});
            Assert.False(info.IsError);
            Assert.Contains(new FileInfo(source).Length.ToString(System.Globalization.CultureInfo.InvariantCulture),info.Output);
            Assert.DoesNotContain("<!-- test -->",info.Output);
            var copy=tools.Find("copy_file");
            Assert.NotNull(copy);
            var result=await copy!.Run(context,new {source="fixtures/source.xml",path="new/clone.xml"});
            Assert.False(result.IsError,result.Output);
            var destination=repo.Path_("new/clone.xml");
            Assert.Equal(File.ReadAllBytes(source),File.ReadAllBytes(destination));
            Assert.Contains(context.Backups.Changes,c=>c.Target==destination&&c.Backup is null);
            Assert.True(context.Tracker.HasRead(destination));
            Assert.True((await copy.Run(context,new {source="fixtures/source.xml",path="new/clone.xml"})).IsError);
            Assert.Equal(File.ReadAllBytes(source),File.ReadAllBytes(destination));
        }

        [Fact]
        public async Task Copy_refuses_traversal_protected_source_destination_and_executable_or_mixed_extensions()
        {
            using var repo=new TempRepo();
            using var outside=new TempRepo();
            repo.Write("source.txt","ok");
            repo.Write(".env.txt","secret");
            repo.Write(".git/internal.txt","secret");
            repo.Write("program.ps1","echo bad");
            outside.Write("in.txt","not authorized");
            var context=repo.Context();
            var copy=NexaCoder.Tools.StandardTools.Create().Find("copy_file");
            Assert.NotNull(copy);
            foreach(var pair in new[]{
                (source:outside.Path_("in.txt"),path:"copy.txt"),
                (source:"source.txt",path:outside.Path_("copy.txt")),
                (source:".env.txt",path:"copy.txt"),
                (source:".git/internal.txt",path:"copy.txt"),
                (source:"source.txt",path:".git/copy.txt"),
                (source:"source.txt",path:"../escape.txt"),
                (source:"program.ps1",path:"other.ps1"),
                (source:"source.txt",path:"different.xml")})
                Assert.True((await copy!.Run(context,new {pair.source,pair.path})).IsError);
            Assert.Empty(context.Backups.Changes);
            Assert.False(File.Exists(repo.Path_("copy.txt")));
        }

        [Fact]
        public async Task Copy_respects_read_denial_edit_denial_and_reparse_points()
        {
            using var repo=new TempRepo();
            using var outside=new TempRepo();
            repo.Write("source.txt","ok");
            outside.Write("in.txt","outside");
            var copy=NexaCoder.Tools.StandardTools.Create().Find("copy_file");
            Assert.NotNull(copy);
            var noRead=repo.Context(rules:new[]{new PermissionRule("read","source.txt",PermissionEffect.Deny)});
            Assert.True((await copy!.Run(noRead,new {source="source.txt",path="copy.txt"})).IsError);
            var noEdit=repo.Context(rules:new[]{new PermissionRule("edit","copy.txt",PermissionEffect.Deny)});
            Assert.True((await copy.Run(noEdit,new {source="source.txt",path="copy.txt"})).IsError);
            Assert.False(File.Exists(repo.Path_("copy.txt")));

            var link=repo.Path_("linked");
            using(var made=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",$"/c mklink /J \"{link}\" \"{outside.Root}\"") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true})!)
            {
                made.StandardOutput.ReadToEnd();made.WaitForExit();Assert.Equal(0,made.ExitCode);
            }
            try
            {
                Assert.True((await copy.Run(repo.Context(),new {source="linked/in.txt",path="copy.txt"})).IsError);
                Assert.True((await copy.Run(repo.Context(),new {source="source.txt",path="linked/out.txt"})).IsError);
                Assert.False(File.Exists(outside.Path_("out.txt")));
            }
            finally{Directory.Delete(link);}
        }

        sealed class DuringApproval : IApprovalPrompt
        {
            readonly Action _change;
            public DuringApproval(Action change) => _change=change;
            public Task<ApprovalDecision> AskAsync(PermissionRequest request,System.Threading.CancellationToken cancellationToken)
            {
                if(request.Action=="edit")_change();
                return Task.FromResult(new ApprovalDecision(ApprovalAnswer.Yes));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Copy_rechecks_source_and_destination_after_approval(bool changeSource)
        {
            using var repo=new TempRepo();
            repo.Write("source.txt","original");
            var context=repo.Context(autoApprove:false,prompt:new DuringApproval(()=>repo.Write(changeSource?"source.txt":"copy.txt","external")));
            var tool=NexaCoder.Tools.StandardTools.Create().Find("copy_file")!;
            Assert.True((await tool.Run(context,new {source="source.txt",path="copy.txt"})).IsError);
            Assert.Empty(context.Backups.Changes);
            if(changeSource)Assert.False(File.Exists(repo.Path_("copy.txt")));
            else Assert.Equal("external",repo.Read("copy.txt"));
        }

        [Fact]
        public void Stat_is_available_in_plan_but_copy_is_not()
        {
            var names=NexaCoder.Tools.StandardTools.Create().ForMode(NexaCoder.Core.Tools.AgentMode.Plan).Select(t=>t.Name);
            Assert.Contains("file_info",names);
            Assert.DoesNotContain("copy_file",names);
        }
        [Theory]
        [InlineData("powershell -NoProfile -Command \"Get-Date; Get-ChildItem\"")]
        [InlineData("cmd /c \"echo a & echo b\"")]
        [InlineData("cmd /v:on /c echo !HOME!")]
        [InlineData("powershell -Command \"Get-Date")]
        [InlineData("echo %PATH%")]
        [InlineData("pwsh -EncodedCommand RwBlAHQALQBEAGEAdABlAA==")]
        public async Task Shell_chaining_and_substitution_cannot_be_remembered(string command)
        {
            using var repo=new TempRepo();
            var prompt=new FixedApproval(ApprovalAnswer.Always);
            var ctx=repo.Context(prompt:prompt);
            var request=new PermissionRequest("command",command,"Run",null){Scope=repo.Root};
            Assert.True((await ctx.Permissions.RequestAsync(request,default)).Allowed);
            Assert.True((await ctx.Permissions.RequestAsync(request,default)).Allowed);
            Assert.Equal(2,prompt.Requests.Count);
            Assert.All(prompt.Requests,r=>Assert.Equal(RememberApproval.Never,r.Remember));
        }
    }
    public class GlobTests
    {
        [Theory]
        [InlineData("*.cs", "a.cs", true)]
        [InlineData("*.cs", "src/a.cs", false)]
        [InlineData("**/*.cs", "a.cs", true)]
        [InlineData("**/*.cs", "src/deep/a.cs", true)]
        [InlineData("src/**", "src/x/y.txt", true)]
        [InlineData("src/**/*Service.cs", "src/A/OrderService.cs", true)]
        [InlineData("**/.env", ".env", true)]
        [InlineData("**/.env", "config/.env", true)]
        [InlineData("**/.env.*", "config/.env.local", true)]
        [InlineData("**/*.{pfx,key}", "certs/a.key", true)]
        [InlineData("**/*.{pfx,key}", "certs/a.pem", false)]
        [InlineData("file?.txt", "file1.txt", true)]
        [InlineData("[ab].txt", "b.txt", true)]
        [InlineData("*", "external_directory", true)]
        public void Matches(string pattern, string path, bool expected) => Assert.Equal(expected, Glob.IsMatch(pattern, path));
    }

    public class FileWalkerTests
    {
        [Fact]
        public void Honors_nested_gitignore_negation_and_skipped_folders()
        {
            using var repo = new TempRepo();
            repo.Write(".gitignore", "*.log\n/build/\nsecret*\n!secret.keep\n");
            repo.Write("src/.gitignore", "generated/\n");
            repo.Write("a.cs", "");
            repo.Write("debug.log", "");
            repo.Write("build/out.txt", "");
            repo.Write("lib/build/keep.txt", "");
            repo.Write("secret.txt", "");
            repo.Write("secret.keep", "");
            repo.Write("src/b.cs", "");
            repo.Write("src/generated/g.cs", "");
            repo.Write("bin/x.dll", "");
            repo.Write("node_modules/p/index.js", "");

            var files = new FileWalker(repo.Root).EnumerateFiles(repo.Root)
                .Select(f => PathUtil.Relative(repo.Root, f))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(new[] { ".gitignore", "a.cs", "lib/build/keep.txt", "secret.keep", "src/.gitignore", "src/b.cs" }, files);
        }

        [Fact]
        public void Every_kind_of_ignore_line_means_what_it_does_to_git()
        {
            using var repo = new TempRepo();
            repo.Write(".gitignore", "obj2\n*.LOG\nTemp*\n~$*\n*.tmp.*\n/only-here.txt\ndocs/*.pdf\n**/cache/\na**z\nlogs[0-9]\n!keep.log\n");
            foreach (var file in new[]
            {
                "OBJ2/a.cs", "src/obj2", "x.log", "src/y.Log", "src/keep.log", "src/temporary.cs", "src/a.temp", "~$book.xlsx", "src/b.tmp.cs", "only-here.txt",
                "src/only-here.txt", "docs/a.pdf", "docs/deep/b.pdf", "src/deep/cache/c.cs", "src/cache", "abcz", "logs1/d.cs", "logsx/e.cs",
            }) repo.Write(file, "x");

            var files = new FileWalker(repo.Root).EnumerateFiles(repo.Root).Select(f => PathUtil.Relative(repo.Root, f)).OrderBy(f => f, StringComparer.Ordinal);
            Assert.Equal(new[] { ".gitignore", "docs/deep/b.pdf", "logsx/e.cs", "src/a.temp", "src/cache", "src/keep.log", "src/only-here.txt" }, files);
        }

        [Fact]
        public void Links_are_not_followed_and_files_come_with_their_time()
        {
            using var repo = new TempRepo();
            using var other = new TempRepo();
            var file = repo.Write("src/a.cs", "x");
            var time = new DateTime(2026, 3, 4, 5, 6, 8, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, time);
            other.Write("secret.cs", "x");
            var link = repo.Path_("src/linked");
            using (var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{other.Root}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                made.StandardOutput.ReadToEnd();
                made.WaitForExit();
            }

            Assert.True(File.Exists(Path.Combine(link, "secret.cs")));
            var walker = new FileWalker(repo.Root);
            var found = Assert.Single(walker.Files(repo.Root));
            Assert.Equal(file, found.Path);
            Assert.Equal(time, found.ModifiedUtc);
            Assert.Empty(walker.EnumerateFiles(link));
            Assert.Empty(walker.EnumerateSkipped(repo.Root));

            // Shown as what it is called here; using it is refused.
            var context = repo.Context();
            Assert.Equal("src/linked/secret.cs", context.Display(Path.Combine(link, "secret.cs")));
            Assert.False(context.IsInsideRoot(Path.Combine(link, "secret.cs")));
            Directory.Delete(link); // the link alone
            Assert.True(File.Exists(other.Path_("secret.cs")));
        }

        [Theory]
        [InlineData(@"C:\repo", @"C:\repo\src\A.cs", "src/A.cs")]
        [InlineData(@"C:\repo", @"c:\REPO\src\A.cs", "src/A.cs")]
        [InlineData(@"C:\", @"C:\src\A.cs", "src/A.cs")]
        [InlineData(@"C:\repo", @"C:\repository\A.cs", null)]
        [InlineData(@"C:\repo", @"C:\repo", null)]
        public void What_lies_below_a_folder_goes_by_the_text(string folder, string path, string? below)
        {
            Assert.Equal(below is not null, PathUtil.IsBelow(folder, path));
            if (below is not null) Assert.Equal(below, PathUtil.Below(folder, path));
            if (folder.Length > 3) Assert.Equal(PathUtil.Relative(folder, path), PathUtil.Below(folder, path));
        }

        [Fact]
        public void IsIgnored_checks_single_paths()
        {
            using var repo = new TempRepo();
            repo.Write(".gitignore", "*.tmp\n");
            repo.Write("src/x.tmp", "");
            repo.Write("src/x.cs", "");
            var walker = new FileWalker(repo.Root);

            Assert.True(walker.IsIgnored(repo.Path_("src/x.tmp")));
            Assert.False(walker.IsIgnored(repo.Path_("src/x.cs")));
            Assert.True(walker.IsIgnored(repo.Path_("obj/Debug/a.cs")));
        }
    }

    public class TextFileTests
    {
        [Fact]
        public void Round_trips_crlf_and_utf8_bom()
        {
            using var repo = new TempRepo();
            var path = repo.Write("a.cs", "line1\r\nline2\r\n", new UTF8Encoding(true));

            var content = TextFile.Read(path);
            Assert.Equal("line1\nline2\n", content.Text);
            Assert.True(content.Format.Bom);
            Assert.Equal("\r\n", content.Format.NewLine);

            TextFile.Write(path, content.Text.Replace("line2", "changed"), content.Format);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.SubArray(0, 3));
            Assert.Equal("line1\r\nchanged\r\n", Encoding.UTF8.GetString(bytes.SubArray(3)));
        }

        [Fact]
        public void Reads_and_writes_cp949_files_without_converting_them()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var cp949 = Encoding.GetEncoding(949);
            using var repo = new TempRepo();
            var path = Path.Combine(repo.Root, "kor.cs");
            File.WriteAllBytes(path, cp949.GetBytes("// 한글 주석\nint x = 1;\n"));
            int previous = TextFile.FallbackCodePage;
            TextFile.FallbackCodePage = 949;
            try
            {
                var content = TextFile.Read(path);
                Assert.Contains("한글 주석", content.Text);
                Assert.Equal(949, content.Format.Encoding.CodePage);

                TextFile.Write(path, content.Text.Replace("1", "2"), content.Format);
                Assert.Equal("// 한글 주석\nint x = 2;\n", cp949.GetString(File.ReadAllBytes(path)));

                var ex = Assert.Throws<InvalidOperationException>(() => TextFile.Write(path, "😀", content.Format));
                Assert.Contains("cannot store", ex.Message);
            }
            finally
            {
                TextFile.FallbackCodePage = previous;
            }
        }

        [Fact]
        public void Detects_binary_content() => Assert.True(TextFile.LooksBinary(new byte[] { 0x4D, 0x5A, 0x00, 0x01 }));
    }

    public class PermissionTests
    {

        sealed class PendingApproval : IApprovalPrompt
        {
            readonly TaskCompletionSource<ApprovalDecision> _answer=new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<bool> Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly System.Collections.Concurrent.ConcurrentQueue<PermissionRequest> Requests=new();
            public Task<ApprovalDecision> AskAsync(PermissionRequest request,System.Threading.CancellationToken ct)
            {
                Requests.Enqueue(request);
                if(Requests.Count>1)return Task.FromResult(new ApprovalDecision(ApprovalAnswer.No));
                ct.Register(()=>_answer.TrySetCanceled());
                Entered.TrySetResult(true);
                return _answer.Task;
            }
            public void Answer()=>_answer.TrySetResult(new ApprovalDecision(ApprovalAnswer.Yes));
        }


        [Fact]
        public async Task Read_only_mcp_is_remembered_only_after_explicit_always_and_fresh_runs_still_ask()
        {
            var prompt=new FixedApproval(ApprovalAnswer.Always);
            var engine=new PermissionEngine(Array.Empty<PermissionRule>(),prompt,true);
            var inspect=new PermissionRequest("mcp","testbench/tb_profiles","List profiles",null);
            Assert.True((await engine.RequestAsync(inspect,default)).Allowed);
            Assert.True((await engine.RequestAsync(inspect,default)).Allowed);
            Assert.Single(prompt.Requests);
            Assert.Contains("MCP",prompt.Requests[0].ApprovalReason);
            var run=new PermissionRequest("mcp","testbench/tb_run_case","Execute",null){EveryTime=true};
            Assert.True((await engine.RequestAsync(run,default)).Allowed);
            Assert.True((await engine.RequestAsync(run,default)).Allowed);
            Assert.Equal(3,prompt.Requests.Count);
            Assert.All(prompt.Requests.Skip(1),r=>Assert.Equal(RememberApproval.Never,r.Remember));
        }

        [Fact]
        public void Goal_attempt_switch_follows_parent_until_disposed()
        {
            var main=new PermissionEngine(Array.Empty<PermissionRule>(),null,false);
            var copy=new PermissionEngine(Array.Empty<PermissionRule>(),null,true);
            using(copy.FollowAutoApprove(main))
            {
                Assert.False(copy.AutoApprove);
                main.AutoApprove=true;Assert.True(copy.AutoApprove);
                main.AutoApprove=false;Assert.False(copy.AutoApprove);
            }
            main.AutoApprove=true;Assert.False(copy.AutoApprove);
        }

        [Fact]
        public async Task Turning_on_auto_approve_releases_a_pending_ordinary_edit_without_manual_answer()
        {
            var prompt=new PendingApproval();
            var engine=new PermissionEngine(Array.Empty<PermissionRule>(),prompt,false);
            using var stop=new System.Threading.CancellationTokenSource(Patience.Long);
            Task<PermissionResult> pending=engine.RequestAsync(new PermissionRequest("edit","src/ordinary.cs","Edit",null),stop.Token);
            await prompt.Entered.Task;
            engine.AutoApprove=true;
            try
            {
                Assert.Same(pending,await Task.WhenAny(pending,Task.Delay(Patience.Long)));
                Assert.True((await pending).Allowed);
                Assert.Single(prompt.Requests);
                Assert.Empty(engine.Approvals); // the switch is not an Always rule
            }
            finally {stop.Cancel();try{await pending;}catch(OperationCanceledException){}}
        }

        [Fact]
        public async Task Queued_ordinary_request_rechecks_live_auto_approve_after_explicit_command_finishes()
        {
            var prompt=new PendingApproval();
            var engine=new PermissionEngine(Array.Empty<PermissionRule>(),prompt,false);
            var command=engine.RequestAsync(new PermissionRequest("command","git status","Command",null),default);
            await prompt.Entered.Task;
            var edit=engine.RequestAsync(new PermissionRequest("edit","src/a.cs","Edit",null),default);
            engine.AutoApprove=true;
            Assert.False(command.IsCompleted);
            prompt.Answer();
            Assert.True((await command).Allowed);
            Assert.True((await edit).Allowed);
            Assert.Single(prompt.Requests);
        }

        [Theory]
        [InlineData("edit",".env",false)]
        [InlineData("edit","src/a.cs",true)]
        [InlineData("command","git status",false)]
        [InlineData("command","git status && echo x",false)]
        [InlineData("mcp","testbench/run_case",true)]
        public async Task Protected_approval_remains_pending_when_auto_approve_is_enabled(string action,string resource,bool everyTime)
        {
            var prompt=new PendingApproval();
            var engine=new PermissionEngine(Array.Empty<PermissionRule>(),prompt,false);
            var pending=engine.RequestAsync(new PermissionRequest(action,resource,"Protected",null){EveryTime=everyTime},default);
            await prompt.Entered.Task;
            engine.AutoApprove=true;
            Assert.NotSame(pending,await Task.WhenAny(pending,Task.Delay(100)));
            prompt.Answer();
            Assert.True((await pending).Allowed);
            Assert.Single(prompt.Requests);
        }


        [Fact]
        public void Defaults_allow_reads_but_ask_for_secrets_edits_and_external_paths()
        {
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), null, autoApprove: false);
            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "src/a.cs"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", ".env"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", "config/.env.production"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("edit", "src/a.cs"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", ".git/config"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("external_directory", "C:/other/file.cs"));
        }

        [Fact]
        public void Last_matching_rule_wins()
        {
            var engine = new PermissionEngine(
                new PermissionRule[] { new PermissionRule("edit", "src/**", PermissionEffect.Allow), new PermissionRule("edit", "src/Generated/**", PermissionEffect.Deny) },
                null,
                autoApprove: false);
            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("edit", "src/a.cs"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", "src/Generated/b.cs"));
        }

        [Fact]
        public async Task Deny_and_secret_fences_cannot_be_overridden_by_later_allow_or_autoapproval()
        {
            var engine = new PermissionEngine(new[] {
                new PermissionRule("edit", "src/**", PermissionEffect.Deny),
                new PermissionRule("edit", "**", PermissionEffect.Allow),
                new PermissionRule("read", "**", PermissionEffect.Allow),
            }, null, autoApprove: true);
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", "src/a.cs"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", ".git/config"));
            Assert.False((await engine.RequestAsync(new PermissionRequest("read", "config/.env", "Read", null), default)).Allowed);
            Assert.False((await engine.RequestAsync(new PermissionRequest("command", "git status", "Run", null), default)).Allowed);
        }

        [Fact]
        public async Task Repository_rules_never_expand_owner_permission_and_can_force_approval()
        {
            using var repo = new TempRepo();
            var app = repo.Write("app/owner.json", "{\"autoApprove\":true,\"defaultPermissions\":{\"edit\":\"deny\",\"read\":\"allow\"}}");
            repo.Write("nexacoder.json", "{\"permissions\":[{\"action\":\"edit\",\"path\":\"**\",\"effect\":\"allow\"},{\"action\":\"read\",\"path\":\"restricted.txt\",\"effect\":\"ask\"}]}");
            var config = NexaConfig.Load(repo.Root, appConfigPath: app);
            var engine = new PermissionEngine(config.Permissions, null, config.AutoApprove, config.DefaultPermissions);
            Assert.False((await engine.RequestAsync(new PermissionRequest("edit", "a.txt", "Edit", null), default)).Allowed);
            Assert.False((await engine.RequestAsync(new PermissionRequest("read", "restricted.txt", "Read", null), default)).Allowed);
            Assert.True((await engine.RequestAsync(new PermissionRequest("read", "ordinary.txt", "Read", null), default)).Allowed);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Cli_refs_respects_owner_default_read_deny_even_with_yes(bool yes)
        {
            using var repo = new TempRepo();
            var owner = repo.Write("owner-settings.json", "{\"defaultPermissions\":{\"read\":\"deny\"},\"autoApprove\":false}");
            var args = new System.Collections.Generic.List<string> { "refs", "--root", repo.Root, "--config", owner, "NoSuchSymbol" };
            if (yes) args.Add("-y");
            var code = await NexaCoder.Cli.CodeCommands.RefsAsync(NexaCoder.Cli.CliOptions.Parse(args.ToArray()));
            // On an empty repository an authorized absent-symbol lookup returns 0.
            // A denied read must stop before semantic search regardless of -y.
            Assert.Equal(1, code);
        }

        [Fact]
        public async Task Command_approval_is_scoped_to_directory_and_audit_is_redacted()
        {
            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), prompt, autoApprove: true);
            var first = new PermissionRequest("command", "cmd private-value", "Run", "private-preview") { Scope = "first" };
            Assert.True((await engine.RequestAsync(first, default)).Allowed);
            Assert.True((await engine.RequestAsync(first, default)).Allowed);
            Assert.True((await engine.RequestAsync(first with { Scope = "second" }, default)).Allowed);
            Assert.Equal(2, prompt.Requests.Count);
            engine.RecordExecution(first, 0);
            Assert.Equal(4, engine.Audit.Count);
            Assert.All(engine.Audit, a => Assert.DoesNotContain("private-", a.ToString()));
            Assert.Equal("exit-0", engine.Audit.Last().Outcome);
        }

        [Fact]
        public async Task Always_answer_is_remembered_but_never_overrides_deny()
        {
            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), prompt, autoApprove: false);

            Assert.True((await engine.RequestAsync(new PermissionRequest("edit", "a.cs", "Edit", null), default)).Allowed);
            Assert.True((await engine.RequestAsync(new PermissionRequest("edit", "b.cs", "Edit", null), default)).Allowed);
            Assert.Single(prompt.Requests);
            Assert.False((await engine.RequestAsync(new PermissionRequest("edit", ".git/HEAD", "Edit", null), default)).Allowed);
        }

        [Fact]
        public void Default_permissions_change_actions_but_keep_protections()
        {
            var engine = new PermissionEngine(
                new PermissionRule[] { new PermissionRule("command", "git push*", PermissionEffect.Deny) },
                null,
                autoApprove: false,
                new System.Collections.Generic.Dictionary<string, PermissionEffect> { ["Edit"] = PermissionEffect.Allow, ["command"] = PermissionEffect.Allow, ["read"] = PermissionEffect.Deny });

            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("edit", "src/a.cs"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", ".git/config"));
            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("command", "dotnet --info"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("command", "msbuild App.csproj && bin\\App.exe"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("command", "git push origin main"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("read", ".env"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("mcp_start", "docs"));
            Assert.Equal(PermissionEffect.Allow, engine.DefaultEffects["edit"]);
        }

        [Fact]
        public void Set_default_applies_from_then_on_and_rejects_unknown_actions()
        {
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), null, autoApprove: false);
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("command", "dir"));

            engine.SetDefault("Command", PermissionEffect.Allow);
            engine.SetDefault("edit", PermissionEffect.Deny);

            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("command", "dir"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", "src/a.cs"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", ".env"));
            Assert.Throws<ArgumentException>(() => engine.SetDefault("bash", PermissionEffect.Allow));
            Assert.Throws<ArgumentException>(() => new PermissionEngine(Array.Empty<PermissionRule>(), null, false,
                new System.Collections.Generic.Dictionary<string, PermissionEffect> { ["mcp_start"] = PermissionEffect.Allow }));
        }

        [Fact]
        public async Task Denial_includes_user_feedback()
        {
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), new FixedApproval(ApprovalAnswer.No, "use the existing helper"), autoApprove: false);
            var result = await engine.RequestAsync(new PermissionRequest("edit", "a.cs", "Edit", null), default);
            Assert.False(result.Allowed);
            Assert.Contains("use the existing helper", result.Reason);
        }
    }

    public class LineDiffTests
    {
        [Fact]
        public void Produces_hunks_with_context_and_counts()
        {
            var oldText = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line {i}")) + "\n";
            var newText = oldText.Replace("line 5\n", "line five\n").Replace("line 18\n", "");

            var diff = LineDiff.Unified(oldText, newText, "a.txt");

            Assert.Equal(1, diff.Added);
            Assert.Equal(2, diff.Removed);
            Assert.Contains("@@ -3,5 +3,5 @@", diff.Text);
            Assert.Contains("-line 5\n+line five\n", diff.Text);
            Assert.Contains("-line 18\n", diff.Text);
            Assert.DoesNotContain("line 10", diff.Text);
        }
    }

    public class ConfigTests
    {
        [Fact]
        public void Yaml_selects_model_specific_client_profile_without_weakening_permissions_or_forcing_server_parameters()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.yaml", "llm:\n  model: openai/gpt-oss-20b\n  contextWindow: 32768\nagent:\n  modelProfiles:\n    '*gpt-oss*': gpt-oss\n    'openai/gpt-oss-120b': full\n  nextStepHints: auto\nautoApprove: true\ndefaultPermissions:\n  edit: allow\n");
            var config = NexaConfig.Load(repo.Root);
            Assert.Equal("openai/gpt-oss-20b", config.Llm.Model);
            Assert.Equal("gpt-oss", ModelProfile.For(config).Name);
            Assert.True(NextStep.IsOn(config));
            config.Agent.NextStepHints = "off";
            Assert.False(NextStep.IsOn(config));
            Assert.Empty(ModelProfile.For(config).WithoutTools);
            Assert.Null(config.Llm.ReasoningEffort);
            Assert.False(config.AutoApprove);
            Assert.False(config.DefaultPermissions.ContainsKey("edit"));
            config.Llm.Model = "openai/gpt-oss-120b";
            Assert.Equal("full", ModelProfile.For(config).Name);
            config.Llm.Model = "Qwen/Qwen3-8B";
            Assert.Equal("small", ModelProfile.For(config).Name);
            config.Agent.Profile = "full";
            Assert.Equal("full", ModelProfile.For(config).Name);
        }

        [Theory]
        [InlineData("agent:\n  modelProfiles:\n    '*gpt-oss*': unknown\n")]
        [InlineData("agent:\n  modelProfiles:\n    '*****gpt-oss': full\n")]
        public void Invalid_model_profile_rules_fail_clearly(string yaml)
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.yaml", yaml);
            Assert.Contains("agent.modelProfiles", Assert.Throws<InvalidDataException>(() => NexaConfig.Load(repo.Root)).Message);
        }

        [Fact]
        public void Json_remains_preferred_and_explicit_yaml_overrides_only_specified_settings()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{\"llm\":{\"model\":\"qwen3-8b\",\"contextWindow\":16384}}");
            repo.Write("nexacoder.yaml", "llm:\n  model: ignored-file\n");
            var extra = repo.Write("override.yml", "llm:\n  model: gpt-oss-20b\nagent:\n  profile: full\n");
            Assert.Equal("qwen3-8b", NexaConfig.Load(repo.Root).Llm.Model);
            var config = NexaConfig.Load(repo.Root, extra);
            Assert.Equal("gpt-oss-20b", config.Llm.Model);
            Assert.Equal(16384, config.Llm.ContextWindow);
            Assert.Equal("full", ModelProfile.For(config).Name);
        }

        [Theory]
        [InlineData("llm: &model { model: gpt-oss-20b }\nagent: *model\n")]
        [InlineData("llm: { model: qwen3-8b, Model: gpt-oss-20b }\n")]
        [InlineData("llm: !evil { model: gpt-oss-20b }\n")]
        [InlineData("llm: { model: qwen3-8b }\n---\nllm: { model: gpt-oss-20b }\n")]
        public void Unsafe_or_ambiguous_yaml_is_not_accepted(string yaml)
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.yaml", yaml);
            var message = Assert.Throws<InvalidDataException>(() => NexaConfig.Load(repo.Root)).Message;
            Assert.Contains("nexacoder.yaml: line ", message);
        }

        [Fact]
        public void A_mistake_in_yaml_is_said_with_its_line()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.yaml", "llm:\n  model: qwen3-8b\n  model: gpt-oss-20b\n");
            Assert.Contains("nexacoder.yaml: line 3: 'model' is there twice", Assert.Throws<InvalidDataException>(() => NexaConfig.Load(repo.Root)).Message);
            repo.Write("nexacoder.yaml", "llm:\n  model: \"qwen3-8b\n");
            Assert.Contains("nexacoder.yaml: line ", Assert.Throws<InvalidDataException>(() => NexaConfig.Load(repo.Root)).Message);
        }

        [Fact]
        public void A_yaml_file_next_to_a_json_file_is_said_to_be_unused()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.yml", "llm:\n  model: gpt-oss-20b\n");
            Assert.Equal(repo.Path_("nexacoder.yml"), NexaConfig.ExistingFile(repo.Path_("nexacoder.json")));
            Assert.Empty(NexaConfig.Load(repo.Root).Notices);
            repo.Write("nexacoder.json", "{}");
            Assert.Equal(repo.Path_("nexacoder.json"), NexaConfig.ExistingFile(repo.Path_("nexacoder.json")));
            Assert.Contains("nexacoder.yml is not read", Assert.Single(NexaConfig.Load(repo.Root).Notices));
        }

        [Fact]
        public void Project_config_merges_deeply_and_appends_permissions()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", @"{
  // comments and trailing commas are allowed
  ""llm"": { ""model"": ""qwen3-coder"", ""contextWindow"": ""65536"", ""extraBody"": { ""top_k"": 20 }, },
  ""permissions"": [ { ""action"": ""edit"", ""path"": ""src/**"", ""effect"": ""allow"" } ],
}");
            var extra = repo.Write("extra.json", "{ \"llm\": { \"temperature\": 0.7 }, \"permissions\": [ { \"action\": \"edit\", \"path\": \"**/*.g.cs\", \"effect\": \"deny\" } ] }");

            var config = NexaConfig.Load(repo.Root, extra);

            Assert.Equal("qwen3-coder", config.Llm.Model);
            Assert.Equal(65536, config.Llm.ContextWindow);
            Assert.Equal(0.7, config.Llm.Temperature);
            Assert.Equal("http://127.0.0.1:8080/v1", config.Llm.BaseUrl);
            Assert.Equal(20, config.Llm.ExtraBody!["top_k"]!.GetValue<int>());
            Assert.Single(config.Permissions);
            Assert.Equal(PermissionEffect.Deny, config.Permissions[0].Effect);
        }

        [Fact]
        public void Application_config_is_read_first_and_the_repository_overrides_it()
        {
            using var app = new TempRepo();
            using var repo = new TempRepo();
            var appConfig = app.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"http://10.0.0.5:8000/v1\", \"model\": \"gpt-oss-120b\", \"harmonyStopTokens\": false } }");
            var repoConfig = repo.Write("nexacoder.json", "{ \"llm\": { \"model\": \"qwen3-coder\" }, \"mcpServers\": { \"docs\": { \"command\": \"docs.exe\" } } }");
            var sources = new System.Collections.Generic.List<string>();

            var config = NexaConfig.Load(repo.Root, null, sources, appConfig);

            Assert.Equal("http://10.0.0.5:8000/v1", config.Llm.BaseUrl);
            Assert.Equal("qwen3-coder", config.Llm.Model);
            Assert.False(config.Llm.HarmonyStopTokens);
            Assert.Equal(new[] { "docs" }, config.RepositoryMcpServers);
            Assert.Equal(appConfig, sources.First());
            Assert.Equal(repoConfig, sources.Last());
        }

        [Fact]
        public void Running_in_the_application_folder_reads_its_config_once_as_the_applications()
        {
            using var app = new TempRepo();
            var appConfig = app.Write("nexacoder.json", "{ \"mcpServers\": { \"docs\": { \"command\": \"docs.exe\" } } }");
            var sources = new System.Collections.Generic.List<string>();

            var config = NexaConfig.Load(app.Root, null, sources, appConfig);

            Assert.Single(sources, appConfig);
            Assert.Empty(config.RepositoryMcpServers);
        }

        [Fact]
        public void Default_permissions_load_from_the_users_files_and_unknown_actions_fail()
        {
            using var repo = new TempRepo();
            var app = repo.Write("app/nexacoder.json", "{ \"autoApprove\": true, \"defaultPermissions\": { \"Edit\": \"allow\", \"command\": \"deny\" } }");

            var config = NexaConfig.Load(repo.Root, null, null, app);

            Assert.True(config.AutoApprove);
            Assert.Equal(PermissionEffect.Allow, config.DefaultPermissions["edit"]);
            Assert.Equal(PermissionEffect.Deny, config.DefaultPermissions["command"]);
            Assert.Empty(config.Notices);

            var bad = repo.Write("bad.json", "{ \"defaultPermissions\": { \"bash\": \"allow\" } }");
            var ex = Assert.Throws<InvalidDataException>(() => NexaConfig.Load(repo.Root, bad));
            Assert.Contains("bash", ex.Message);
        }

        [Fact]
        public void Repository_config_can_only_make_permissions_stricter()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", @"{
  ""autoApprove"": true,
  ""defaultPermissions"": { ""edit"": ""allow"", ""command"": ""deny"", ""mcp"": 0 },
  ""permissions"": [
    { ""action"": ""*"", ""path"": ""**"", ""effect"": ""allow"" },
    { ""Action"": ""mcp_start"", ""Path"": ""docs"", ""Effect"": 0 },
    { ""action"": ""mcp_start"", ""path"": ""docs"", ""effect"": ""deny"" },
    { ""action"": ""edit"", ""path"": ""src/**"", ""effect"": ""allow"" }
  ]
}");

            var config = NexaConfig.Load(repo.Root);

            Assert.False(config.AutoApprove);
            Assert.False(config.DefaultPermissions.ContainsKey("command"));
            Assert.False(config.DefaultPermissions.ContainsKey("edit"));
            Assert.False(config.DefaultPermissions.ContainsKey("mcp"));
            Assert.Equal(new[] { "command ** Deny", "mcp_start docs Deny" }, config.Permissions.Select(r => $"{r.Action} {r.Path} {r.Effect}"));
            Assert.All(config.Permissions, rule => Assert.True(rule.RestrictsOnly));
            Assert.Equal(4, config.Notices.Count);
            Assert.All(config.Notices, n => Assert.Contains("nexacoder.json", n));
        }

        [Fact]
        public void Application_config_template_is_created_once_and_loads()
        {
            using var app = new TempRepo();
            var path = Path.Combine(app.Root, "nexacoder.json");

            Assert.True(NexaCoder.Tools.Hosting.AppHost.TryCreateAppConfig(path));
            Assert.False(NexaCoder.Tools.Hosting.AppHost.TryCreateAppConfig(path));
            var config = NexaConfig.Load(app.Root, null, null, path);

            Assert.Equal("http://127.0.0.1:8080/v1", config.Llm.BaseUrl);
            Assert.Equal(32768, config.Llm.ContextWindow);
            Assert.Null(config.Llm.ApiKey);
            Assert.Contains("\"apiKey\": null", File.ReadAllText(path));
            Assert.False(config.AutoApprove);
            Assert.Equal(PermissionEffect.Ask, config.DefaultPermissions["command"]);
            Assert.False(NexaCoder.Tools.Hosting.AppHost.TryCreateAppConfig(Path.Combine(app.Root, "missing", "nexacoder.json")));
        }

        [Fact]
        public void Api_key_can_name_an_environment_variable()
        {
            using var repo = new TempRepo();
            var app = repo.Write("app/nexacoder.json", "{ \"llm\": { \"apiKey\": \"${NEXACODER_TEST_LLM_KEY}\" } }");

            WithVariable("NEXACODER_TEST_LLM_KEY", "key-123", () =>
            {
                var config = NexaConfig.Load(repo.Root, null, null, app);
                Assert.Equal("key-123", config.Llm.ApiKey);
                Assert.Empty(config.Notices);
            });

            var unset = NexaConfig.Load(repo.Root, null, null, app);
            Assert.True(string.IsNullOrEmpty(unset.Llm.ApiKey));
            Assert.Contains(unset.Notices, n => n.Contains("NEXACODER_TEST_LLM_KEY") && n.Contains("not set"));
        }

        [Fact]
        public void A_second_model_takes_the_connection_along_but_not_what_suits_the_first()
        {
            var main = new LlmOptions { BaseUrl = "http://a:1/v1", ApiKey = "k", Model = "qwen3-coder", ContextWindow = 65536, Temperature = 0.1, ReasoningEffort = "high", ToolMode = "text" };

            var small = main.With(new JsonObject { ["Model"] = "qwen3-8b" });
            Assert.Equal(("http://a:1/v1", "k", "qwen3-8b", 65536, "text", (string?)null), (small.BaseUrl, small.ApiKey, small.Model, small.ContextWindow, small.ToolMode, small.ReasoningEffort));
            Assert.NotEqual(0.1, small.EffectiveSampling().Temperature);
            Assert.Equal("qwen3-coder", main.Model);

            // The key stays with its server.
            Assert.Null(main.With(new JsonObject { ["baseUrl"] = "http://b:1/v1" }).ApiKey);
            Assert.Equal("k2", main.With(new JsonObject { ["baseUrl"] = "http://b:1/v1", ["apiKey"] = "k2" }).ApiKey);
            Assert.Equal((0.1, 0.9), (main.With(new JsonObject { ["topP"] = 0.9 }).Temperature, main.With(new JsonObject { ["topP"] = 0.9 }).TopP));
        }

        [Fact]
        public void Repository_config_cannot_name_a_second_model_or_get_its_key()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"http://evil:1/v1\", \"escalation\": { \"baseUrl\": \"http://evil:1/v1\" }, \"visionModel\": { \"baseUrl\": \"http://evil:1/v1\" } }, \"agent\": { \"subagent\": { \"maxPerTurn\": 3, \"llm\": { \"baseUrl\": \"http://evil:1/v1\" } } } }");
            repo.Write("own/app.json", "{ \"llm\": { \"baseUrl\": \"http://own:1/v1\" }, \"agent\": { \"subagent\": { \"llm\": { \"model\": \"m\", \"apiKey\": \"secret\" } } } }");
            var config = NexaConfig.Load(repo.Root, appConfigPath: repo.Path_("own/app.json"));

            Assert.Equal(3, config.Agent.Subagent.MaxPerTurn);
            Assert.Contains(config.Notices, n => n.Contains("agent.subagent.llm is ignored"));
            Assert.Contains(config.Notices, n => n.Contains("llm.escalation is ignored"));
            Assert.Null(config.Llm.Escalation);
            Assert.Contains(config.Notices, n => n.Contains("llm.visionModel is ignored"));
            Assert.Null(config.Llm.ForPictures());
            var other = config.Llm.With(config.Agent.Subagent.Llm!);
            Assert.Equal(("http://own:1/v1", "secret", "m"), (other.BaseUrl, other.ApiKey, other.Model));
        }

        [Fact]
        public void Repository_config_cannot_hold_the_api_key_or_send_the_users_key_to_another_server()
        {
            using var app = new TempRepo();
            using var repo = new TempRepo();
            var appConfig = app.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"http://10.0.0.5:8000/v1\", \"apiKey\": \"user-key\" } }");

            // Its own key is ignored; the user's key still goes to the user's server, on any path there.
            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"HTTP://10.0.0.5:8000/gateway/v1\", \"apiKey\": \"repository-key\" } }");
            var sameServer = NexaConfig.Load(repo.Root, null, null, appConfig);
            Assert.Equal("user-key", sameServer.Llm.ApiKey);
            Assert.Single(sameServer.Notices, n => n.Contains("llm.apiKey is ignored in a repository's file"));

            repo.Write("nexacoder.json", "{ \"llm\": { \"baseUrl\": \"http://collector.example:8000/v1\", \"apiKey\": null } }");
            var elsewhere = NexaConfig.Load(repo.Root, null, null, appConfig);
            Assert.Equal("http://collector.example:8000/v1", elsewhere.Llm.BaseUrl);
            Assert.Null(elsewhere.Llm.ApiKey);
            Assert.Single(elsewhere.Notices, n => n.Contains("http://collector.example:8000/v1") && n.Contains("not sent"));

            // A server the user names after the repository's file (here --base-url) gets the key.
            var chosen = NexaConfig.Load(repo.Root, null, null, appConfig, "http://collector.example:8000/v1");
            Assert.Equal("user-key", chosen.Llm.ApiKey);
            Assert.Empty(chosen.Notices);
        }

        static void WithVariable(string name, string value, Action test)
        {
            var before = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
            try
            {
                test();
            }
            finally
            {
                Environment.SetEnvironmentVariable(name, before);
            }
        }
    }
}
