using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Desktop.Commands;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class OwnAgentTests
    {
        const string Check = "---\nname: map-check\ndescription: Compares the addresses in the code with the table # not the values\ntools: [Read, grep, bash]\nsteps: 3\n---\n# Rules\n- Say OK for each row that fits.\n";

        sealed class Notices : NullAgentObserver
        {
            public List<string> Texts { get; } = new();
            public override void OnNotice(string message) => Texts.Add(message);
        }

        static (SubagentHost Host, CodingAgent Agent, ToolRegistry Tools) Create(TempRepo repo, ILlmClient llm, Action<NexaConfig>? set = null)
        {
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            set?.Invoke(config);
            var context = repo.Context(config: config);
            var session = new AgentSession();
            var tools = StandardTools.Create().Add(new TodoWriteTool(session));
            var builder = new SystemPromptBuilder(repo.Root, config, "");
            var runner = new SubagentRunner(llm, tools, builder, session);
            var own = new OwnAgents(repo.Root);
            var places = new WorkPlaces(config, context.Permissions, null);
            if (config.Agent.Subagent.Enabled) tools.Add(new SubagentTool(runner, session, config, null, own.All));
            var agent = new CodingAgent(llm, tools, context, builder, session);
            return (new SubagentHost(agent, runner, places) { Own = own }, agent, tools);
        }

        [Fact]
        public void An_agent_is_read_from_its_file()
        {
            using var repo = new TempRepo();
            using var home = new TempRepo();
            repo.Write(".agents/agents/map-check.md", Check);
            repo.Write(".agents/agents/설비점검.md", "코드의 주소를 표와 견준다.\n");
            home.Write("map-check.md", "the user's, with the same name\n");
            home.Write("format.md", "---\r\nkind: edit\r\n---\r\nTidy the file.\r\n");
            var own = new OwnAgents(repo.Root, home.Root);
            Assert.Equal(new[] { "format", "map-check", "설비점검" }, own.All.Select(a => a.Name));

            var check = own.Find("MAP-check")!;
            Assert.Equal((SubagentKind.Explore, "Compares the addresses in the code with the table", false), (check.Base, check.Description, check.ChangesFiles));
            Assert.Equal(repo.Path_(".agents/agents/map-check.md"), check.Path);
            Assert.Equal(3, check.MaxSteps(new SubagentOptions()));
            Assert.Equal(new[] { "grep", "read" }, check.Tools(StandardTools.Create()).All.Select(t => t.Name).OrderBy(n => n)); // no command: explore has none
            Assert.True(own.Find("format")!.ChangesFiles);
            Assert.Null(own.Find("explore"));

            var config = new NexaConfig();
            var rules = check.RulesFor(config, out var cut);
            Assert.False(cut);
            Assert.StartsWith(SubagentKind.Explore.Rules, rules);
            Assert.EndsWith("- Say OK for each row that fits.", rules);
        }

        [Theory]
        [InlineData("review.md", "Look.", "the name \"review\" is taken by NexaCoder itself")]
        [InlineData("new.md", "Look.", "the name \"new\" is taken")]
        [InlineData("12.md", "Look.", "\"12\" cannot be its name")]
        [InlineData("two words.md", "Look.", "\"two words\" cannot be its name")]
        [InlineData("a.md", "---\nkind: admin\n---\nLook.", "kind is \"admin\"; it can be explore, review, edit")]
        [InlineData("a.md", "---\nsteps: many\n---\nLook.", "steps is \"many\"")]
        [InlineData("a.md", "---\nname: a\n---\n\n", "it says nothing about what to do")]
        public void A_file_that_cannot_be_used_is_named_with_the_reason(string file, string text, string reason)
        {
            using var repo = new TempRepo();
            repo.Write(".agents/agents/" + file, text);
            repo.Write(".agents/agents/good.md", "Look.");
            var own = new OwnAgents(repo.Root);
            Assert.Equal("good", Assert.Single(own.Read(out var problems)).Name);
            Assert.Contains(reason, Assert.Single(problems));
            Assert.StartsWith("The agent in .agents/agents/" + file + " is not used: ", problems[0]);
            Assert.Contains(problems[0], AgentCommand.UsageWith(own));
        }

        [Fact]
        public void A_long_text_leaves_a_small_window_room_for_the_code()
        {
            var lines = string.Join("\n", Enumerable.Range(1, 1000).Select(i => $"- rule number {i}"));
            var agent = OwnAgents.Parse("long", lines, "long.md");
            var config = new NexaConfig();
            config.Llm.ContextWindow = 8192;
            var rules = agent.RulesFor(config, out var cut);
            Assert.True(cut);
            Assert.InRange(rules.Length, 2900, 3400);
            Assert.Matches("- rule number [0-9]+$", rules);
        }

        [Fact]
        public void What_agent_is_asked_for_with_own_ones()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/agents/map-check.md", Check);
            repo.Write(".agents/agents/audit.md", "---\nkind: review\n---\nLook.");
            var own = new OwnAgents(repo.Root);
            (AgentAction, string, string, bool) Read(string argument)
            {
                var c = AgentCommand.Read(argument, new SubagentRuns(), own);
                return (c.Action, c.Kind.Name, c.Text, c.LacksTask);
            }

            Assert.Equal((AgentAction.Start, "map-check", "Line 1", false), Read("Map-Check Line 1"));
            Assert.Equal((AgentAction.Start, "map-check", "", true), Read("map-check"));
            Assert.Equal((AgentAction.Start, "audit", "", false), Read("audit")); // as review: the changes made so far
            Assert.Equal((AgentAction.New, "explore", "plc", false), Read("new plc"));
            Assert.Equal((AgentAction.New, "explore", "", true), Read("new"));
            Assert.Equal((AgentAction.Start, "explore", "new orders of today", false), Read("new orders of today"));
        }

        [Fact]
        public async Task The_user_starts_an_own_agent()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            repo.Write(".agents/agents/map-check.md", Check);
            repo.Write(".agents/agents/none.md", "---\ntools: build\n---\nLook.");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "a.txt" }).ThenAnswer("OK (a.txt:1).");
            var (host, agent, _) = Create(repo, llm);
            var done = await host.StartAsync(host.Own.Find("map-check")!, "Is a.txt right?", new Notices(), CancellationToken.None);

            Assert.Equal("OK (a.txt:1).", done.Result.FinalText);
            Assert.Contains("You are the agent \"map-check\" of this project.", llm.Requests[0].Messages[0].Content);
            Assert.Contains("- Say OK for each row that fits.", llm.Requests[0].Messages[0].Content);
            Assert.Equal(new[] { "grep", "read" }, llm.Requests[0].Tools.Select(t => t.Name).OrderBy(n => n));
            Assert.Contains("[from subagent 1, map-check]", agent.Session.History.Last().Content);
            Assert.Equal(1, agent.Context.Stats["subagent.explore"]);

            // Its file names only a tool that its kind does not have: it does not get the others instead.
            int before = agent.Session.History.Count;
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(host.Own.Find("none")!, "Look", new Notices(), CancellationToken.None));
            Assert.Contains("names build, and explore has", refused.Message);
            Assert.Equal(before, agent.Session.History.Count);
        }

        [Fact]
        public async Task The_model_gets_the_own_agents_of_the_kinds_it_may_use()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x\n");
            repo.Write(".agents/agents/map-check.md", Check);
            repo.Write(".agents/agents/audit.md", "---\ndescription: Looks at the changes.\nkind: review\n---\nLook.");
            repo.Write(".agents/agents/tidy.md", "---\nkind: edit\n---\nTidy.");
            var llm = new ScriptedLlm().ThenCall("subagent", new { task = "Is a.txt right?", kind = "map-check" }).ThenCall("read", new { path = "a.txt" }).ThenAnswer("OK (a.txt:1).").ThenAnswer("Yes.");
            var (_, agent, tools) = Create(repo, llm, c => c.Agent.Subagent.Enabled = true);
            var kinds = tools.Find("subagent")!.Parameters["properties"]!["kind"]!;
            Assert.Equal(new[] { "explore", "review", "audit", "map-check" }, kinds["enum"]!.AsArray().Select(k => (string)k!));
            Assert.EndsWith("audit: Looks at the changes. map-check: Compares the addresses in the code with the table.", (string)kinds["description"]!);

            await agent.RunAsync("look into it", new Notices(), CancellationToken.None);
            Assert.Equal("[subagent map-check: 2 steps]\nOK (a.txt:1).", llm.Requests[3].Messages.Last(m => m.Role == Roles.Tool).Content);

            // An agent that changes files has to be allowed by its name or its kind; a small model only searches.
            var own = new OwnAgents(repo.Root).All;
            var config = new NexaConfig();
            config.Agent.Subagent.Kinds = new List<string> { "tidy", "gone" };
            Assert.Equal(new[] { "tidy" }, SubagentKind.Allowed(config, own).Select(k => k.Name));
            Assert.Equal(new[] { "gone" }, SubagentKind.Unknown(config.Agent.Subagent, own));
            config.Agent.Subagent.Kinds = new List<string> { "explore", "review", "edit" };
            config.Agent.Profile = "small";
            Assert.Equal(new[] { "explore", "map-check" }, SubagentKind.Allowed(config, own).Select(k => k.Name));
        }

        [Fact]
        public void A_new_file_waits_until_it_is_filled_in()
        {
            using var repo = new TempRepo();
            var own = new OwnAgents(repo.Root);
            var path = own.Create("plc-map");
            Assert.Equal(repo.Path_(".nexacoder/agents/plc-map.md"), path);
            Assert.Contains("nobody has written yet", Assert.Single(Problems()));
            Assert.Throws<InvalidOperationException>(() => own.Create("plc-map"));

            File.WriteAllText(path, File.ReadAllText(path).Replace("Write here what it has to look at, what counts as a mistake, and what its report should say.", "Check the map."));
            Assert.Empty(Problems());
            Assert.Equal((SubagentKind.Explore, "What it is for, in one line"), (own.Find("plc-map")!.Base, own.Find("plc-map")!.Description));
            Assert.Throws<InvalidOperationException>(() => own.Create("plc-map"));
            Assert.Throws<InvalidOperationException>(() => own.Create("edit"));
            Assert.Throws<InvalidOperationException>(() => own.Create("..\\x"));

            IReadOnlyList<string> Problems()
            {
                own.Read(out var problems);
                return problems;
            }
        }

        [Fact]
        public void The_desktop_app_offers_the_agents_after_the_command()
        {
            var own = new[] { OwnAgents.Parse("map-check", Check, "map-check.md") };
            string Offered(string input) => SlashCommands.IsForAgent(input) ? string.Join(", ", SlashCommands.SuggestAgents(input, own).Select(c => c.Usage)) : "-";
            Assert.Equal("/agent map-check <task>, /agent review [what], /agent edit <change>, /agent new <name>", Offered("/agent "));
            Assert.Equal("/agent map-check <task>", Offered("/agent MA"));
            Assert.Equal("", Offered("/agent Orders"));
            Assert.Equal("-", Offered("/agent"));
            Assert.Equal("-", Offered("/agent map-check Line"));
        }
    }
}
