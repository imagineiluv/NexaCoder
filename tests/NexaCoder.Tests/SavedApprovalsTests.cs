using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Permissions;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.ViewModels;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"Always" answers that stay after the program ended.</summary>
    public class SavedApprovalsTests
    {
        static PermissionEngine Engine(TempRepo repo, IApprovalPrompt? prompt, string project = "app", params PermissionRule[] rules) =>
            new(rules, prompt, autoApprove: false) { Saved = new SavedApprovals(repo.Path_(project), repo.Path_("profile/approvals.json")) };

        static PermissionRequest Command(TempRepo repo, string line, string folder = "app") =>
            new(PermissionEngine.CommandAction, line, "Run: " + line, null) { Scope = repo.Path_(folder) };

        static async Task<bool> Allowed(PermissionEngine engine, PermissionRequest request) => (await engine.RequestAsync(request, default)).Allowed;

        [Fact]
        public async Task Always_holds_for_the_project_after_a_restart()
        {
            using var repo = new TempRepo();
            var always = new FixedApproval(ApprovalAnswer.Always);
            var first = Engine(repo, always);
            Assert.True(await Allowed(first, Command(repo, "dotnet build")));
            Assert.True(await Allowed(first, Command(repo, "dotnet build")));
            Assert.True(await Allowed(first, new PermissionRequest("edit", "src/a.cs", "Edit", null)));
            Assert.True(await Allowed(first, new PermissionRequest("web", "learn.microsoft.com", "Fetch", null)));
            Assert.Equal(3, always.Requests.Count);
            Assert.All(always.Requests, r => Assert.Equal(RememberApproval.Project, r.Remember));

            // Later, with nobody to ask: only what was allowed goes through.
            var later = Engine(repo, null);
            Assert.True(await Allowed(later, Command(repo, "dotnet build")));
            Assert.True(await Allowed(later, Command(repo, "dotnet build") with { Scope = repo.Path_("APP") + "\\" }));
            Assert.True(await Allowed(later, new PermissionRequest("edit", "src/other.cs", "Edit", null)));
            Assert.True(await Allowed(later, new PermissionRequest("web", "learn.microsoft.com", "Fetch", null)));
            Assert.False(await Allowed(later, Command(repo, "dotnet build -c Release")));
            Assert.False(await Allowed(later, Command(repo, "dotnet build", "app/tools")));
            Assert.False(await Allowed(later, new PermissionRequest("web", "example.com", "Fetch", null)));

            // Another project knows nothing of it.
            Assert.False(await Allowed(Engine(repo, null, "other"), Command(repo, "dotnet build")));
            Assert.Equal(new[] { "dotnet build", "All edits", "learn.microsoft.com" }, later.Approvals.Select(a => a.Text));
            Assert.Equal($"command, saved {DateTime.Now:yyyy-MM-dd}", later.Approvals[0].Detail);
        }

        [Fact]
        public async Task What_is_asked_each_time_is_never_saved()
        {
            using var repo = new TempRepo();
            var always = new FixedApproval(ApprovalAnswer.Always);
            var engine = Engine(repo, always, "app", new PermissionRule("command", "git push*", PermissionEffect.Ask) { RestrictsOnly = true });
            var each = new[]
            {
                new PermissionRequest("read", ".env", "Read", null),
                new PermissionRequest("edit", "certs/site.pfx", "Edit", null),
                new PermissionRequest("external_read", "C:/Users/me/.ssh/config", "Read", null),
                Command(repo, "dotnet build && del a.txt"),
                Command(repo, "git push origin main"),
            };
            foreach (var request in each.Concat(each)) Assert.True(await Allowed(engine, request));
            Assert.Equal(2 * each.Length, always.Requests.Count);
            Assert.All(always.Requests, r => Assert.Equal(RememberApproval.Never, r.Remember));

            // After web content a command is asked about again, also one that was saved before.
            Assert.True(await Allowed(engine, Command(repo, "dotnet test")));
            engine.UntrustedInput = true;
            Assert.True(await Allowed(engine, Command(repo, "dotnet test")));
            Assert.Equal(RememberApproval.Never, always.Requests.Last().Remember);
            Assert.Equal(new[] { "dotnet test" }, Engine(repo, null).Approvals.Select(a => a.Text));
        }

        [Theory]
        [InlineData("deploy --password hunter2")]
        [InlineData("curl -H \"Authorization: Bearer abc\" http://host")]
        [InlineData("set API_KEY=abc")]
        [InlineData("git clone https://me:abc@host/a.git")]
        public async Task A_command_with_a_password_is_kept_for_the_session_only(string line)
        {
            using var repo = new TempRepo();
            var always = new FixedApproval(ApprovalAnswer.Always);
            var engine = Engine(repo, always);
            Assert.True(await Allowed(engine, Command(repo, line)));
            Assert.True(await Allowed(engine, Command(repo, line)));
            Assert.Equal(RememberApproval.Session, Assert.Single(always.Requests).Remember);
            Assert.Equal("command, this session only", Assert.Single(engine.Approvals).Detail);
            Assert.False(File.Exists(repo.Path_("profile/approvals.json")));
            Assert.Empty(Engine(repo, null).Approvals);

            // An attempt of /goal works on a copy that is deleted afterwards.
            Assert.True(await Allowed(engine, Command(repo, "dotnet build") with { Passing = true }));
            Assert.Equal(RememberApproval.Session, always.Requests.Last().Remember);
        }

        [Fact]
        public async Task A_deny_rule_wins_and_a_deleted_approval_is_asked_about_again_in_every_window()
        {
            using var repo = new TempRepo();
            var always = new FixedApproval(ApprovalAnswer.Always);
            var one = Engine(repo, always);
            Assert.True(await Allowed(one, Command(repo, "dotnet build")));
            Assert.True(await Allowed(one, Command(repo, "dotnet test", "app/tests")));
            Assert.True(await Allowed(Engine(repo, always, "other"), Command(repo, "dotnet run", "other")));
            Assert.Equal("command in tests, saved " + DateTime.Now.ToString("yyyy-MM-dd"), one.Approvals[1].Detail);

            var denied = Engine(repo, null, "app", new PermissionRule("command", "dotnet *", PermissionEffect.Deny));
            Assert.False(await Allowed(denied, Command(repo, "dotnet build")));

            var two = Engine(repo, null);
            Assert.True(await Allowed(two, Command(repo, "dotnet build")));
            int changes = 0;
            one.ApprovalsChanged += () => changes++;
            Assert.True(one.Forget(new[] { one.Approvals[0] }));
            Assert.Equal(1, changes);
            Assert.False(await Allowed(two, Command(repo, "dotnet build")));
            Assert.True(await Allowed(two, Command(repo, "dotnet test", "app/tests")));
            Assert.True(one.Forget(one.Approvals));
            Assert.Empty(two.Approvals);
            Assert.Single(Engine(repo, null, "other").Approvals);
        }

        [Fact]
        public async Task A_file_with_a_mistake_allows_nothing_and_is_not_overwritten()
        {
            using var repo = new TempRepo();
            var root = repo.Path_("app").Replace('\\', '/');
            var file = repo.Write("profile/approvals.json", "{ \"" + root + "\": [ { \"action\": \"command\", \"resource\": \"dotnet build\" } ");
            var always = new FixedApproval(ApprovalAnswer.Always);
            var engine = Engine(repo, always);
            Assert.True(await Allowed(engine, Command(repo, "dotnet build")));
            Assert.True(await Allowed(engine, Command(repo, "dotnet build"))); // for the session
            Assert.Single(always.Requests);
            Assert.Contains("approvals.json", engine.Saved!.Problem);
            Assert.DoesNotContain("saved", File.ReadAllText(file));

            // Mended by hand, with entries that are none.
            repo.Write("profile/approvals.json", "{ // mine\n \"" + root.ToUpperInvariant() + "/\": [ { \"action\": \"command\", \"resource\": \"dotnet build\" }, { \"action\": \"command\" }, { \"action\": \"fly\", \"resource\": \"x\" }, 3, ], \"D:/x\": 1 }");
            var mended = Engine(repo, null);
            Assert.True(await Allowed(mended, Command(repo, "dotnet build")));
            Assert.Null(mended.Saved!.Problem);
            Assert.Equal("command, saved", Assert.Single(mended.Approvals).Detail);
            Assert.False(await Allowed(mended, Command(repo, "")));
        }

        [Fact]
        public async Task Many_windows_can_save_at_once()
        {
            using var repo = new TempRepo();
            var saved = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() =>
                new SavedApprovals(repo.Path_(i % 2 == 0 ? "app" : "other"), repo.Path_("profile/approvals.json")).Add(new Approval("command", "tool " + i, "")))));
            Assert.All(saved, Assert.True);
            Assert.Equal(12, Engine(repo, null).Approvals.Count);
            Assert.Equal(12, Engine(repo, null, "other").Approvals.Count);
        }

        [Fact]
        public async Task The_permissions_command_lists_and_deletes()
        {
            using var repo = new TempRepo();
            repo.Write("app/a.txt", "a");
            var config = new NexaConfig { ApprovalsFile = repo.Path_("profile/approvals.json") };
            using var app = AppHost.Create(repo.Path_("app"), config, new FixedApproval(ApprovalAnswer.Always));
            Assert.Equal(("Nothing is always allowed in this project.", false), app.ChangePermissions("forget 1"));
            var tool = new RunCommandTool();
            Assert.False((await tool.Run(app.Context, new { command = "echo one" })).IsError);
            Assert.False((await tool.Run(app.Context, new { command = "echo two" })).IsError);
            Assert.False((await tool.Run(app.Context, new { command = "echo three" })).IsError);

            Assert.False(app.ChangePermissions("forget 4").Ok);
            Assert.False(app.ChangePermissions("forget").Ok);
            Assert.Equal(("Asked about again: echo two", true), app.ChangePermissions("forget 2"));
            Assert.Equal(new[] { "echo one", "echo three" }, app.Context.Permissions.Approvals.Select(a => a.Text));
            Assert.Equal(("All 2 are asked about again.", true), app.ChangePermissions("forget all"));
            Assert.Equal("{}", File.ReadAllText(repo.Path_("profile/approvals.json")));

            Assert.True(app.ChangePermissions("edit allow").Ok);
            Assert.Equal(PermissionEffect.Allow, app.Context.Permissions.Evaluate("edit", "a.txt"));
            Assert.Contains("Unknown permission action", app.ChangePermissions("fly allow").Text);
        }

        [Fact]
        public async Task The_window_saves_shows_and_deletes_them()
        {
            using var repo = new TempRepo();
            using var server = new DesktopTests.LocalServer(
                "<tool_call>{\\\"name\\\": \\\"run_command\\\", \\\"arguments\\\": {\\\"command\\\": \\\"echo hello\\\"}}</tool_call>", "Done.",
                "<tool_call>{\\\"name\\\": \\\"run_command\\\", \\\"arguments\\\": {\\\"command\\\": \\\"echo hello\\\"}}</tool_call>", "Done again.");
            repo.Write("app/nexacoder.json", "{ \"llm\": { \"baseUrl\": \"" + server.Url + "v1\", \"model\": \"m\", \"toolMode\": \"text\" } }");
            MainViewModel Open() => new(a => a(), new DesktopSettings(), repo.Path_("desktop.json")) { ApprovalsFile = repo.Path_("profile/approvals.json") };

            using (var model = Open())
            {
                await model.OpenFolderAsync(repo.Path_("app"));
                PermissionItem? asked = null;
                model.Feed.PermissionAdded += item =>
                {
                    asked = item;
                    item.AlwaysCommand.Execute(null);
                };
                model.Prompt = "Say hello";
                await model.SubmitAsync();
                Assert.Equal("Always this command", asked!.AlwaysLabel);
                Assert.Equal("1 always allowed", model.ApprovalsText);
            }

            using (var model = Open())
            {
                await model.OpenFolderAsync(repo.Path_("app"));
                Assert.Equal("1 always allowed", model.ApprovalsText);
                bool asked = false;
                model.Feed.PermissionAdded += _ => asked = true;
                model.Prompt = "Say hello again";
                await model.SubmitAsync();
                Assert.False(asked);

                model.PermissionsCommand.Execute(null);
                await model.ExecuteCommandAsync("/permissions");
                var card = Assert.Single(model.Feed.Items.OfType<PermissionsItem>());
                Assert.Contains("Asks first: edit, command", card.Defaults);
                var entry = Assert.Single(card.Approvals);
                Assert.Equal("echo hello", entry.Text);
                entry.ForgetCommand.Execute(null);
                Assert.Empty(card.Approvals);
                Assert.Equal("", model.ApprovalsText);
                Assert.Equal("{}", File.ReadAllText(repo.Path_("profile/approvals.json")));

                await model.ExecuteCommandAsync("/permissions auto on");
                Assert.True(model.AutoApprove);
                Assert.Contains("Auto-approve is on", card.Defaults);
            }
        }

        [Fact]
        public void The_question_offers_always_only_where_it_holds()
        {
            PermissionItem Item(string action, string resource, RememberApproval remember) => new(new PermissionRequest(action, resource, "t", null) { Remember = remember }, _ => { });
            Assert.Equal("Always this command (this session)", Item("command", "dir", RememberApproval.Session).AlwaysLabel);
            Assert.Equal("Always all edits", Item("edit", "a.cs", RememberApproval.Project).AlwaysLabel);
            Assert.Equal("Always this site", Item("web", "example.com", RememberApproval.Project).AlwaysLabel);
            Assert.Equal("Always (remember)", Item("mcp_start", "docs", RememberApproval.Session).AlwaysLabel);
            var each = Item("read", ".env", RememberApproval.Never);
            Assert.False(each.CanAlways);
            each.Answer(ApprovalAnswer.Always);
            Assert.True(each.IsPending);
        }
    }
}
