using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class UndoTests
    {
        static NexaConfig Config()
        {
            var config = new NexaConfig();
            config.Build.Verify = "off";
            return config;
        }

        static (CodingAgent Agent, ToolContext Context) Create(TempRepo repo, ILlmClient llm, AgentSession? session = null, SessionStore? store = null)
        {
            var config = Config();
            var context = repo.Context(config: config);
            var tools = new ToolRegistry().Add(new ReadTool()).Add(new EditTool()).Add(new WriteTool());
            return (new CodingAgent(llm, tools, context, new SystemPromptBuilder(repo.Root, config, ""), session, store: store), context);
        }

        static Task Run(CodingAgent agent, string input) => agent.RunAsync(input, NullAgentObserver.Instance, CancellationToken.None);

        static ScriptedLlm EditScript() => new ScriptedLlm()
            .ThenAnswer("Hello.")
            .ThenCall("read", new { path = "A.cs" })
            .ThenCall("edit", new { path = "A.cs", old_string = "x = 1", new_string = "x = 2" })
            .ThenCall("edit", new { path = "A.cs", old_string = "x = 2", new_string = "x = 3" })
            .ThenCall("write", new { path = "B.cs", content = "class B { }\n" })
            .ThenAnswer("Changed A and added B.");

        [Fact]
        public async Task Undo_takes_back_a_whole_request_and_redo_puts_it_back()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var (agent, context) = Create(repo, EditScript());
            await Run(agent, "Hi");
            await Run(agent, "Change x and add B");
            var history = agent.Session.History.ToList();
            Assert.Equal("class A { int x = 3; }\n", repo.Read("A.cs"));
            Assert.Equal(new[] { 1, 1, 2 }, history.Take(3).Select(m => m.Turn));
            Assert.All(history.Skip(2), m => Assert.Equal(2, m.Turn));

            var plan = agent.Undo.PlanUndo()!;
            Assert.Equal(2, plan.Turn);
            Assert.Equal("Change x and add B", plan.Request);
            Assert.True(plan.RewindsConversation);
            Assert.False(plan.HasConflicts);
            Assert.Equal(new[] { "A.cs", "B.cs" }, plan.Files.Select(f => Path.GetFileName(f.Target)));
            Assert.Null(plan.Files[1].Source);

            var outcome = agent.Undo.Undo(plan);
            Assert.Equal(2, outcome.Changed.Count);
            Assert.Empty(outcome.Failed);
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));
            Assert.False(File.Exists(repo.Path_("B.cs")));
            Assert.Equal(new[] { "Hi", "Hello." }, agent.Session.History.Select(m => m.Content));
            Assert.Equal("Hi", agent.Session.CurrentRequest);
            Assert.Equal(0, context.Backups.Count);
            Assert.False(context.Tracker.HasRead(repo.Path_("A.cs")));

            var redo = agent.Undo.PlanRedo()!;
            Assert.True(redo.RewindsConversation);
            Assert.False(redo.HasConflicts);
            agent.Undo.Redo(redo);
            Assert.Equal("class A { int x = 3; }\n", repo.Read("A.cs"));
            Assert.Contains("class B", repo.Read("B.cs"));
            Assert.Equal(history, agent.Session.History);
            Assert.Equal(3, context.Backups.Count);
            Assert.Null(agent.Undo.PlanRedo());

            // The redone request can be undone again, then the question before it.
            agent.Undo.Undo(agent.Undo.PlanUndo()!);
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));
            var question = agent.Undo.PlanUndo()!;
            Assert.Equal(1, question.Turn);
            Assert.Empty(question.Files);
            agent.Undo.Undo(question);
            Assert.Empty(agent.Session.History);
            Assert.Null(agent.Undo.PlanUndo());
        }

        [Fact]
        public async Task A_new_request_ends_redo_and_gets_a_new_number()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var (agent, _) = Create(repo, EditScript().ThenAnswer("Fine."));
            await Run(agent, "Hi");
            await Run(agent, "Change x and add B");
            agent.Undo.Undo(agent.Undo.PlanUndo()!);

            await Run(agent, "Thanks");

            Assert.Null(agent.Undo.PlanRedo());
            Assert.Equal(3, agent.Session.Turns);
            Assert.Equal(3, agent.Session.History[agent.Session.History.Count - 1].Turn);
        }

        [Fact]
        public async Task Undo_warns_about_files_changed_after_the_agent_wrote_them()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "A.cs" })
                .ThenCall("edit", new { path = "A.cs", old_string = "x = 1", new_string = "x = 2" })
                .ThenAnswer("Done.");
            var (agent, _) = Create(repo, llm);
            await Run(agent, "Change x");

            repo.Write("A.cs", "class A { int x = 2; } // mine\n");
            var plan = agent.Undo.PlanUndo()!;
            Assert.True(plan.HasConflicts);
            Assert.True(plan.Files[0].ChangedSince);

            agent.Undo.Undo(plan);
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));

            // Redo puts back exactly what was there before the undo, the user's edit included.
            var redo = agent.Undo.PlanRedo()!;
            Assert.False(redo.HasConflicts);
            agent.Undo.Redo(redo);
            Assert.Equal("class A { int x = 2; } // mine\n", repo.Read("A.cs"));

            agent.Undo.Undo(agent.Undo.PlanUndo()!);
            repo.Write("A.cs", "changed after the undo\n");
            Assert.True(agent.Undo.PlanRedo()!.HasConflicts);
        }

        [Fact]
        public void A_summarized_request_keeps_its_conversation_and_the_model_is_told()
        {
            using var repo = new TempRepo();
            var file = repo.Write("a.txt", "before\n");
            var session = new AgentSession { Turns = 2, CurrentRequest = "Change a.txt" };
            session.History.Add(new ChatMessage { Role = Roles.User, Content = Compactor.SummaryHeader + "\n- changed a.txt", Kind = MessageKind.Summary, Turn = 2 });
            session.History.Add(ChatMessage.Assistant("Summary noted."));
            session.History[1].Turn = 2;
            var context = repo.Context(config: Config());
            context.Backups.CurrentTurn = 2;
            context.Backups.Save(file);
            File.WriteAllText(file, "after\n");
            context.Backups.Written(file);
            var undo = new UndoManager(session, context);

            var plan = undo.PlanUndo()!;
            Assert.Equal(2, plan.Turn);
            Assert.Equal("Change a.txt", plan.Request);
            Assert.False(plan.RewindsConversation);

            undo.Undo(plan);
            Assert.Equal("before\n", File.ReadAllText(file));
            var note = session.History[2];
            Assert.Equal(MessageKind.Note, note.Kind);
            Assert.Equal(3, note.Turn);
            Assert.Contains("restored a.txt", note.Content);

            // Redo removes the note again instead of adding a second one.
            undo.Redo(undo.PlanRedo()!);
            Assert.Equal("after\n", File.ReadAllText(file));
            Assert.Equal(2, session.History.Count);
        }

        [Fact]
        public void Commands_the_request_ran_are_reported()
        {
            using var repo = new TempRepo();
            var session = new AgentSession { Turns = 1 };
            var call = new ToolCall("c1", "bash", "{\"command\":\"dotnet format\"}");
            session.History.Add(ChatMessage.User("Format the code"));
            session.History.Add(ChatMessage.Assistant("", new[] { call }));
            session.History.Add(ChatMessage.Tool("c1", "bash", "done"));
            session.History.Add(ChatMessage.Assistant("Formatted."));
            foreach (var m in session.History) m.Turn = 1;
            var undo = new UndoManager(session, repo.Context(config: Config()));

            var plan = undo.PlanUndo()!;

            Assert.Empty(plan.Files);
            Assert.Equal(new[] { "dotnet format" }, plan.Commands);
            Assert.True(plan.RewindsConversation);
        }

        [Fact]
        public async Task Single_files_are_reverted_and_the_rest_stays()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var llm = EditScript()
                .ThenCall("read", new { path = "A.cs" })
                .ThenCall("edit", new { path = "A.cs", old_string = "x = 3", new_string = "x = 4" })
                .ThenCall("write", new { path = "sub/Ab.cs", content = "class Ab { }\n" })
                .ThenAnswer("Changed A again.");
            var (agent, context) = Create(repo, llm);
            await Run(agent, "Hi");
            await Run(agent, "Change x and add B");
            await Run(agent, "Change x again");
            var undo = agent.Undo;
            string[] Changed() => undo.ChangedFiles().Select(f => PathUtil.ToSlash(context.Display(f.Target))).ToArray();
            Assert.Equal(new[] { "A.cs", "B.cs", "sub/Ab.cs" }, Changed());

            // The exact path wins over the paths that contain it; a part is enough otherwise.
            Assert.Equal(new[] { "sub/Ab.cs" }, undo.Matching("ab").Select(f => PathUtil.ToSlash(context.Display(f.Target))));
            Assert.Equal(3, undo.Matching(".cs").Count);
            Assert.Empty(undo.Matching("C.cs"));
            Assert.Null(undo.PlanRevert(new[] { repo.Path_("C.cs") }));

            // Two requests changed A: it goes back to before the first. The messages stay and the model is told.
            int messages = agent.Session.History.Count;
            var plan = undo.PlanRevert(undo.Matching("a.cs").Select(f => f.Target))!;
            Assert.True(plan.IsRevert);
            Assert.False(plan.HasConflicts);
            var a = undo.Undo(plan);
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));
            Assert.Equal(new[] { "B.cs", "sub/Ab.cs" }, Changed());
            Assert.Equal(messages + 1, agent.Session.History.Count);
            var note = agent.Session.History.Last();
            Assert.Equal(MessageKind.Note, note.Kind);
            Assert.Contains("took back your changes to single files: restored A.cs. Your other changes are still there.", note.Content);

            // A file it created is deleted.
            var b = undo.Undo(undo.PlanRevert(undo.Matching("B.cs").Where(f => f.Target.EndsWith("\\B.cs")).Select(f => f.Target))!);
            Assert.False(File.Exists(repo.Path_("B.cs")));

            // Each can be put back by itself, also when another was taken back after it; once.
            undo.Redo(undo.PlanRedo(a.Undone)!);
            Assert.Equal("class A { int x = 4; }\n", repo.Read("A.cs"));
            Assert.False(File.Exists(repo.Path_("B.cs")));
            Assert.Null(undo.PlanRedo(a.Undone));
            Assert.Equal(new[] { "A.cs", "sub/Ab.cs" }, Changed());
            undo.Redo(undo.PlanRedo()!);
            Assert.True(File.Exists(repo.Path_("B.cs")));
            Assert.False(undo.CanRedo);
            Assert.Null(undo.PlanRedo(b.Undone));

            // Undoing requests goes on as before, without the file that was taken back.
            var again = undo.Undo(undo.PlanRevert(new[] { repo.Path_("A.cs") })!);
            var last = undo.PlanUndo()!;
            Assert.Equal(3, last.Turn);
            Assert.Equal("Ab.cs", Path.GetFileName(Assert.Single(last.Files).Target));
            undo.Undo(last);
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));

            // All at once; then the first revert of A must wait for the newer one of the same file.
            undo.Redo(undo.PlanRedo(again.Undone)!);
            var both = undo.Undo(undo.PlanRevert(undo.ChangedFiles().Select(f => f.Target))!);
            Assert.Equal(2, both.Changed.Count);
            Assert.Empty(Changed());
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));
        }

        [Fact]
        public async Task A_revert_warns_about_a_later_change_and_a_locked_file_stays_in_the_list()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var (agent, _) = Create(repo, EditScript());
            await Run(agent, "Hi");
            await Run(agent, "Change x and add B");
            repo.Write("A.cs", "class A { int x = 3; } // mine\n");
            var plan = agent.Undo.PlanRevert(new[] { repo.Path_("A.cs") })!;
            Assert.True(plan.HasConflicts);

            UndoOutcome failed;
            using (new FileStream(repo.Path_("A.cs"), FileMode.Open, FileAccess.Read, FileShare.None)) failed = agent.Undo.Undo(plan);
            Assert.StartsWith("A.cs:", Assert.Single(failed.Failed));
            Assert.Null(failed.Undone);
            Assert.False(agent.Undo.CanRedo);
            Assert.Equal(2, agent.Undo.ChangedFiles().Count);

            var done = agent.Undo.Undo(agent.Undo.PlanRevert(new[] { repo.Path_("A.cs") })!);
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));

            // What the user had written comes back too.
            agent.Undo.Redo(agent.Undo.PlanRedo(done.Undone)!);
            Assert.Equal("class A { int x = 3; } // mine\n", repo.Read("A.cs"));
        }

        [Fact]
        public async Task A_file_that_cannot_be_put_back_stays_undoable()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var (agent, context) = Create(repo, EditScript());
            await Run(agent, "Hi");
            await Run(agent, "Change x and add B");

            UndoOutcome outcome;
            using (new FileStream(repo.Path_("A.cs"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                outcome = agent.Undo.Undo(agent.Undo.PlanUndo()!);
            }

            Assert.Equal("B.cs", Path.GetFileName(Assert.Single(outcome.Changed)));
            Assert.StartsWith("A.cs:", Assert.Single(outcome.Failed));
            Assert.Equal("A.cs", Path.GetFileName(Assert.Single(context.Backups.Changes.Select(c => c.Target).Distinct())));

            var retry = agent.Undo.PlanUndo()!;
            Assert.Equal(2, retry.Turn);
            Assert.Equal("Change x and add B", retry.Request);
            Assert.False(retry.RewindsConversation);
            agent.Undo.Undo(retry);
            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));
        }

        [Fact]
        public async Task Changes_can_be_undone_after_the_session_is_continued()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var store = new SessionStore(repo.Root, repo.Path_(".nexacoder/sessions"));
            var (agent, context) = Create(repo, EditScript(), store: store);
            await Run(agent, "Hi");
            await Run(agent, "Change x and add B");

            // As AppHost does for nexacoder -c: load the session and its undo entries into a new process.
            var saved = store.Load(agent.Session.Id);
            var (resumed, context2) = Create(repo, new ScriptedLlm(), saved.Session);
            context2.Backups.Restore(saved.Undo);

            var plan = resumed.Undo.PlanUndo()!;
            Assert.Equal(2, plan.Turn);
            Assert.True(plan.RewindsConversation);
            Assert.False(plan.HasConflicts);
            resumed.Undo.Undo(plan);

            Assert.Equal("class A { int x = 1; }\n", repo.Read("A.cs"));
            Assert.False(File.Exists(repo.Path_("B.cs")));
            Assert.Equal(2, resumed.Session.History.Count);

            var files = new UndoManager(agent.Session, context).ChangedFiles();
            Assert.Equal(2, files.Count);
            Assert.Null(files[1].Original);
        }

        [Fact]
        public async Task The_changes_tool_shows_this_request_or_the_whole_session()
        {
            using var repo = new TempRepo();
            repo.Write("src/a.txt", "one\ntwo\n");
            var context = repo.Context();
            var changes = new ChangesTool();
            Assert.StartsWith("No files were changed for this request.", (await changes.Run(context, new { })).Output);

            context.Backups.CurrentTurn = 1;
            await new ReadTool().Run(context, new { path = "src/a.txt" });
            await new EditTool().Run(context, new { path = "src/a.txt", old_string = "two", new_string = "2" });
            context.Backups.CurrentTurn = 2;
            await new WriteTool().Run(context, new { path = "b.txt", content = "b\n" });

            var now = (await changes.Run(context, new { })).Output;
            Assert.StartsWith("1 changed file:\n- b.txt (new, +1 -0)\n", now);
            Assert.Contains("+b", now);

            var all = (await changes.Run(context, new { all = true })).Output;
            Assert.StartsWith("2 changed files:\n- src/a.txt (+1 -1)\n- b.txt (new, +1 -0)\n", all);
            Assert.Contains("-two\n+2", all);
            Assert.DoesNotContain("b.txt", (await changes.Run(context, new { all = true, path = "src" })).Output);
        }

        [Fact]
        public async Task Changed_files_compare_with_the_content_before_the_first_change()
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", "class A { int x = 1; }\n");
            var (agent, _) = Create(repo, EditScript());
            await Run(agent, "Hi");
            await Run(agent, "Change x and add B");

            var files = agent.Undo.ChangedFiles();

            Assert.Equal(new[] { "A.cs", "B.cs" }, files.Select(f => Path.GetFileName(f.Target)));
            var a = files[0].Diff("A.cs");
            Assert.Equal((1, 1), (a.Added, a.Removed));
            Assert.Contains("-class A { int x = 1; }", a.Text);
            Assert.Contains("+class A { int x = 3; }", a.Text);
            Assert.Equal(new[] { 2 }, files[0].Turns);
            Assert.Equal(1, files[1].Diff("B.cs").Added);
        }
    }
}
