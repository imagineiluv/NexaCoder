using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Which tools are sent with a request, in which order.</summary>
    public class ToolRouterTests
    {
        [Fact]
        public void Tools_are_sent_group_by_group()
        {
            var tools = StandardTools.Create().Add(new TodoWriteTool(new AgentSession()));
            Assert.Equal(
                "read glob grep outline find_symbol todo_write find_references compare_projects edit replace_symbol write rename_symbol move_symbol build test changes run_command",
                string.Join(" ", tools.Definitions(AgentMode.Build).Select(t => t.Name)));
            Assert.All(tools.All, t => Assert.NotEqual(ToolGroups.Other, ToolGroups.Of(t)));
        }

        [Theory]
        [InlineData("원인을 찾아 제품 코드를 고쳐 주세요. 테스트 코드는 고치지 마세요.", true)]
        [InlineData("동작은 바꾸지 말고 빌드 오류만 고쳐줘", true)]
        [InlineData("InvalidOperationException을 던지도록 수정해.", true)]
        [InlineData("이 버그 해결해 줄래?", true)]
        [InlineData("재고 검사를 추가하세요", true)]
        [InlineData("null 검사 추가 부탁드려요", true)]
        [InlineData("Fix the bug in Shelf.", true)]
        [InlineData("Improve the UI", true)]
        [InlineData("Redesign the dashboard", true)]
        [InlineData("Improve the architecture", true)]
        [InlineData("Explain how to redesign the dashboard", false)]
        [InlineData("Find the cause and fix it", true)]
        [InlineData("The total is wrong. Can you fix that?", true)]
        // What a window has to show; not what the answer has to show.
        [InlineData("주문이 없을 때 안내를 창에 보여 주세요.", true)]
        [InlineData("저장하지 않은 줄을 굵은 글씨(Bold)로 보여 주세요", true)]
        [InlineData("음수는 빨간 색으로 표시해 줘", true)]
        [InlineData("저장하면 안내가 사라지게 해 주세요", true)]
        [InlineData("Show the unsaved rows in bold", true)]
        [InlineData("Display the total in the status bar", true)]
        [InlineData("Total을 부르는 곳을 표로 보여 주세요", false)]
        [InlineData("화면에 있는 버튼 목록을 보여 주세요", false)]
        [InlineData("창에 보여 주는 합계는 어디서 계산하나요?", false)]
        [InlineData("프로그램을 실행해서 결과를 화면에 보여 주세요", false)]
        [InlineData("Show me where the total in the window comes from", false)]
        [InlineData("Shelf의 버그 원인만 찾아줘. 고치지는 마.", false)]
        [InlineData("이 버그는 왜 생기나요?", false)]
        [InlineData("값을 바꿔 주는 클래스를 찾아줘", false)]
        [InlineData("왜 여기서 상태를 바꿔 줘야 하나요?", false)]
        [InlineData("최근 변경 내용을 설명해 주세요", false)]
        [InlineData("두 프로젝트를 비교해서 한쪽에만 있는 클래스를 표로 만들어 줘", false)]
        [InlineData("What does this change do, and why was the fix needed?", false)]
        [InlineData("How does it read the lines, add them and write the result?", false)]
        [InlineData("Explain the bug. Do not fix it.", false)]
        public void Only_an_instruction_tells_to_change_code(string request, bool tells) => Assert.Equal(tells, RuleClassifier.TellsToChange(request));

        [Theory]
        [InlineData("CustomerService에 대한 단위 테스트를 tests/Shop.Tests에 추가해 주세요. 제품 코드는 고치지 마세요.", true)]
        [InlineData("OrderService 테스트를 추가해줘", true)]
        [InlineData("OrderService 테스트 코드 작성해줘. 코드는 절대 건드리지 말고.", true)]
        [InlineData("Add unit tests for OrderService", true)]
        [InlineData("Add tests for the discount and don't change the product code.", true)]
        [InlineData("할인 기능을 추가하고 테스트도 추가해줘", false)]
        [InlineData("주문 취소 메서드와 테스트를 추가해줘", false)]
        [InlineData("Total이 틀려. 고치고 테스트를 추가해줘", false)]
        [InlineData("Add a Cancel method with unit tests", false)]
        [InlineData("테스트 코드는 고치지 말고 버그를 고친 뒤 테스트를 추가해줘", false)]
        [InlineData("Shelf의 버그를 고쳐줘. 다른 코드는 바꾸지 마.", false)] // no tests asked for
        public void A_request_for_tests_alone_leaves_the_code_as_it_is(string request, bool stays) =>
            Assert.Equal(stays, CodingAgent.AsksForTests(request) && RuleClassifier.KeepsCode(request));

        const string AskGroups = "core knowledge refs";
        const string ChangeGroups = "core edit refs verify";
        const string RunGroups = "core edit refs shell verify";

        [Theory]
        // The prompts of the eval tasks.
        [InlineData("재고보다 많은 수량을 빼면(Inventory.Remove) 재고가 음수가 되는 문제가 있습니다. 이때 InvalidOperationException을 던지고 재고는 그대로 두도록 고쳐 주세요.", "change", ChangeGroups)]
        [InlineData("OrderServiceTests의 Total_adds_price_times_quantity 테스트가 실패합니다. 원인을 찾아 제품 코드를 고쳐 주세요. 테스트 코드는 고치지 마세요.", "change", ChangeGroups)]
        [InlineData("솔루션이 빌드되지 않습니다. 동작은 바꾸지 말고 빌드 오류만 고쳐 주세요.", "change", ChangeGroups)]
        [InlineData("배송비를 계산하는 클래스를 새 파일로 추가해 주세요", "change", ChangeGroups)]
        [InlineData("주문 취소 기능을 추가해 주세요: OrderService.Cancel(Order order). 주문 수량만큼 재고를 되돌리고 상태를 Cancelled로 바꿉니다.", "change", ChangeGroups)]
        [InlineData("OrderService.Total이 할인된 금액을 돌려주면 됩니다. 테스트도 추가해 주세요.", "change", ChangeGroups)]
        [InlineData("재고가 적은 상품을 찾는 메서드를 추가해 주세요. 상품 이름을 이름순으로 돌려줍니다.", "change", ChangeGroups)]
        [InlineData("OrderLine 클래스를 새 파일 src/Shop/OrderLine.cs로 옮겨 주세요. 동작은 그대로 두세요.", "change", ChangeGroups)]
        [InlineData("OrderService.Total 메서드 이름을 CalculateTotal로 바꿔 주세요.", "change", ChangeGroups)]
        [InlineData("CustomerService에 대한 단위 테스트를 추가해 주세요. 제품 코드는 고치지 마세요.", "change", ChangeGroups)]
        [InlineData("고객 등급(Grade)은 언제, 어디서 바뀌나요? 그 메서드가 어디서 호출되는지 알려 주세요. 코드는 고치지 마세요.", "ask", AskGroups)]
        // Others.
        [InlineData("Where is Grade set, and who calls it? Do not change any code.", "ask", AskGroups)]
        [InlineData("When the stock changes, who receives an email? Which setting turns it off? Do not change any code.", "ask", AskGroups)]
        [InlineData("Gold 고객의 외상 한도를 바꾸려면 어떤 환경 변수를 쓰나요? 코드는 고치지 마세요.", "ask", AskGroups)]
        [InlineData("Where is the change in stock observed and what does it do? Do not change any code.", "ask", AskGroups)]
        [InlineData("Which method of OrderService takes products out of stock, and in which file is it? What does it check first, and which method does it call once the stock is reduced? Do not change any code.", "ask", AskGroups)]
        [InlineData("src/Checksum의 콘솔 프로그램을 빌드하고 실행해서, 출력되는 체크섬 값을 알려 주세요. 코드는 고치지 마세요.", "run", "core refs shell verify")]
        [InlineData("explain OrderService without changing it", "ask", AskGroups)]
        [InlineData("Shelf의 버그 원인만 찾아줘. 고치지는 마.", "ask", AskGroups)]
        [InlineData("Find the cause of the bug in Shelf. Do not change anything.", "ask", AskGroups)]
        [InlineData("버그를 고쳐 주세요. 테스트는 건드리지 마세요.", "change", ChangeGroups)]
        [InlineData("이 버그 해결해 주세요. 테스트는 건드리지 마세요.", "change", ChangeGroups)]
        [InlineData("OrderService 테스트를 만들어 주세요. 제품 코드는 고치지 마세요.", "change", ChangeGroups)]
        [InlineData("프로그램을 실행해서 결과를 알려 줘", "run", RunGroups)]
        [InlineData("테스트 돌려 줘. 실패하면 알려 줘.", "run", RunGroups)]
        [InlineData("run the program and tell me what it prints, don't edit anything", "run", "core refs shell verify")]
        [InlineData("CS0246 오류가 나요", "change", ChangeGroups)]
        [InlineData("https://example.com/a 읽고 요약해 줘", "research", "core knowledge web")]
        [InlineData("주문 화면이 느려요", "change", ChangeGroups)]
        [InlineData("Improve the UI", "change", ChangeGroups)]
        [InlineData("Redesign the dashboard", "change", ChangeGroups)]
        [InlineData("Improve the architecture", "change", ChangeGroups)]
        [InlineData("Explain how to redesign the dashboard", "ask", AskGroups)]
        public void A_request_gets_the_groups_its_words_ask_for(string request, string kind, string groups)
        {
            var route = RuleClassifier.Classify(request);
            Assert.Equal(kind, route.Kind);
            Assert.Equal(groups, string.Join(" ", route.Groups.OrderBy(g => g, System.StringComparer.Ordinal)));
        }

        static (CodingAgent Agent, ToolContext Context) Create(TempRepo repo, ScriptedLlm llm, System.Action<RouterOptions>? set = null)
        {
            var config = new NexaConfig();
            config.Agent.Router.Enabled = true;
            config.Permissions.Add(new PermissionRule("command", "echo hi", PermissionEffect.Allow));
            config.Agent.SelfReview = false;
            config.Build.Verify = "off";
            set?.Invoke(config.Agent.Router);
            var context = repo.Context(config: config);
            return (new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")), context);
        }

        static string Sent(ScriptedLlm llm, int request) => string.Join(" ", llm.Requests[request].Tools.Select(t => t.Name));

        const string AskTools = "read glob grep outline find_symbol find_references compare_projects";
        const string AllTools = AskTools + " edit replace_symbol write rename_symbol move_symbol build test changes run_command";

        [Fact]
        public async Task Explicit_read_only_question_cannot_write_even_if_the_router_is_off()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenCall("write", new { path = "a.txt", content = "changed" }).ThenAnswer("No change made.");
            var (agent, _) = Create(repo, llm, router => router.Enabled = false);
            await agent.RunAsync("What does this file do? Do not change any code.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.False(System.IO.File.Exists(repo.Path_("a.txt")));
        }

        [Fact]
        public async Task A_hidden_tool_runs_when_called_and_brings_its_group_then_everything()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "a.txt", content = "a\n" })
                .ThenCall("run_command", new { command = "echo hi" })
                .ThenAnswer("ok")
                .ThenAnswer("ok")
                .ThenAnswer("ok");
            var (agent, context) = Create(repo, llm);

            await agent.RunAsync("어디서 등급이 바뀌나요?", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AskTools, Sent(llm, 0));
            var sent = llm.Requests[0].Messages;
            Assert.Equal("[note] Other tools, if you need them (call them by name): edit, replace_symbol, write, rename_symbol, move_symbol, build, test, changes, run_command.", sent[1].Content);
            Assert.Equal("어디서 등급이 바뀌나요?", sent[2].Content);
            Assert.Equal("a\n", repo.Read("a.txt"));
            Assert.Equal(AskTools + " edit replace_symbol write rename_symbol move_symbol", Sent(llm, 1));
            Assert.EndsWith("[note] You can now also use: edit, replace_symbol, write, rename_symbol, move_symbol.", llm.Requests[1].Messages.Last().Content);
            Assert.Equal(AllTools, Sent(llm, 2));
            Assert.Equal(2, context.Stats[AgentStats.RouterWidened]);

            // "Go on" keeps them; a new question starts over.
            await agent.RunAsync("계속", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AllTools, Sent(llm, 3));
            await agent.RunAsync("왜 그런가요? 자세히 설명해 주세요.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AskTools, Sent(llm, 4));
        }

        [Fact]
        public async Task A_tool_that_keeps_failing_brings_every_tool()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm();
            for (int i = 0; i < 3; i++) llm.ThenCall("read", new { path = $"missing{i}.txt" });
            llm.ThenAnswer("ok");
            var (agent, _) = Create(repo, llm);

            await agent.RunAsync("explain the settings", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AskTools, Sent(llm, 2));
            Assert.Equal(AllTools, Sent(llm, 3));
            Assert.Equal("a tool kept failing", Assert.Single(agent.Session.LastRoute!.Widened));
            Assert.Equal(
                "{\"kind\":\"ask\",\"start\":[\"core\",\"knowledge\",\"refs\"],\"end\":[\"all\"],\"widened\":[\"a tool kept failing\"]}",
                NexaCoder.Cli.EvalRunner.DescribeRoute(agent)!.ToJsonString());
        }

        [Fact]
        public async Task Settings_always_or_never_offer_tools_and_plan_mode_stays_read_only()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("ok").ThenAnswer("ok");
            var (agent, _) = Create(repo, llm, r =>
            {
                r.AlwaysOffer.Add("shell");
                r.NeverOffer.Add("outline");
                r.ListHiddenTools = false;
            });

            await agent.RunAsync("explain the settings", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal("read glob grep find_symbol find_references compare_projects run_command", Sent(llm, 0));
            Assert.Equal(2, llm.Requests[0].Messages.Count);

            agent.Session.Mode = AgentMode.Plan;
            await agent.RunAsync("add a settings page", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal("read glob grep find_symbol find_references compare_projects build test changes", Sent(llm, 1));
        }

        [Theory]
        // The router off: only "onRequest" is held back.
        [InlineData(false, "auto", "왜 이런가요? 자세히 설명해 주세요.", true)]
        [InlineData(false, "onRequest", "왜 이런가요? 자세히 설명해 주세요.", false)]
        [InlineData(false, "onRequest", "srv에서 찾아 주세요", true)]
        [InlineData(true, "auto", "왜 이런가요? 자세히 설명해 주세요.", false)]
        [InlineData(true, "auto", "echo 도구로 확인해 주세요", true)]
        [InlineData(true, "always", "왜 이런가요? 자세히 설명해 주세요.", true)]
        [InlineData(true, "onRequest", "왜 이런가요? 자세히 설명해 주세요.", false)]
        public async Task An_mcp_server_is_offered_as_its_setting_says(bool router, string offer, string request, bool offered)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Agent.Router.Enabled = router;
            config.Permissions.Add(new PermissionRule("mcp", "srv/echo", PermissionEffect.Allow));
            config.McpServers["srv"] = new McpServerOptions { Command = "unused", Offer = offer };
            using var manager = new McpManager(config, repo.Root, c => new FakeMcpTransport(FakeMcpTransport.DefaultHandler));
            await manager.StartAsync(null, CancellationToken.None);
            var llm = new ScriptedLlm().ThenCall("srv_echo", new { text = "hi" }).ThenAnswer("ok").ThenAnswer("ok");
            var agent = new CodingAgent(llm, StandardTools.Create().AddProvider(manager), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(offered, Sent(llm, 0).Contains("srv_echo"));
            Assert.Equal(!offered, llm.Requests[0].Messages.Any(m => m.Content.Contains("Other tools") && m.Content.Contains("srv_echo")));

            // A call runs either way and brings the server's tools, which "go on" keeps.
            Assert.Contains("echo: hi", llm.Requests[1].Messages.Last().Content);
            Assert.Contains("srv_echo", Sent(llm, 1));
            await agent.RunAsync("계속", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains("srv_echo", Sent(llm, 2));
        }

        [Fact]
        public async Task The_user_can_choose_the_tools_of_the_next_request()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("ok").ThenAnswer("ok").ThenAnswer("ok");
            var (agent, _) = Create(repo, llm);
            Assert.Contains("+ shell: run_command", agent.RunToolsCommand(""));
            Assert.Contains("no tools called 'nope'", agent.RunToolsCommand("ask nope"));

            agent.RunToolsCommand("all");
            Assert.Contains("The next request gets: all.", agent.RunToolsCommand(""));
            await agent.RunAsync("explain the settings", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AllTools, Sent(llm, 0));

            // For one request only.
            await agent.RunAsync("explain the settings", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AskTools, Sent(llm, 1));
            Assert.Contains("Last request: ask.\n+ core: read, glob", agent.RunToolsCommand(""));
            Assert.Contains("\n- shell: run_command", agent.RunToolsCommand(""));

            agent.RunToolsCommand("ask shell");
            await agent.RunAsync("add a settings page", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AskTools + " run_command", Sent(llm, 2));
        }

        [Fact]
        public async Task The_transcript_says_which_tools_were_chosen()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Agent.Router.Enabled = true;
            config.Permissions.Add(new PermissionRule("command", "echo hi", PermissionEffect.Allow));
            var log = new TranscriptLog(repo.Path_("log/s.jsonl"));
            var llm = new ScriptedLlm().ThenCall("run_command", new { command = "echo hi" }).ThenAnswer("ok");
            await new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""), log: log)
                .RunAsync("explain the settings", NullAgentObserver.Instance, CancellationToken.None);

            var routes = repo.Read("log/s.jsonl").Split('\n').Where(l => l.Contains("\"route\"")).ToList();
            Assert.Equal(2, routes.Count);
            Assert.Contains("\"route\":\"ask\",\"groups\":[\"core\",\"knowledge\",\"refs\"]", routes[0]);
            Assert.Contains("\"shell\"],\"widened\":\"called run_command\"", routes[1]);
        }

        [Fact]
        public async Task The_router_is_off_by_default()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("ok");
            var context = repo.Context();
            await new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, "")).RunAsync("왜?", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(AllTools, Sent(llm, 0));
            Assert.Equal(2, llm.Requests[0].Messages.Count);
        }

        [Fact]
        public async Task A_tool_that_is_not_offered_can_still_be_called_in_text()
        {
            var chunk = new JsonObject
            {
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["delta"] = new JsonObject { ["content"] = "<tool_call>{\"name\":\"bash\",\"arguments\":{\"command\":\"dir\"}}</tool_call>" },
                }),
            };
            var body = "data: " + chunk.ToJsonString() + "\n\ndata: [DONE]\n\n";
            var offered = new[] { new ToolDefinition("read", "", new JsonObject()) };

            async Task<ChatResponse> Send(ChatRequest request)
            {
                using var client = new OpenAiChatClient(new LlmOptions(), new FakeHttpHandler(body));
                return await client.CompleteAsync(request, null, CancellationToken.None);
            }

            Assert.Empty((await Send(new ChatRequest { Tools = offered })).ToolCalls);
            Assert.Equal("bash", Assert.Single((await Send(new ChatRequest { Tools = offered, KnownToolNames = StandardTools.Create().KnownNames })).ToolCalls).Name);
            Assert.Empty((await Send(new ChatRequest { KnownToolNames = StandardTools.Create().KnownNames })).ToolCalls); // no tools: a summary
        }

        [Fact]
        public void The_prompt_follows_the_tool_list_in_text_mode_only()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            var few = new[] { new ToolDefinition("read", "Reads.", new JsonObject()) };
            var more = new[] { few[0], new ToolDefinition("edit", "Edits.", new JsonObject()) };

            var native = new SystemPromptBuilder(repo.Root, config, "");
            Assert.Same(native.Build(AgentMode.Build, few), native.Build(AgentMode.Build, more));

            config.Llm.ToolMode = "text";
            var text = new SystemPromptBuilder(repo.Root, config, "");
            Assert.DoesNotContain("## edit", text.Build(AgentMode.Build, few));
            Assert.Contains("## edit", text.Build(AgentMode.Build, more));
            Assert.Same(text.Build(AgentMode.Build, few), text.Build(AgentMode.Build, few));
        }
    }
}
