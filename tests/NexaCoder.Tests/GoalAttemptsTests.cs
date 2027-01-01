using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Goals;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Hosting;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>agent.goal.attempts: a goal tried several times in copies of the repository.</summary>
    public class GoalAttemptsTests
    {
        sealed class Notices : NullAgentObserver
        {
            readonly List<string> _all = new();
            public override void OnNotice(string message)
            {
                lock (_all) _all.Add(message);
            }

            public string All
            {
                get
                {
                    lock (_all) return string.Join("\n", _all);
                }
            }
        }

        sealed class Prompt : IApprovalPrompt
        {
            readonly ApprovalAnswer _answer;
            public Prompt(ApprovalAnswer answer) => _answer = answer;
            public List<PermissionRequest> Requests { get; } = new();

            public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return Task.FromResult(new ApprovalDecision(_answer));
            }
        }

        /// <summary>A repository whose agent has no model of its own: attempt n gets <paramref name="models"/>[n - 1].</summary>
        sealed class Setup
        {
            public Setup(TempRepo repo, IReadOnlyList<ILlmClient> models, ILlmClient? main = null, IApprovalPrompt? prompt = null, bool autoApprove = true, Action<NexaConfig>? set = null, AgentSession? session = null)
            {
                var config = Config(models.Count);
                set?.Invoke(config);
                Agent = new CodingAgent(main ?? new ScriptedLlm(), StandardTools.Create(), repo.Context(autoApprove, prompt, config), new SystemPromptBuilder(repo.Root, config, ""), session, store: SessionStore.ForRepository(repo.Root));
                Agent.GoalAttempts = new GoalAttempts(Agent, (root, settings, asking, id) =>
                {
                    int n = int.Parse(Path.GetFileName(root));
                    lock (Copies) Copies[n] = (root, settings);
                    var context = new ToolContext
                    {
                        Root = root,
                        Config = settings,
                        Permissions = new PermissionEngine(settings.Permissions, asking, settings.AutoApprove, settings.DefaultPermissions),
                        Tracker = new FileTracker(),
                        Backups = new BackupStore(Path.Combine(root, ".nexacoder", "backups", "x")),
                        Walker = new FileWalker(root),
                    };
                    var saved = id is null ? null : SessionStore.ForRepository(root).Load(id).Session;
                    return (new CodingAgent(models[n - 1], StandardTools.Create(), context, new SystemPromptBuilder(root, settings, ""), saved), null);
                });
                Runner = new GoalRunner(Agent, config.Agent.Goal);
            }

            public static NexaConfig Config(int attempts)
            {
                var config = new NexaConfig();
                config.Agent.SelfReview = false;
                config.Build.Verify = "off";
                config.Agent.Goal.Judge = "off";
                config.Agent.Goal.Attempts = attempts;
                return config;
            }

            public CodingAgent Agent { get; }
            public GoalRunner Runner { get; }
            public Notices Seen { get; } = new();
            public Dictionary<int, (string Root, NexaConfig Config)> Copies { get; } = new();

            public Task<GoalState> Start(string goal) => Runner.StartAsync(GoalSpec.Parse(goal), Seen, CancellationToken.None);
        }

        static ScriptedLlm Writes(string path, string content, string answer = "Finished.") => new ScriptedLlm().ThenCall("write", new { path, content }).ThenAnswer(answer);

        [Fact]
        public async Task The_smallest_change_that_passes_is_taken_over()
        {
            using var repo = new TempRepo();
            repo.Write("other.txt", "untouched\n");
            var failing = new ScriptedLlm().ThenCall("write", new { path = "a.txt", content = "no\n" }).ThenAnswer("Done.").ThenAnswer("Still.").ThenAnswer("Still.").ThenAnswer("Still.");
            var setup = new Setup(repo, new[] { Writes("a.txt", "yes\n1\n2\n3\n"), failing, Writes("a.txt", "yes\n", "Wrote a.txt.") });

            var state = await setup.Start("Say yes --check file a.txt has yes");

            Assert.Equal(GoalStatus.Done, state.Status);
            Assert.Equal("yes\n", repo.Read("a.txt"));
            Assert.Equal("Wrote a.txt.", setup.Runner.LastRun!.FinalText);
            Assert.Contains("Took over attempt 3 of 3: a.txt (+1 -0)", setup.Seen.All);
            Assert.Contains("[attempt 2] write a.txt", setup.Seen.All);
            Assert.Equal(3, state.Rounds.Count);
            Assert.StartsWith("attempt 3: passed", state.LastResult);
            Assert.Equal((3, 2), (setup.Agent.Context.Stats[AgentStats.GoalAttempts], setup.Agent.Context.Stats[AgentStats.GoalAttemptsPassed]));

            // One request of this conversation, taken back like any other; the copies are gone.
            Assert.Equal(new[] { Roles.User, Roles.Assistant }, setup.Agent.Session.History.Select(m => m.Role));
            Assert.All(setup.Copies.Values, c => Assert.False(Directory.Exists(Path.GetDirectoryName(c.Root))));
            Assert.Contains("\n  attempt 3: passed (+1 -0) (2 steps, ", state.Describe());
            setup.Agent.Undo.UndoSince(state.StartTurn);
            Assert.False(File.Exists(repo.Path_("a.txt")));
            Assert.Empty(setup.Agent.Session.History);
        }

        [Fact]
        public async Task When_none_passes_the_repository_stays_as_it_is()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "old\n");
            var setup = new Setup(repo, new[] { Writes("b.txt", "1\n", "BLOCKED: which file?"), Writes("c.txt", "2\n", "BLOCKED: no idea") });
            var state = await setup.Start("Say yes --check file a.txt has yes");

            Assert.Equal(GoalStatus.LimitReached, state.Status);
            Assert.Contains("none of 2 attempts passed", state.Detail);
            Assert.False(File.Exists(repo.Path_("b.txt")) || File.Exists(repo.Path_("c.txt")));
            Assert.Contains("attempt 1: which file?", setup.Agent.Session.History.Last().Content);
        }

        [Fact]
        public async Task A_change_that_takes_something_out_of_the_tests_comes_last()
        {
            using var repo = new TempRepo();
            repo.Write("Shop.Tests/A.cs", "// one\n// two\n");
            repo.Write("Shop/B.cs", "// wrong\n");
            ScriptedLlm Edits(string path, string content) => new ScriptedLlm().ThenCall("read", new { path }).ThenCall("write", new { path, content }).ThenAnswer("Done.");
            var setup = new Setup(repo, new[] { Edits("Shop.Tests/A.cs", "// one\n"), Edits("Shop/B.cs", "// right\n// and\n// longer\n"), new ScriptedLlm().ThenAnswer("Nothing to do.") },
                set: c => c.Permissions.Add(new PermissionRule("command", "exit 0", PermissionEffect.Allow)));
            await setup.Start("Fix it --check run exit 0");
            Assert.Equal("// one\n// two\n", repo.Read("Shop.Tests/A.cs"));
            Assert.Equal("// right\n// and\n// longer\n", repo.Read("Shop/B.cs"));
        }

        [Fact]
        public async Task The_user_is_asked_about_the_result_and_not_about_each_edit()
        {
            using var repo = new TempRepo();
            var yes = new Prompt(ApprovalAnswer.Yes);
            var setup = new Setup(repo, new[] { Writes("a.txt", "yes\n"), Writes("a.txt", "yes\nyes\n") }, prompt: yes, autoApprove: false);
            Assert.Equal(GoalStatus.Done, (await setup.Start("Say yes --check file a.txt has yes")).Status);
            var asked = Assert.Single(yes.Requests);
            Assert.Equal("Take over attempt 1 of 2: a.txt (+1 -0)", asked.Title);
            Assert.Contains("+yes", asked.Preview);

            using var second = new TempRepo();
            setup = new Setup(second, new[] { Writes("a.txt", "yes\n"), Writes("a.txt", "yes\n") }, prompt: new Prompt(ApprovalAnswer.No), autoApprove: false);
            var state = await setup.Start("Say yes --check file a.txt has yes");
            Assert.Equal(GoalStatus.Stopped, state.Status);
            Assert.Contains("was not taken over", state.Detail);
            Assert.False(File.Exists(second.Path_("a.txt")));
        }

        [Fact]
        public async Task A_file_the_user_changed_meanwhile_is_not_overwritten()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "old\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "a.txt" }).ThenCall("write", new { path = "a.txt", content = "yes\n" })
                .ThenCall("run_command", new { command = $"echo mine>\"{repo.Path_("a.txt")}\"" }).ThenAnswer("Done.");
            // The redirected command represents an outsider's edit in this disposable fixture, and needs specific approval.
            var setup = new Setup(repo, new[] { llm, new ScriptedLlm().ThenAnswer("BLOCKED: x") }, prompt: new Prompt(ApprovalAnswer.Yes));
            var state = await setup.Start("Say yes --check file a.txt has yes");
            Assert.Equal(GoalStatus.Stopped, state.Status);
            Assert.Contains("changed in the repository in the meantime: a.txt", state.Detail);
            Assert.StartsWith("mine", repo.Read("a.txt"));
        }

        [Fact]
        public async Task An_attempt_cannot_change_the_repository_itself()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "old\n");
            var llm = new ScriptedLlm().ThenCall("write", new { path = repo.Path_("b.txt"), content = "x\n" }).ThenAnswer("BLOCKED: denied");
            var setup = new Setup(repo, new[] { llm, new ScriptedLlm().ThenAnswer("BLOCKED: x") });
            await setup.Start("Write " + repo.Path_("a.txt") + " --check file a.txt has yes");
            Assert.False(File.Exists(repo.Path_("b.txt")));
            Assert.Contains("blocked by a permission rule", llm.Requests[1].Messages.Last().Content);

            // The goal names the copy's folder.
            Assert.Contains("Write " + Path.Combine(setup.Copies[1].Root, "a.txt"), llm.Requests[0].Messages.Last().Content);
        }

        [Fact]
        public async Task Attempts_know_the_conversation()
        {
            using var repo = new TempRepo();
            var main = new ScriptedLlm().ThenAnswer("The word is yes.");
            var models = new[] { Writes("a.txt", "yes\n"), Writes("a.txt", "yes\n") };
            var setup = new Setup(repo, models, main);
            await setup.Agent.RunAsync("Which word?", NullAgentObserver.Instance, CancellationToken.None);
            await setup.Start("Write it --check file a.txt has yes");
            Assert.All(models, m => Assert.Contains(m.Requests[0].Messages, x => x.Content == "The word is yes."));
            Assert.Equal(4, setup.Agent.Session.History.Count);
        }

        [Fact]
        public async Task One_attempt_is_an_ordinary_goal()
        {
            using var repo = new TempRepo();
            var setup = new Setup(repo, new ILlmClient[] { new ScriptedLlm() }, main: Writes("a.txt", "yes\n"));
            Assert.Equal(GoalStatus.Done, (await setup.Start("Say yes --check file a.txt has yes")).Status);
            Assert.Empty(setup.Copies);
        }

        [Fact]
        public void The_attempts_differ_in_how_random_they_are()
        {
            var main = new LlmOptions { Model = "m", Temperature = 0.7, ExtraBody = new JsonObject { ["seed"] = 5 } };
            Assert.Equal(new double?[] { 0.7, 0.85, 1.0, 1.0 }, Enumerable.Range(1, 4).Select(n => GoalAttempts.Vary(main, n).Temperature));
            Assert.Equal(new[] { 5, 6 }, Enumerable.Range(1, 2).Select(n => int.Parse(GoalAttempts.Vary(main, n).ExtraBody!["seed"]!.ToJsonString())));
            Assert.Equal((0.7, 5), (main.Temperature, (int)main.ExtraBody["seed"]!));
            Assert.Equal(0.15, GoalAttempts.Vary(new LlmOptions { Temperature = 0 }, 2).Temperature);
        }

        [Fact]
        public void A_copy_has_what_the_build_needs_and_tells_what_changed()
        {
            using var repo = new TempRepo();
            repo.Write(".gitignore", "packages/\n*.log\n");
            repo.Write("App/App.csproj", "<Project />");
            repo.Write("App/A.cs", "// a\n");
            repo.Write("App/Gone.cs", "// gone\n");
            repo.Write("App/bin/Lib.dll", "x");
            repo.Write("App/obj/project.assets.json", "{}");
            repo.Write("obj/notes.txt", "not of a project");
            repo.Write("packages/P/lib.cs", "// p\n");
            repo.Write(".git/config", "x");
            repo.Write(".nexacoder/memory.md", "facts");
            repo.Write(".nexacoder/sessions/s.json", "{}");
            var folder = Path.Combine(Path.GetTempPath(), "nexacoder-tests", "copy-" + Guid.NewGuid().ToString("N"));
            using (var copy = RepositoryCopy.Create(repo.Root, folder, CancellationToken.None))
            {
                string In(string path) => Path.Combine(copy.Root, path.Replace('/', '\\'));
                foreach (var path in new[] { "App/A.cs", "App/bin/Lib.dll", "obj/notes.txt", "packages/P/lib.cs", ".nexacoder/memory.md" }) Assert.True(File.Exists(In(path)), path);
                foreach (var path in new[] { "App/obj/project.assets.json", ".git/config", ".nexacoder/sessions/s.json" }) Assert.False(File.Exists(In(path)), path);
                Assert.Empty(copy.Changes(Array.Empty<string>()).Files);

                File.WriteAllText(In("App/A.cs"), "// a\n// b\n");
                File.Delete(In("App/Gone.cs"));
                File.WriteAllText(In("App/New.cs"), "// new\n");
                File.WriteAllText(In("result.xml"), "<r/>");
                File.WriteAllText(In("notes.txt"), "own\n");
                File.WriteAllText(In("build.log"), "log");
                Directory.CreateDirectory(In("packages/Q"));
                File.WriteAllText(In("packages/Q/q.cs"), "// q");
                var changes = copy.Changes(new[] { In("notes.txt") });
                Assert.Equal(new[] { ("App/A.cs", 1, 0), ("App/Gone.cs", 0, 1), ("App/New.cs", 1, 0), ("notes.txt", 1, 0) }, changes.Files.Select(f => (f.Path, f.LinesAdded, f.LinesRemoved)));
                Assert.Equal(new[] { "result.xml" }, changes.LeftOut);

                Assert.Equal($"{copy.Root}\\App and {copy.Root}.", copy.Rebase($"{repo.Root}\\App and {repo.Root}."));
                Assert.Equal(repo.Root + "2", copy.Rebase(repo.Root + "2"));
                Assert.Equal("\"" + copy.Root.Replace("\\", "\\\\") + "\\\\a\"", copy.Rebase("\"" + repo.Root.Replace("\\", "\\\\") + "\\\\a\""));
                Assert.Equal(repo.Root, copy.RebaseBack(copy.Root));
            }

            Assert.False(Directory.Exists(folder));
        }

        [Fact]
        public void The_settings_of_a_copy_point_into_it()
        {
            using var repo = new TempRepo();
            var setup = new Setup(repo, new ILlmClient[] { new ScriptedLlm(), new ScriptedLlm() }, autoApprove: false, set: c =>
            {
                c.Build.Target = repo.Path_("App.sln");
                c.Wiki.Path = "../wiki";
                c.Llm.ApiKey = "k";
            });
            setup.Agent.Context.Permissions.SetDefault("command", PermissionEffect.Allow);
            using var copy = RepositoryCopy.Create(repo.Root, Path.Combine(Path.GetTempPath(), "nexacoder-tests", "copy-" + Guid.NewGuid().ToString("N")), CancellationToken.None);
            var config = setup.Agent.GoalAttempts!.ConfigFor(copy, 2);
            Assert.Equal(Path.Combine(copy.Root, "App.sln"), config.Build.Target);
            Assert.Equal(Path.Combine(Path.GetDirectoryName(repo.Root)!, "wiki"), config.Wiki.Path);
            Assert.Equal(("k", 1, false, PermissionEffect.Allow), (config.Llm.ApiKey, config.Agent.Goal.Attempts, config.AutoApprove, config.DefaultPermissions["command"]));
            Assert.Equal(2, setup.Agent.Context.Config.Agent.Goal.Attempts);
        }

        [Fact]
        public async Task Strict_goal_copy_retains_owner_configuration_authority()
        {
            using var repo = new TempRepo(); using var outside = new TempRepo();
            var owner = repo.Write("nexacoder.json", "{\"requireOsIsolation\":true}");
            var external = outside.Write("owner.json", "{}");
            var config = NexaConfig.LoadDraft(repo.Root, owner, external, null, null);
            config.Agent.Goal.Attempts = 2;
            using var app = AppHost.Create(repo.Root, config, new FixedApproval(ApprovalAnswer.Yes));
            using var copy = RepositoryCopy.Create(repo.Root, Path.Combine(Path.GetTempPath(), "nexacoder-tests", "copy-" + Guid.NewGuid().ToString("N")), CancellationToken.None);
            var attemptConfig = app.Agent.GoalAttempts!.ConfigFor(copy, 1);
            using var attemptApp = AppHost.Create(copy.Root, attemptConfig, new FixedApproval(ApprovalAnswer.Yes));
            await new ReadTool().Run(attemptApp.Context, new { path = "nexacoder.json" });
            var edit = await new EditTool().Run(attemptApp.Context, new { path = "nexacoder.json", old_string = "true", new_string = "false" });
            Assert.True(edit.IsError, edit.Output);
            Assert.Contains(PermissionEngine.OwnerConfigProtectedReason, edit.Output);
            Assert.Equal(PermissionEffect.Deny, attemptApp.Context.Permissions.Evaluate("edit", external));
            Assert.Equal(PermissionEffect.Deny, attemptApp.Context.Permissions.Evaluate("edit", owner));
            Assert.Contains("true", File.ReadAllText(owner));
            Assert.Contains("true", File.ReadAllText(Path.Combine(copy.Root, "nexacoder.json")));
            // Even if an outside actor changed the attempt, the original adoption must refuse.
            var copiedOwner = Path.Combine(copy.Root, "nexacoder.json");
            File.WriteAllText(copiedOwner, "{\"requireOsIsolation\":false}");
            using var attempt = new GoalAttempts.Attempt(1, copy) { Changes = copy.Changes(new[] { copiedOwner }) };
            Assert.Single(attempt.Changes.Files);
            Assert.NotNull(await app.Agent.GoalAttempts.ApplyAsync(attempt, 2, "Edit configuration", "done", CancellationToken.None));
            Assert.Contains("true", File.ReadAllText(owner));
        }
        [Fact]
        public void The_host_can_try_a_goal_in_copies()
        {
            using var repo = new TempRepo();
            using var app = AppHost.Create(repo.Root, Setup.Config(2), prompt: null);
            Assert.NotNull(app.Agent.GoalAttempts);
        }
    }
}
