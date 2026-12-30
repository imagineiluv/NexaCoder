using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class AgentTests
    {
        sealed class Notices : NullAgentObserver
        {
            public List<string> Messages { get; } = new();
            public List<ToolResult> Results { get; } = new();
            public override void OnNotice(string message) => Messages.Add(message);
            public override void OnToolResult(ToolCall call, ToolResult result) => Results.Add(result);
        }

        static CodingAgent CreateAgent(TempRepo repo, ILlmClient llm, NexaConfig? config = null, ToolRegistry? tools = null)
        {
            config ??= new NexaConfig();
            var ctx = repo.Context(config: config);
            var prompt = new SystemPromptBuilder(repo.Root, config, ProjectScanner.BuildContext(repo.Root, ctx.Walker));
            return new CodingAgent(llm, tools ?? StandardTools.Create(), ctx, prompt);
        }

        [Fact]
        public async Task Runs_tools_until_the_model_answers()
        {
            using var repo = new TempRepo();
            repo.Write("src/Calc.cs", "class Calc { int Add(int a, int b) => a + b; }\n");
            var llm = new ScriptedLlm()
                .ThenCall("find_symbol", new { name = "Add" })
                .ThenCall("read", new { path = "src/Calc.cs" })
                .ThenCall("edit", new { path = "src/Calc.cs", old_string = "int Add(", new_string = "public int Add(" })
                .ThenAnswer("Made Add public.");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("make Add public", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(4, result.Steps);
            Assert.Equal("Made Add public.", result.FinalText);
            Assert.Contains("public int Add(", repo.Read("src/Calc.cs"));
            Assert.All(observer.Results, r => Assert.False(r.IsError, r.Output));

            // Every request starts with the same system prompt (stable prefix for the server's cache).
            var systems = llm.Requests.Select(r => r.Messages[0].Content).Distinct().ToList();
            Assert.Single(systems);
            Assert.Contains("src/Calc.cs", llm.Requests[1].Messages.Last().Content);
        }

        [Fact]
        public async Task Bad_arguments_and_unknown_tools_become_corrective_errors()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { ToolCalls = new ToolCall[] { new ToolCall("1", "read", "{not json") } })
                .Then(new ChatResponse { ToolCalls = new ToolCall[] { new ToolCall("2", "read", "{}") } })
                .Then(new ChatResponse { ToolCalls = new ToolCall[] { new ToolCall("3", "delete_everything", "{}") } })
                .Then(new ChatResponse { ToolCalls = new ToolCall[] { new ToolCall("4", "read_file", "\"{\\\"path\\\": \\\"missing.txt\\\"}\"") } })
                .ThenAnswer("done");
            var agent = CreateAgent(repo, llm);

            var observer = new CallRecorder();
            var result = await agent.RunAsync("go", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            var toolMessages = agent.Session.History.Where(m => m.Role == Roles.Tool).Select(m => m.Content!).ToList();
            Assert.Contains("not valid JSON", toolMessages[0]);
            Assert.Contains("Missing required parameter(s) for read: path", toolMessages[1]);
            Assert.Contains("Unknown tool 'delete_everything'", toolMessages[2]);
            Assert.Contains("missing.txt does not exist", toolMessages[3]); // alias + double-encoded JSON handled

            // Each refused call is shown as a call, then its error: the window and the console know which tool failed.
            Assert.Equal(new[] { "call 1", "result 1", "call 2", "result 2", "call 3", "result 3", "call 4", "result 4" }, observer.Events);
            Assert.Equal("read", observer.Summaries[0]);
            Assert.Equal("delete_everything", observer.Summaries[2]);
        }

        [Fact]
        public async Task Backslashes_a_model_did_not_escape_are_read_as_written()
        {
            using var repo = new TempRepo();
            repo.Write("src/Services/OrderService.cs", "class OrderService { }\n");
            repo.Write("src/new/Order.cs", "void Cancel() { }\nvoid Cancellation() { }\n");
            var llm = new ScriptedLlm()
                // \s, \w and \S are not JSON escapes: the whole call used to fail as invalid JSON.
                .Then(new ChatResponse { ToolCalls = new ToolCall[] { new ToolCall("1", "grep", @"{""pattern"": ""class\s+Order\w+"", ""path"": ""src\Services""}") } })
                // \b and \n are JSON escapes, for a backspace and a line break: a word boundary and a folder were meant.
                .Then(new ChatResponse { ToolCalls = new ToolCall[] { new ToolCall("2", "grep", @"{""pattern"": ""\bCancel\b"", ""path"": ""src\new""}") } })
                // The same object twice.
                .Then(new ChatResponse { ToolCalls = new ToolCall[] { new ToolCall("3", "read", @"{""path"": ""src/new/Order.cs""}{""path"": ""src/new/Order.cs""}") } })
                .ThenAnswer("done");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("find it", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.All(observer.Results, r => Assert.False(r.IsError, r.Output));
            var tools = agent.Session.History.Where(m => m.Role == Roles.Tool).Select(m => m.Content!).ToList();
            Assert.Contains("src/Services/OrderService.cs:1", tools[0]);
            Assert.Contains("src/new/Order.cs:1", tools[1]);
            Assert.DoesNotContain("Cancellation", tools[1]);
            Assert.Contains("void Cancellation()", tools[2]);
        }

        [Fact]
        public void Arguments_with_line_breaks_and_unescaped_backslashes_parse()
        {
            var args = CodingAgent.ParseArguments("{\"path\": \"C:\\users\\a.txt\", \"content\": \"one\ntwo\", \"name\": \"caf\\u00e9\",}");

            Assert.Equal(@"C:\users\a.txt", args["path"]!.GetValue<string>());
            Assert.Equal("one\ntwo", args["content"]!.GetValue<string>());
            Assert.Equal("caf\u00e9", args["name"]!.GetValue<string>());
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => CodingAgent.ParseArguments("{\"path\": \"a.cs\", "));
        }

        sealed class CallRecorder : NullAgentObserver
        {
            public List<string> Events { get; } = new();
            public List<string> Summaries { get; } = new();
            public override void OnToolCall(ToolCall call, string summary) { Events.Add("call " + call.Id); Summaries.Add(summary); }
            public override void OnToolResult(ToolCall call, ToolResult result) => Events.Add("result " + call.Id);
        }

        [Fact]
        public async Task Repeated_identical_calls_are_blocked_then_the_run_stops()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x");
            var llm = new ScriptedLlm();
            for (int i = 0; i < 10; i++) llm.ThenCall("read", new { path = "a.txt" });
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("loop", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.DoomLoop, result.Reason);
            Assert.Equal(5, result.Steps);
            Assert.Contains(observer.Messages, m => m.Contains("Blocked a repeated read"));
            Assert.Contains("kept repeating the same tool call", llm.Requests.Last().Messages.Last().Content);
            Assert.Equal(6, llm.Requests.Count);
        }

        [Fact]
        public async Task Two_calls_taking_turns_are_blocked_like_a_repeated_one()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x");
            repo.Write("b.txt", "y");
            var llm = new ScriptedLlm();
            for (int i = 0; i < 10; i++) llm.ThenCall("read", new { path = i % 2 == 0 ? "a.txt" : "b.txt" });
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("loop", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.DoomLoop, result.Reason);
            Assert.Equal(8, result.Steps);
            Assert.All(observer.Results.Take(5), r => Assert.False(r.IsError, r.Output));
            Assert.Contains("back and forth", llm.Requests[6].Messages.Last().Content);
        }

        [Fact]
        public async Task A_reply_that_announces_a_step_without_taking_it_is_asked_to_go_on()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x");
            var llm = new ScriptedLlm()
                .ThenAnswer("I found the class. Let me read a.txt:")
                .ThenCall("read", new { path = "a.txt" })
                .ThenAnswer("a.txt holds x.");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("what is in a.txt", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(3, result.Steps);
            Assert.Equal("a.txt holds x.", result.FinalText);
            Assert.Contains(observer.Messages, m => m.Contains("asking it to go on"));
            var history = llm.Requests[1].Messages;
            Assert.Equal("I found the class. Let me read a.txt:", history[history.Count - 2].Content);
            Assert.Contains("made no tool call", history.Last().Content);
        }

        [Fact]
        public async Task Announced_steps_are_asked_for_twice_at_most()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm().ThenAnswer("I'll check the file.").ThenAnswer("I'll check the file.").ThenAnswer("I'll check the file.");
            var agent = CreateAgent(repo, llm);

            var result = await agent.RunAsync("check", new Notices(), CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(3, result.Steps);
            Assert.Equal(3, llm.Requests.Count);
        }

        [Theory]
        [InlineData("Let me read Program.cs:", true)]
        [InlineData("I found the bug. Now I'll fix it.", true)]
        [InlineData("Next, I need to check the build.", true)]
        [InlineData("원인을 찾았습니다. 이제 수정하겠습니다.", true)]
        [InlineData("테스트를 실행해 볼게요", true)]
        [InlineData("파일 내용을 확인합니다:", true)]
        [InlineData("Made Add public.", false)]
        [InlineData("Let me know if you need anything else.", false)]
        [InlineData("Shall I add tests as well?", false)]
        [InlineData("I'll add tests if you want me to.", false)]
        [InlineData("필요하시면 테스트도 추가하겠습니다.", false)]
        [InlineData("이상으로 작업을 마치겠습니다.", false)]
        [InlineData("The build passes.\n\n```\nok\n```", false)]
        [InlineData("| a | b |", false)]
        public void Telling_an_announced_step_from_an_answer(string reply, bool expected)
        {
            Assert.Equal(expected, CodingAgent.AnnouncesWork(reply));
        }

        [Fact]
        public void Advice_after_repeated_failures_of_one_tool_or_one_files_edits()
        {
            var stuck = new StuckDetector();

            Assert.Null(stuck.AfterResult("grep", null, isError: true));
            Assert.Null(stuck.AfterResult("grep", null, isError: true));
            Assert.Contains("grep failed 3 times in a row", stuck.AfterResult("grep", null, isError: true));
            Assert.Null(stuck.AfterResult("grep", null, isError: false));
            Assert.Null(stuck.AfterResult("grep", null, isError: true));

            Assert.Null(stuck.AfterResult("edit", "src/A.cs", isError: true));
            Assert.Null(stuck.AfterResult("edit", "src/B.cs", isError: false));
            Assert.Contains("Editing src/A.cs failed 2 times", stuck.AfterResult("edit", "src/A.cs", isError: true));
            stuck.AfterResult("edit", "src/A.cs", isError: true);
            Assert.Contains("Editing src/A.cs failed 4 times. Do not send the same edit again", stuck.AfterResult("edit", "src/A.cs", isError: true));
            Assert.Null(stuck.AfterResult("edit", "src/A.cs", isError: false));
            Assert.Null(stuck.AfterResult("edit", "src/A.cs", isError: true));
        }

        [Fact]
        public async Task A_reply_without_text_is_asked_again_and_left_out_of_the_history()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { Content = "", Reasoning = "The user wants a greeting." })
                .ThenAnswer("Hello.");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("say hello", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal("Hello.", result.FinalText);
            var second = llm.Requests[1].Messages;
            Assert.Equal(MessageKind.Note, second.Last().Kind);
            Assert.Contains("no text for the user", second.Last().Content);
            Assert.DoesNotContain(agent.Session.History, m => m.Role == Roles.Assistant && string.IsNullOrEmpty(m.Content));
            Assert.Contains(observer.Messages, m => m.Contains("ended without an answer; asking it again"));
        }

        [Fact]
        public async Task A_reply_cut_off_at_the_output_limit_is_continued()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { Content = "First half, ", FinishReason = "length" })
                .ThenAnswer("second half.");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("explain", observer, CancellationToken.None);

            Assert.Equal("First half, second half.", result.FinalText);
            Assert.Contains("Continue exactly where it stopped", llm.Requests[1].Messages.Last().Content);
            Assert.Equal("First half, ", llm.Requests[1].Messages[llm.Requests[1].Messages.Count - 2].Content);
            Assert.Contains(observer.Messages, m => m.Contains("asking the model to continue"));
        }

        [Fact]
        public async Task A_reply_that_repeats_itself_is_not_continued_but_asked_to_decide()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { Content = "But the test expects 13. ", FinishReason = RepeatedText.FinishReason })
                .ThenAnswer("The test is wrong.");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("explain", observer, CancellationToken.None);

            Assert.Equal("The test is wrong.", result.FinalText);
            var note = llm.Requests[1].Messages.Last().Content;
            Assert.Contains("You wrote the same sentences again and again", note);
            Assert.DoesNotContain("Continue exactly", note);
            Assert.False(llm.Requests[1].RequireTool);
            Assert.Contains(observer.Messages, m => m.Contains("asked it to decide"));
            Assert.Equal(1, agent.Context.Stats[AgentStats.AnswerRepeated]);
            Assert.Equal(0, agent.Context.Stats[AgentStats.AnswerCutOff]);
        }

        [Fact]
        public async Task Reasoning_that_used_up_the_output_limit_gets_more_room_and_less_thinking()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Llm.MaxOutputTokens = 1000;
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { Content = "", Reasoning = "Let me think about this at length...", FinishReason = "length" })
                .Then(new ChatResponse { Content = "", Reasoning = "Still thinking...", FinishReason = "length" })
                .ThenAnswer("Done.")
                .ThenAnswer("Again.");
            var agent = CreateAgent(repo, llm, config);

            await agent.RunAsync("think", NullAgentObserver.Instance, CancellationToken.None);
            await agent.RunAsync("and again", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Null(llm.Requests[0].MaxTokens);
            Assert.Equal(2000, llm.Requests[1].MaxTokens);
            Assert.Equal(4000, llm.Requests[2].MaxTokens);
            Assert.Null(llm.Requests[3].MaxTokens);
            Assert.Equal(new[] { false, true, true, false }, llm.Requests.Select(r => r.ThinkLess));
            Assert.Contains("used up the output limit", llm.Requests[1].Messages.Last().Content);
        }

        [Fact]
        public async Task After_two_more_empty_replies_the_request_ends_with_a_notice()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { Content = " " })
                .Then(new ChatResponse { Content = "" })
                .Then(new ChatResponse { Content = "" });
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();

            var result = await agent.RunAsync("hello?", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.Error, result.Reason);
            Assert.Contains("No answer", result.FinalText);
            Assert.Equal(3, llm.Requests.Count);
            Assert.Equal(Roles.Assistant, agent.Session.History.Last().Role);
            Assert.Contains(observer.Messages, m => m.Contains("also when asked again") && m.Contains("llm.reasoningEffort"));
        }


        [Fact]
        public async Task Blank_recovery_after_a_write_never_executes_a_second_mutation()
        {
            using var repo=new TempRepo();
            var llm=new ScriptedLlm()
               .ThenCall("write",new {path="out.txt",content="first"})
               .Then(new ChatResponse {Content=""})
               .ThenCall("write",new {path="out.txt",content="second"})
               .ThenAnswer("The first action completed.");
            var agent=CreateAgent(repo,llm);
            var observer=new Notices();
            var result=await agent.RunAsync("Write out.txt with first.",observer,CancellationToken.None);
            Assert.Equal("first",repo.Read("out.txt"));
            Assert.Equal(AgentStopReason.Completed,result.Reason);
            Assert.Equal(4,llm.Requests.Count);
            Assert.Empty(llm.Requests[2].Tools);
            Assert.Empty(llm.Requests[3].Tools);
            Assert.Single(observer.Results.Where(r=>!r.IsError));
        }

        [Fact]
        public async Task Blank_recovery_with_repeated_announcements_is_bounded_and_never_replays_tools()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("write", new { path = "out.txt", content = "first" })
                .ThenAnswer("")
                .ThenAnswer("Let me check the file.")
                .ThenAnswer("Let me check the file.");
            var agent = CreateAgent(repo, llm);
            var observer = new Notices();
            var result = await agent.RunAsync("Write out.txt with first.", observer, CancellationToken.None);
            Assert.Equal("first", repo.Read("out.txt"));
            Assert.Equal(AgentStopReason.Error, result.Reason);
            Assert.Contains("No answer", result.FinalText);
            Assert.Equal(4, llm.Requests.Count);
            Assert.Empty(llm.Requests[2].Tools);
            Assert.Empty(llm.Requests[3].Tools);
            Assert.Single(observer.Results.Where(r => !r.IsError));
        }

        [Fact]
        public async Task Blank_recovery_can_return_a_normal_answer_without_another_user_request()
        {
            using var repo=new TempRepo();
            var llm=new ScriptedLlm().Then(new ChatResponse {Content=""}).ThenAnswer("Recovered.");
            var agent=CreateAgent(repo,llm);
            var result=await agent.RunAsync("hello?",new Notices(),CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed,result.Reason);
            Assert.Equal("Recovered.",result.FinalText);
            Assert.Equal(2,llm.Requests.Count);
        }


        [Fact]
        public async Task No_answer_after_a_tool_keeps_evidence_and_warns_not_to_replay()
        {
            using var repo=new TempRepo();
            var llm=new ScriptedLlm().ThenCall("write",new {path="out.txt",content="first"})
                .Then(new ChatResponse {Content=""}).Then(new ChatResponse {Content=""}).Then(new ChatResponse {Content=""});
            var agent=CreateAgent(repo,llm);
            var result=await agent.RunAsync("Write out.txt with first.",new Notices(),CancellationToken.None);
            Assert.Equal(AgentStopReason.Error,result.Reason);
            Assert.Contains("earlier tool results",result.FinalText);
            Assert.Contains("not replayed",result.FinalText);
            Assert.Equal("first",repo.Read("out.txt"));
            Assert.Equal(4,llm.Requests.Count);
        }


        [Fact]
        public async Task A_call_in_a_reply_that_broke_off_is_not_run_and_the_model_is_asked_once_more()
        {
            using var repo=new TempRepo();
            static string Write(string content) => "data: " + System.Text.Json.JsonSerializer.Serialize(new
            {
                choices=new[] {new {delta=new {tool_calls=new[] {new {index=0,id="call_"+content,
                    function=new {name="write",arguments=System.Text.Json.JsonSerializer.Serialize(new {path="out.txt",content})}}}}}}
            }) + "\n\n";
            var handler=new SequenceHttpHandler(Write("first")+"data: [DONE]\n\n",Write("second"),
                "data: {\"choices\":[{\"delta\":{\"content\":\"Written.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            using var llm=new OpenAiChatClient(new LlmOptions(),handler);
            var agent=CreateAgent(repo,llm);
            var result=await agent.RunAsync("Write out.txt with first.",new Notices(),CancellationToken.None);
            Assert.Equal(AgentStopReason.Completed,result.Reason);
            Assert.Equal("Written.",result.FinalText);
            Assert.Equal("first",repo.Read("out.txt"));
            Assert.Equal(3,handler.RequestBodies.Count);
        }

        [Fact]
        public async Task When_no_answer_comes_the_last_thoughts_are_shown_and_the_reply_is_logged()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            var log = new TranscriptLog(System.IO.Path.Combine(repo.Root, "log", "s1.jsonl"));
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { Content = "", Reasoning = "first", RawExchange = "REPLY one" })
                .Then(new ChatResponse { Content = "", Reasoning = new string('x', 2000) + "\nThe bug is in Parse." + new string('.', 400) })
                .Then(new ChatResponse { Content = "", RawExchange = "REPLY three" });
            var agent = new CodingAgent(llm, new ToolRegistry(), context, new SystemPromptBuilder(repo.Root, context.Config, ""), log: log);
            var observer = new Notices();

            var result = await agent.RunAsync("where is the bug?", observer, CancellationToken.None);

            Assert.Equal("[No answer. The end of the model's thoughts:]\n...The bug is in Parse." + new string('.', 400), result.FinalText);
            Assert.Equal(result.FinalText, agent.Session.History.Last().Content);
            Assert.Contains(observer.Messages, m => m.Contains("s1.empty-replies.log"));
            var written = System.IO.File.ReadAllText(log.EmptyRepliesPath);
            Assert.Contains("REPLY one", written);
            Assert.Contains("REPLY three", written);
        }

        [Fact]
        public void The_step_budget_asks_for_the_change_and_says_when_few_steps_are_left()
        {
            var said = new StepBudget(40, wantsChange: true);
            var notes = Enumerable.Range(1, 40).Select(step => (Step: step, Note: said.After(step, changed: false))).Where(n => n.Note is not null).ToList();
            Assert.Equal(new[] { 20, 30, 35 }, notes.Select(n => n.Step));
            Assert.StartsWith("20 of 40 steps are used and nothing is changed yet.", notes[0].Note);
            Assert.StartsWith("5 steps are left for this request, then it stops. Nothing is changed yet", notes[2].Note);

            // With the change made, or for a question, only the end is worth a word; with a small limit nothing is.
            var made = new StepBudget(40, wantsChange: true);
            Assert.Equal(new[] { 35 }, Enumerable.Range(1, 40).Where(step => made.After(step, changed: true) is not null));
            var question = new StepBudget(16, wantsChange: false);
            Assert.Equal(new[] { 13 }, Enumerable.Range(1, 16).Where(step => question.After(step, changed: false) is { } n && !n.Contains("changed yet")));
            var small = new StepBudget(6, wantsChange: true);
            Assert.DoesNotContain(Enumerable.Range(1, 6), step => small.After(step, changed: false) is not null);
        }

        [Fact]
        public async Task A_request_for_a_fix_that_only_reads_is_told_to_make_the_change()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Agent.MaxSteps = 12;
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm();
            for (int i = 0; i < 8; i++)
            {
                repo.Write($"{i}.txt", "x");
                llm.ThenCall("read", new { path = $"{i}.txt" });
            }

            llm.ThenCall("edit", new { path = "0.txt", old_string = "x", new_string = "y" }).ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("0.txt의 버그를 고쳐 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            var results = agent.Session.History.Where(m => m.Role == Roles.Tool).Select(m => m.Content!).ToList();
            Assert.Equal(new[] { 5 }, Enumerable.Range(0, 8).Where(i => results[i].Contains("[note] 6 of 12 steps are used and nothing is changed yet.")));
            Assert.Contains("[note] 3 steps are left for this request, then it stops. Do only what is still missing.", results[8]);
            Assert.Equal(2, agent.Context.Stats[AgentStats.NudgeSteps]);
        }

        /// <summary>A model said twice what the cause was, and searched on until the limit.</summary>
        [Theory]
        [InlineData("qwen3-8b", true)]
        [InlineData("qwen3-coder-480b", false)]
        public async Task In_the_last_quarter_of_the_steps_a_small_model_changes_something_before_it_searches_again(string model, bool stops)
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x");
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Agent.MaxSteps = 16;
            config.Agent.SelfReview = false;
            config.Agent.EditVotes = 1;
            var llm = new ScriptedLlm();
            for (int i = 0; i < 13; i++) llm.ThenCall("grep", new { pattern = "word" + i });
            llm.ThenCall("read", new { path = "a.txt" }).ThenCall("edit", new { path = "a.txt", old_string = "x", new_string = "y" })
                .ThenCall("grep", new { pattern = "after" }).ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("a.txt의 버그를 고쳐 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            bool Offered(int step, string tool) => llm.Requests[step - 1].Tools.Any(t => t.Name == tool);
            var results = agent.Session.History.Where(m => m.Role == Roles.Tool).Select(m => m.Content!).ToList();
            Assert.Equal("y", repo.Read("a.txt"));
            Assert.True(Offered(12, "grep"));
            Assert.Equal(!stops, Offered(13, "grep"));
            Assert.True(Offered(13, "read") && Offered(13, "edit"));
            Assert.Equal(stops, results[11].Contains("you can only read, edit, build and test, not search."));
            Assert.Equal(stops, results[12].StartsWith("ERROR: grep is not offered any more: step 13 of 16", StringComparison.Ordinal));
            Assert.Equal(stops ? 1 : 0, agent.Context.Stats[AgentStats.CallsSearchStopped]);
            Assert.True(Offered(16, "grep"));
            Assert.DoesNotContain("not offered", results[15]);
        }

        const string Shelf = "class Shelf\n{\n    bool Fits(string a, string b)\n    {\n        return a == b;\n    }\n\n    int Left(int have, int need)\n    {\n        return have - need;\n    }\n}\n";

        static ScriptedLlm ThenEdit(ScriptedLlm llm, string path, string from, string to) => llm.ThenCall("edit", new { path, old_string = from, new_string = to }, content: "Change " + to);

        [Fact]
        public async Task The_first_change_for_a_bug_goes_where_most_answers_put_it()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            repo.Write("tests/ShelfTests.cs", "class ShelfTests\n{\n}\n");
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" }).ThenCall("read", new { path = "tests/ShelfTests.cs" });
            ThenEdit(llm, "tests/ShelfTests.cs", "{\n}", "{\n    int x;\n}"); // a test comes first: no vote on it
            ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return a.ToLower() == b.ToLower();");
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return a == b;"); // changes nothing: no vote
            ThenEdit(llm, "Shelf.cs", "        return a == b;", "        // without case\n        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);");
            ThenEdit(llm, "Shelf.cs", "return have - need;", "return have;");
            llm.ThenCall("read", new { path = "Rack.cs" });
            for (int i = 0; i < 2; i++) ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;");
            for (int i = 0; i < 3; i++) ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
            llm.ThenAnswer("Fixed.").ThenAnswer("Fixed."); // asked to run the changed test in between
            repo.Write("Rack.cs", "class Rack\n{\n}\n");
            var agent = CreateAgent(repo, llm, config);
            agent.Session.History.Add(ChatMessage.User("Files:\n- Shelf.cs: class Shelf\n- Rack.cs: class Rack", MessageKind.Note));
            await agent.RunAsync("Shelf의 버그를 고쳐 주세요.", new CallRecorder(), CancellationToken.None);

            // Two against two: nothing is changed before the model has read more. The reply is not in the conversation.
            Assert.Equal(new[] { "read", "read", "edit", "read", "edit" }, agent.Session.History.Where(m => m.ToolCalls is { Count: > 0 }).Select(m => m.ToolCalls![0].Name));
            var note = agent.Session.History.Single(m => m.Kind == MessageKind.Note && m.Content!.Contains("did not keep to one place")).Content!;
            Assert.Contains("one place: Shelf.cs:10, Shelf.cs:5. ", note);
            Assert.Contains("not read yet: Rack.cs. ", note);
            Assert.Equal(new[] { "read", "test" }, llm.Requests.Select(r => r.RequiredToolName).Where(n => n is not null));

            // The second vote decides, and its answer is in the conversation as if it had come first.
            Assert.Contains("return need - have;", repo.Read("Shelf.cs"));
            Assert.Contains("return a == b;", repo.Read("Shelf.cs"));
            Assert.Equal(new[] { false, false, false, false, true, true, true, true, false, false, true, true, true, true, false, false }, llm.Requests.Select(r => r.Varied));
            Assert.Equal(2, agent.Context.Stats[AgentStats.EditVoted]);
            Assert.Equal(1, agent.Context.Stats[AgentStats.EditUndecided]);
            Assert.Equal(1, agent.Context.Stats[AgentStats.EditVotedOther]);
        }

        [Theory]
        [InlineData("tool_calls", 200, true)] // what vLLM says
        [InlineData("length", 0, true)]
        [InlineData("tool_calls", 90, false)]
        public async Task A_call_that_was_cut_off_is_sent_again_shorter(string reason, int tokens, bool cutOff)
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\ntwo\n");
            var config = new NexaConfig();
            config.Llm.MaxOutputTokens = 200;
            var arguments = "{\"path\": \"a.txt\", \"old_string\": \"one\", \"new_string\": \"" + string.Concat(Enumerable.Repeat("one more line\\n", 200));
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { ToolCalls = new[] { new ToolCall("c1", "edit", arguments) }, FinishReason = reason, Usage = new TokenUsage(10, tokens) })
                .ThenAnswer("Too long.");
            var agent = CreateAgent(repo, llm, config);

            await agent.RunAsync("Make a.txt longer.", NullAgentObserver.Instance, CancellationToken.None);

            var result = agent.Session.History.First(m => m.Role == Roles.Tool).Content!;
            Assert.Equal(cutOff, result.Contains("longer than a reply may be (200 tokens). Nothing was done. Send it again, but shorter: old_string and new_string with only the lines that change"));
            Assert.Equal(!cutOff, result.Contains("not valid JSON"));
            Assert.Equal(cutOff ? 400 : arguments.Length, agent.Session.History.First(m => m.ToolCalls?.Count > 0).ToolCalls![0].Arguments.Length);
            Assert.Equal(cutOff ? 1 : 0, agent.Context.Stats[AgentStats.CallsCutOff]);
            Assert.Equal("one\ntwo\n", repo.Read("a.txt"));
        }

        [Fact]
        public async Task The_log_has_all_of_a_call_that_was_cut_off()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "one\n");
            var config = new NexaConfig();
            config.Llm.MaxOutputTokens = 200;
            var arguments = "{\"path\": \"a.txt\", \"content\": \"" + string.Concat(Enumerable.Repeat("one more line\\n", 200));
            var llm = new ScriptedLlm()
                .Then(new ChatResponse { ToolCalls = new[] { new ToolCall("c1", "write", arguments) }, FinishReason = "length", Usage = new TokenUsage(10, 200) })
                .ThenAnswer("Too long.");
            var path = repo.Path_("log/s.jsonl");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new WriteTool()), context, new SystemPromptBuilder(repo.Root, config, ""), log: new TranscriptLog(path));

            await agent.RunAsync("Make a.txt longer.", NullAgentObserver.Instance, CancellationToken.None);

            var entry = Assert.Single(System.IO.File.ReadAllLines(path).Select(l => System.Text.Json.Nodes.JsonNode.Parse(l)!).Where(o => o["cutOff"] is not null));
            Assert.Equal(("write", "c1", arguments), ((string?)entry["cutOff"], (string?)entry["tool_call_id"], (string?)entry["arguments"]));
            Assert.Equal(400, agent.Session.History.First(m => m.ToolCalls?.Count > 0).ToolCalls![0].Arguments.Length);
        }

        [Theory]
        [InlineData("{\"path\": \"a.cs\", \"new_string\": \"int a;\\n", true)]
        [InlineData("{\"path\": \"a.cs\", \"new_string\": \"int a;\n int b", true)]
        [InlineData("{\"path\": \"a.cs\"", true)]
        [InlineData("{\"path\": \"a.cs\"}", false)]
        [InlineData("{\"path\": a.cs", false)]
        [InlineData("", false)]
        public void An_unfinished_object_is_known(string json, bool unfinished) => Assert.Equal(unfinished, LenientJson.IsUnfinished(json));

        /// <summary>A check before the loop or a change in it: the model knew the place, and was told that it did not.</summary>
        [Fact]
        public async Task Answers_that_change_neighbouring_lines_keep_to_one_place()
        {
            using var repo = new TempRepo();
            repo.Write("Cart.cs", "class Cart\n{\n    void Pay()\n    {\n        foreach (var line in Lines)\n        {\n            Remove(line);\n        }\n    }\n}\n");
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Cart.cs" });
            for (int i = 0; i < 2; i++) ThenEdit(llm, "Cart.cs", "            Remove(line);", "            if (Has(line)) Remove(line);");
            for (int i = 0; i < 2; i++) ThenEdit(llm, "Cart.cs", "foreach (var line in Lines)", "foreach (var line in Checked(Lines))");
            llm.ThenCall("read", new { path = "Cart.cs" }).ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Cart의 버그를 고쳐 주세요.", new CallRecorder(), CancellationToken.None);

            Assert.Contains("if (Has(line)) Remove(line);", repo.Read("Cart.cs"));
            Assert.Equal(1, agent.Context.Stats[AgentStats.EditVoted]);
            Assert.Equal(0, agent.Context.Stats[AgentStats.EditUndecided]);
        }

        [Theory]
        [InlineData(2, false)] // two for one place and none for another: that is the place
        [InlineData(1, true)]
        public async Task Answers_without_a_vote_do_not_speak_against_the_only_place(int votes, bool asks)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            for (int i = 0; i < 5; i++)
            {
                if (i < votes) ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
                else llm.ThenCall("read", new { path = "Shelf.cs" });
            }

            if (asks) for (int i = 0; i < 3; i++) ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
            llm.ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Shelf의 버그를 고쳐 주세요.", new CallRecorder(), CancellationToken.None);

            Assert.Contains("return need - have;", repo.Read("Shelf.cs"));
            Assert.Equal(asks ? 1 : 0, agent.Context.Stats[AgentStats.EditUndecided]);
            Assert.Equal(asks, agent.Session.History.Any(m => m.Content?.Contains("you sent only one usable change to what the code does: Shelf.cs:") == true));
        }

        [Theory]
        [InlineData("qwen3-8b", "버그를 고쳐 주세요.", true)]
        [InlineData("qwen3-coder-480b", "버그를 고쳐 주세요.", false)]
        [InlineData("qwen3-8b", "기능을 추가해 주세요.", false)]
        public async Task The_vote_ends_when_more_than_half_agree_and_is_for_bugs_with_a_small_model(string model, string request, bool votes)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
            if (votes)
            {
                ThenEdit(llm, "Shelf.cs", "return a == b;", "return a.ToLower() == b.ToLower();");
                ThenEdit(llm, "Shelf.cs", "return a == b;", "return a.Equals(b);");
                llm.ThenCall("replace_symbol", new { path = "Shelf.cs", symbol = "Shelf.Fits", new_code = "bool Fits(string a, string b)\n{\n    return b == a;\n}" });
            }

            llm.ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Shelf의 " + request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains(votes ? "return a.ToLower() == b.ToLower();" : "return need - have;", repo.Read("Shelf.cs"));
            Assert.Contains(votes ? "return have - need;" : "return a == b;", repo.Read("Shelf.cs"));
            Assert.Equal(votes ? 1 : 0, agent.Context.Stats[AgentStats.EditVotedOther]);
            Assert.Equal(1, agent.Context.Backups.Count);
        }

        [Fact]
        public async Task A_model_that_goes_on_reading_the_same_can_only_change_code_and_then_test_it()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            foreach (var name in new[] { "A", "B" }) repo.Write(name + ".cs", $"class {name} {{ }}\n");
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            void ReadInTurn(int rounds)
            {
                for (int i = 0; i < rounds; i++) llm.ThenCall("read", new { path = "A.cs", limit = 10 + i }).ThenCall("read", new { path = "B.cs", limit = 10 + i });
            }

            ReadInTurn(4); // notes with the 3rd and the 4th of each: four, and after three only changes are offered
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;");
            ReadInTurn(3);
            llm.ThenCall("build", new { }).ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Fix the bug in Shelf.", NullAgentObserver.Instance, CancellationToken.None);

            var offered = llm.Requests.Select(r => r.Tools.Any(t => t.Name == "read")).ToList();
            Assert.Equal(new[] { 8, 9 }, Enumerable.Range(0, offered.Count).Where(i => !offered[i]));
            Assert.All(llm.Requests[8].Tools, t => Assert.Contains(t.Name, new[] { "edit", "write", "replace_symbol" }));
            Assert.Equal(new[] { "edit", "test", "test" }, llm.Requests.Select(r => r.RequiredToolName).Where(n => n is not null));
            Assert.Equal("edit", llm.Requests[9].RequiredToolName);
            Assert.Equal(1, agent.Context.Stats[AgentStats.ChangeForced]);
            Assert.Contains("return b == a;", repo.Read("Shelf.cs"));
        }

        [Theory]
        [InlineData("Shelf 클래스가 무엇을 하는지 설명해 주세요.")]
        [InlineData("A와 B 두 프로젝트를 비교해서 한쪽에만 있는 클래스를 알려줘.")]
        [InlineData("Why does Shelf.Left return a negative number? Do not change anything.")]
        [InlineData("Shelf의 버그 원인만 찾아줘. 고치지는 마.")]
        public async Task A_question_is_never_turned_into_a_change(string question)
        {
            using var repo = new TempRepo();
            foreach (var name in new[] { "A", "B" }) repo.Write(name + ".cs", $"class {name} {{ }}\n");
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm();
            for (int i = 0; i < 5; i++) llm.ThenCall("read", new { path = "A.cs", limit = 10 + i }).ThenCall("read", new { path = "B.cs", limit = 10 + i });
            llm.ThenAnswer("It compares two names.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync(question, NullAgentObserver.Instance, CancellationToken.None);

            Assert.All(llm.Requests, r => Assert.Contains(r.Tools, t => t.Name == "read"));
            Assert.All(llm.Requests, r => Assert.Null(r.RequiredToolName));
            Assert.Equal(6, agent.Context.Stats[AgentStats.ReadAgain]);
            Assert.DoesNotContain(agent.Session.History, m => m.Role == Roles.Tool && (m.Content!.Contains("make the change") || m.Content.Contains("only change") || m.Content.Contains("is changed yet")));
            Assert.Contains(agent.Session.History, m => m.Role == Roles.Tool && m.Content!.Contains("give your answer now"));
        }

        [Fact]
        public async Task Searches_that_go_round_in_circles_end_with_a_test_of_the_change()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;");
            foreach (var pattern in new[] { "have", "need", "Left", "have", "need", "Left", "have" }) llm.ThenCall("grep", new { pattern });
            llm.ThenCall("build", new { }).ThenCall("grep", new { pattern = "need" }).ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Fix the bug in Shelf.", NullAgentObserver.Instance, CancellationToken.None);

            var searches = agent.Session.History.Where(m => m.ToolName == "grep").Select(m => m.Content!).ToList();
            Assert.All(searches.Take(6), s => Assert.Contains("Shelf.cs", s));
            Assert.StartsWith("ERROR: You have made this grep call before", searches[6]);
            Assert.Contains("call test now", searches[6]);
            Assert.Contains("nothing was built or tested since", searches[5]);
            Assert.Equal(new[] { "test", "test" }, llm.Requests.Select(r => r.RequiredToolName).Where(n => n is not null)); // after the sixth look, and when the seventh was refused
            Assert.StartsWith("ERROR: You have made this grep call before", searches[7]);
            Assert.DoesNotContain("call test now", searches[7]);
            Assert.Equal(2, agent.Context.Stats[AgentStats.SearchAgain]);

            var again = new ReadAgain(agent.Session.History, agent.Context, change: true);
            Assert.True(again.Unchecked);
            again.Ran(check: true);
            Assert.False(again.Unchecked);
            for (int i = 0; i < 2; i++) Assert.Null(again.Refusal("grep", "x"));
            Assert.EndsWith("make the change at the most likely place now.", again.Refusal("grep", "x"));
            again.Ran(check: false);
            Assert.Null(again.Refusal("grep", "x"));
        }

        [Theory]
        [InlineData("Shelf.cs", true)]
        [InlineData("README.md", false)] // nothing to build
        public async Task A_change_that_nothing_has_built_is_tested_before_the_model_looks_on_and_on(string path, bool told)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            repo.Write("README.md", "return a == b;\n");
            foreach (var name in new[] { "A", "B", "C", "D", "E", "F", "G" }) repo.Write(name + ".cs", $"class {name} {{ }}\n");
            repo.Write("test.cmd", "@exit /b 0\r\n");
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Build.TestCommand = ".\test.cmd";
            var llm = new ScriptedLlm().ThenCall("read", new { path });
            ThenEdit(llm, path, "return a == b;", "return b == a;");
            foreach (var name in new[] { "A", "B", "C", "D", "E", "F" }) llm.ThenCall("read", new { path = name + ".cs" });
            llm.ThenCall("test", new { });
            llm.ThenCall("read", new { path = "G.cs" });
            for (int i = 0; i < 3; i++) llm.ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);

            await agent.RunAsync("Fix the comparison in " + path + ".", NullAgentObserver.Instance, CancellationToken.None);

            var reads = agent.Session.History.Where(m => m.ToolName == "read").Select(m => m.Content!).ToList();
            Assert.Equal(told ? new[] { 6 } : new int[0], Enumerable.Range(0, reads.Count).Where(i => reads[i].Contains("nothing was built or tested since")));
            Assert.Equal(told ? 1 : 0, agent.Context.Stats[AgentStats.ReadBeforeCheck]);
            Assert.Equal(told ? new[] { "test" } : new string[0], llm.Requests.Select(r => r.RequiredToolName).Where(n => n is not null));
            if (told) Assert.EndsWith("\n\n[note] You changed Shelf.cs, and nothing was built or tested since. Looking at more files does not show whether it works. Call test now, it builds too, and correct what it finds.", reads[6]);
        }

        // The look-on hint is tested independently from the process runner. A custom command
        // exiting zero is not full-suite evidence, so model a default test tool with a real-shaped receipt.
        sealed class FullSuiteReceiptTool : ITool
        {
            public string Name => "test";
            public string Description => "fake test suite receipt";
            public JsonObject Parameters { get; } = Schema.Object();
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "test";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                var job = new CheckJob { IsTest = true, IsDefaultTarget = args.GetString("project") is null,
                    Filter = args.GetString("filter"), Tool = "dotnet", WorkingDirectory = context.Root, Display = "fake suite" };
                var cases = new TestRunSummary { Total = 1, Passed = 1 };
                cases.Cases.Add(new TestCaseResult("ShelfTests.Equal", "Passed", null, null, null)
                    { FullName = "ShelfTests.Equal", Source = context.ResolvePath("tests/bin/Debug/Shelf.Tests.dll") });
                var report = new CheckReport(CheckOutcome.Passed, "Tests passed: fake suite.")
                    { Tests = cases, InputFingerprint = VerificationInputs.Capture(context.Root) };
                report = context.Verification.Record(job, report, context.Backups.Version);
                return Task.FromResult(new ToolResult(report.Text, report.Outcome != CheckOutcome.Passed));
            }
        }

        [Fact]
        public async Task A_change_that_passed_its_tests_is_named_when_the_model_looks_on()
        {
            const string done = "You changed Shelf.cs for this request, and the tests passed on the code as it is now. If something the request asks for is still missing, make that change now. " +
                                "If nothing is, give your answer: what you did, in a few sentences.";
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            foreach (var name in new[] { "A", "B", "C", "D", "E", "F" }) repo.Write(name + ".cs", $"class {name} {{ }}\n");
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;");
            llm.ThenCall("test", new { });
            foreach (var name in new[] { "A", "B", "C", "D", "Missing", "F" }) llm.ThenCall("read", new { path = name + ".cs" });
            llm.Then(new ChatResponse { Content = "But the test expects 13. ", FinishReason = RepeatedText.FinishReason });
            llm.ThenAnswer("Fixed.");
            var tools = new ToolRegistry();
            foreach (var tool in StandardTools.Create().All.Where(t => t.Name != "test")) tools.Add(tool);
            tools.Add(new FullSuiteReceiptTool());
            var agent = CreateAgent(repo, llm, config, tools);
            var result = await agent.RunAsync("Fix the bug in Shelf.", NullAgentObserver.Instance, CancellationToken.None);

            var reads = agent.Session.History.Where(m => m.ToolName == "read").Select(m => m.Content!).ToList();
            Assert.Equal(new[] { 5 }, Enumerable.Range(0, reads.Count).Where(i => reads[i].Contains("tests passed")));
            Assert.StartsWith("ERROR: Missing.cs does not exist", reads[5]);
            Assert.EndsWith("\n\n[note] " + done, reads[5]);
            Assert.Equal(1, agent.Context.Stats[AgentStats.ReadAfterCheck]);
            Assert.EndsWith("give your answer in a few sentences.\n" + done, agent.Session.History.Last(m => m.Kind == MessageKind.Note).Content);
            Assert.Equal("Fixed.", result.FinalText);

            // Reading in circles: no word of the most likely place, where right code would be changed.
            var again = new ReadAgain(agent.Session.History, agent.Context, change: true);
            for (int i = 0; i < 2; i++) Assert.Null(again.Refusal("grep", "x"));
            Assert.EndsWith("its result is the same. " + done, again.Refusal("grep", "x"));
            Assert.Null(new ReadAgain(agent.Session.History, agent.Context, change: false).Done);
            agent.Context.Backups.Save(repo.Path_("Shelf.cs")); // changed again: not tested
            Assert.Null(again.Done);
        }

        [Fact]
        public async Task A_vote_without_a_usable_answer_is_held_once_more()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            config.Agent.EditVotes = 3;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            for (int i = 0; i < 3; i++) ThenEdit(llm, "Shelf.cs", "return a == b;", "return a == b;"); // the code is right already: changes nothing
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;");
            ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
            ThenEdit(llm, "Shelf.cs", "return have - need;", "return have;");
            llm.ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Shelf의 버그를 고쳐 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("return need - have;", repo.Read("Shelf.cs"));
            Assert.Equal(2, agent.Context.Stats[AgentStats.EditVoted]);
            Assert.Equal(new[] { false, false, true, true, false, true, true, false }, llm.Requests.Select(r => r.Varied));
        }

        [Theory]
        [InlineData(2, 1, "Shelf.cs")] // the second vote is split too: the place with two answers of the first
        [InlineData(1, 1, "Rack.cs")] // as many for each: the later one
        [InlineData(2, 3, "Rack.cs")] // the second vote is clear
        public async Task Two_split_votes_are_counted_together(int before, int after, string changed)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            repo.Write("Rack.cs", Shelf.Replace("Shelf", "Rack"));
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" }).ThenCall("read", new { path = "Rack.cs" });
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;");
            for (int i = 0; i < before; i++) ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
            for (int i = 0; i < 4 - before; i++) llm.ThenCall("read", new { path = "Rack.cs" });
            for (int i = 0; i < after; i++) ThenEdit(llm, "Rack.cs", "return have - need;", "return need - have;");
            if (after < 3)
            {
                ThenEdit(llm, "Rack.cs", "return a == b;", "return b == a;");
                for (int i = 0; i < 4 - after; i++) llm.ThenCall("read", new { path = "Shelf.cs" });
            }

            llm.ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Shelf의 버그를 고쳐 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            foreach (var file in new[] { "Shelf.cs", "Rack.cs" })
            {
                Assert.Equal(file == changed, repo.Read(file).Contains("return need - have;"));
                Assert.Contains("return a == b;", repo.Read(file));
            }

            Assert.Equal(2, agent.Context.Stats[AgentStats.EditVoted]);
            Assert.Equal(1, agent.Context.Stats[AgentStats.EditUndecided]);
        }

        [Fact]
        public async Task An_answer_that_looks_at_more_code_does_not_take_the_first_change_away()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            for (int round = 0; round < 2; round++)
            {
                ThenEdit(llm, "Shelf.cs", "return have - need;", "return need - have;");
                for (int i = 0; i < 4; i++) llm.ThenCall("read", new { path = "Shelf.cs" });
            }

            llm.ThenAnswer("Fixed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Shelf의 버그를 고쳐 주세요.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains("return need - have;", repo.Read("Shelf.cs"));
            Assert.Equal(2, agent.Context.Stats[AgentStats.EditVoted]);
        }

        [Fact]
        public async Task A_file_read_again_and_again_is_named_with_those_not_read_yet()
        {
            using var repo = new TempRepo();
            foreach (var name in new[] { "A", "B", "C" }) repo.Write(name + ".cs", $"class {name} {{ }}\n");
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm();
            for (int i = 0; i < 3; i++) llm.ThenCall("read", new { path = "A.cs" }).ThenCall("read", new { path = "B.cs", limit = 10 + i });
            llm.ThenCall("write", new { path = "D.cs", content = "class D { }\n" }).ThenCall("read", new { path = "A.cs" }).ThenAnswer("Done.");
            var agent = CreateAgent(repo, llm, config);
            agent.Session.History.Add(ChatMessage.User("Files:\n- A.cs: class A\n- C.cs: class C", MessageKind.Note));
            await agent.RunAsync("Fix the bug.", NullAgentObserver.Instance, CancellationToken.None);

            var reads = agent.Session.History.Where(m => m.Role == Roles.Tool && m.ToolName == "read").Select(m => m.Content!).ToList();
            Assert.Equal(new[] { 4, 5 }, Enumerable.Range(0, reads.Count).Where(i => reads[i].Contains("times now")));
            Assert.Contains("read this part of A.cs 3 times now", reads[4]);
            Assert.Contains("not read yet: C.cs.", reads[4]);
            Assert.Equal(2, agent.Context.Stats[AgentStats.ReadAgain]);
        }

        [Theory]
        // The same lines, from a little further up each time.
        [InlineData("1-60 60-63 59-63 54-63 50-63 45-63 40-63", "3 3 4 4")]
        // What is new is read for the first time, whatever stands around it.
        [InlineData("1-60 30-90 60-120 90-150 1-150", "")]
        // Parts of a long file, each once more.
        [InlineData("1-200 201-400 401-600 1-200 201-400 401-600", "")]
        [InlineData("1-200 201-400 1-200 201-400 1-200", "3")]
        [InlineData("1-300 10-20 100-110 200-210 10-20 12-20", "3 4")]
        public void Lines_are_known_again_when_the_read_begins_elsewhere(string reads, string noted)
        {
            using var repo = new TempRepo();
            var again = new ReadAgain(Array.Empty<ChatMessage>(), repo.Context(), change: true);
            var notes = reads.Split(' ').Select(r => again.After($"A.cs (lines {r} of 1000)\n    1| x")).Where(n => n is not null);
            Assert.Equal(noted, string.Join(" ", notes.Select(n => Regex.Match(n!, @"part of A\.cs (\d+) times").Groups[1].Value)));
        }

        [Fact]
        public void The_changed_lines_are_those_of_the_code()
        {
            Assert.Equal(new[] { 5 }, EditVote.ChangedLines(Shelf, Shelf.Replace("return a == b;", "// same letters\n            return a.Equals(b);")));
            Assert.Equal(new[] { 5 }, EditVote.ChangedLines(Shelf, Shelf.Replace("        return a == b;", "        if (a is null)\n        {\n            return false;\n        }\n\n        return a == b;")));
            Assert.Empty(EditVote.ChangedLines(Shelf, "using System;\n" + Shelf.Replace("        return a", "            return a")));
            Assert.Equal(new[] { 5, 10 }, EditVote.ChangedLines(Shelf, Shelf.Replace("a == b", "b == a").Replace("have - need", "have")).OrderBy(l => l));
        }

        [Fact]
        public async Task The_step_limit_ends_with_a_summary_and_runs_no_more_tools()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "a");
            repo.Write("b.txt", "b");
            var config = new NexaConfig();
            config.Agent.MaxSteps = 2;
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "a.txt" })
                .ThenCall("read", new { path = "b.txt" })
                .ThenCall("read", new { path = "c.txt" }, content: "I read a.txt and b.txt; c.txt is left.");
            var agent = CreateAgent(repo, llm, config);
            var observer = new CallRecorder();

            var result = await agent.RunAsync("read them all", observer, CancellationToken.None);

            Assert.Equal(AgentStopReason.MaxSteps, result.Reason);
            Assert.Equal("I read a.txt and b.txt; c.txt is left.", result.FinalText);
            Assert.Equal(2, observer.Summaries.Count);
            var note = llm.Requests[2].Messages.Last();
            Assert.Equal(MessageKind.Note, note.Kind);
            Assert.Contains("after 2 steps", note.Content);
            Assert.Contains("Do not call any tool", note.Content);
            var last = agent.Session.History.Last();
            Assert.Equal(Roles.Tool, last.Role);
            Assert.Contains("not run", last.Content);
        }

        [Theory]
        [InlineData("The current implementation already ensures that no stock is deducted. Therefore, no changes are needed.", true)]
        [InlineData("No further code changes are required.", true)]
        [InlineData("The code does not need to be changed.", true)]
        [InlineData("This is not a bug.", true)]
        [InlineData("코드를 확인했습니다. 수정할 필요가 없습니다.", true)]
        [InlineData("이미 그렇게 처리되어 있습니다.", true)]
        [InlineData("변경할 것은 없습니다.", true)]
        [InlineData("I changed the method; the test passes.", false)]
        [InlineData("Order.Pay has to be changed, for the check is missing.", false)]
        [InlineData("재고를 먼저 확인하도록 수정했습니다.", false)]
        public void An_answer_that_says_nothing_is_wrong(string answer, bool expected) => Assert.Equal(expected, CodingAgent.NothingWrong.IsMatch(answer));

        [Theory]
        [InlineData("Fix the bug in Shelf.", "qwen3-8b", true)]
        [InlineData("Fix the bug in Shelf.", "big-model-400b", false)]
        [InlineData("What is the bug in Shelf?", "qwen3-8b", false)]
        public async Task A_small_model_that_finds_nothing_wrong_looks_once_more(string request, string model, bool asked)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            config.Llm.Model = model;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" }).ThenAnswer("Shelf already does that. No changes are needed.");
            if (asked) llm.ThenCall("read", new { path = "Shelf.cs", offset = 2 }).ThenAnswer("It is right: no changes are needed.");
            var agent = CreateAgent(repo, llm, config);
            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason); // the second time it is believed
            Assert.Equal(asked ? 4 : 2, llm.Requests.Count);
            Assert.Equal(asked ? 1 : 0, agent.Context.Stats[AgentStats.NudgeNothingWrong]);
            if (!asked) return;
            Assert.True(llm.Requests[2].RequireTool);
            Assert.Contains("take that as a fact", llm.Requests[2].Messages.Last().Content);
        }

        [Theory]
        [InlineData("Inventory.Remove의 문제를 해결했습니다. 이제 재고가 부족하면 예외를 던지도록 수정했습니다.", true)]
        [InlineData("재고 확인이 추가되었습니다.", true)]
        [InlineData("비교하는 부분을 고쳤습니다.", true)]
        [InlineData("I've fixed the comparison in Shelf.", true)]
        [InlineData("The bug has been fixed.", true)]
        [InlineData("- Added a check for the stock", true)]
        [InlineData("I have not changed anything.", false)]
        [InlineData("코드는 수정하지 않았습니다.", false)]
        [InlineData("수정했다가 되돌렸습니다.", false)]
        [InlineData("The check has to be added.", false)]
        [InlineData("재고를 확인하도록 수정해야 합니다.", false)]
        public void An_answer_that_says_a_change_was_made(string answer, bool expected) => Assert.Equal(expected, CodingAgent.ClaimsChange.IsMatch(answer));

        [Theory]
        [InlineData("Fix the bug in Shelf.", "I have fixed the comparison, and all tests pass.", true)]
        [InlineData("Shelf의 버그를 고쳐 주세요.", "Shelf의 비교를 수정했습니다.", true)]
        [InlineData("What did you change in Shelf?", "I have fixed the comparison.", false)]
        [InlineData("Fix the bug in Shelf.", "The fix:\n```csharp\nreturn b == a;\n```\nThis solves it.", true)]
        [InlineData("Fix the bug in Shelf.", "The code is right as it is; no change is needed.", false)]
        [InlineData("Fix the bug in Shelf.", "This would do:\n```csharp\nreturn b == a;\n```\nShould null be equal to null?", false)]
        [InlineData("What is the bug in Shelf?", "It should be:\n```csharp\nreturn b == a;\n```", false)]
        public async Task A_change_that_is_only_in_the_answer_has_to_be_made(string request, string answer, bool asked)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" }).ThenAnswer(answer);
            if (asked) ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;").ThenAnswer("Fixed:\n```csharp\nreturn b == a;\n```");
            var agent = CreateAgent(repo, llm, config);
            var result = await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(asked ? 4 : 2, llm.Requests.Count);
            Assert.Equal(asked ? 1 : 0, agent.Context.Stats[AgentStats.NudgeNotMade]);
            if (asked) Assert.Contains("No file is changed", llm.Requests[2].Messages.Last().Content);
            Assert.Equal(asked, repo.Read("Shelf.cs").Contains("return b == a;"));
        }

        [Theory]
        [InlineData("Shelf 창에서 Temp 1을 305로 바꿔 줘", true)]
        [InlineData("Shelf 창에서 비교가 틀려. 코드를 고쳐 줘", false)]
        public async Task A_value_changed_in_an_open_window_is_no_change_of_the_code(string request, bool inWindow)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Agent.SelfReview = false;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" }).ThenAnswer("값을 바꿨습니다.");
            if (!inWindow) ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;").ThenAnswer("고쳤습니다.");
            var agent = CreateAgent(repo, llm, config);
            agent.NamedWindow = (_, _) => Task.FromResult<string?>("Open on this PC now: window 1. Shelf.exe");
            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Contains(llm.Requests[0].Messages, m => m.Content == "[note] Open on this PC now: window 1. Shelf.exe");
            Assert.Equal(inWindow ? 2 : 4, llm.Requests.Count);
            Assert.Equal(inWindow ? 0 : 1, agent.Context.Stats[AgentStats.NudgeNotMade]);
        }

        [Fact]
        public async Task A_value_changed_to_and_fro_is_noticed()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "tag: start\nitem: STATE\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "a.txt" });
            var values = new[] { "start", "PORT", "PORT.PORT", "PORT", "PORT.PORT", "PORT_BLOCK" };
            for (int i = 1; i < values.Length; i++) ThenEdit(llm, "a.txt", "tag: " + values[i - 1] + "\n", "tag: " + values[i] + "\n");
            llm.ThenAnswer("Done.");
            var agent = CreateAgent(repo, llm);
            await agent.RunAsync("Correct a.txt", NullAgentObserver.Instance, CancellationToken.None);

            var results = llm.Requests.Last().Messages.Where(m => m.Role == Roles.Tool).Select(m => m.Content.Contains("to and fro between the same versions")).ToList();
            Assert.Equal(new[] { false, false, false, false, true, false }, results); // going back once can be right
            Assert.Equal(1, agent.Context.Stats[AgentStats.EditsBackAndForth]);
        }

        /// <summary>Told to read the last error again, an 8B model could not: with a window of 8K it had gone from the conversation.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)] // the check passed since
        public async Task The_last_error_is_shown_again_with_the_word_about_changing_to_and_fro(bool passed)
        {
            const string Error = "오류: a.txt: 되돌아가는 연결: \"b -> a\". 새 노드를 만들어 그리로 잇는다.";
            using var repo = new TempRepo();
            repo.Write("a.txt", "tag: start\nitem: STATE\n");
            var llm = new ScriptedLlm().ThenCall("read", new { path = "a.txt" }).ThenCall("flow_check", new { });
            if (passed) llm.ThenCall("flow_check", new { again = true });
            var values = new[] { "start", "A", "B", "A", "B" };
            for (int i = 1; i < values.Length; i++) ThenEdit(llm, "a.txt", "tag: " + values[i - 1] + "\n", "tag: " + values[i] + "\n");
            llm.ThenAnswer("Done.");
            var agent = CreateAgent(repo, llm, tools: StandardTools.Create().Add(new FlowCheckTool("검사 a.txt\n[A] " + Error + "\n오류 1개, 경고 0개.", passed ? "오류 0개, 경고 0개." : null)));
            await agent.RunAsync("Correct a.txt", NullAgentObserver.Instance, CancellationToken.None);

            var note = llm.Requests.Last().Messages.Last(m => m.Role == Roles.Tool).Content;
            Assert.Contains("to and fro between the same versions", note);
            Assert.Equal(!passed, note.EndsWith("\nThe last error, from flow_check: [A] " + Error));
        }

        sealed class FlowCheckTool : ITool
        {
            readonly Queue<string?> _outputs;

            public FlowCheckTool(params string?[] outputs) => _outputs = new Queue<string?>(outputs.Where(o => o is not null));

            public string Name => "flow_check";

            public string Description => "Checks the flows.";

            public JsonObject Parameters { get; } = Schema.Object(("again", Schema.Boolean("Once more."), false));

            public bool IsReadOnly => true;

            public string Summarize(ToolArgs args) => "flow_check";

            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken) => Task.FromResult(ToolResult.Ok(_outputs.Dequeue()!));
        }

        sealed class PartsTool : ITool
        {
            public string Name => "find_part";

            public string Description => "Finds a part.";

            public JsonObject Parameters { get; } = Schema.Object(("line", Schema.String("The line."), false));

            public bool IsReadOnly => true;

            public string Summarize(ToolArgs args) => "find_part";

            public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
            {
                var permission = await context.Permissions.RequestAsync(new PermissionRequest("parts", "parts", "Find a part", null), cancellationToken);
                if (!permission.Allowed) return ToolResult.Error(permission.Reason!);
                return args.GetString("line") is { } line ? ToolResult.Ok("Found on line " + line) : ToolResult.Error("There are several lines, name one: A, B.");
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)] // the user or a rule said no: that is not for the model to work around
        public async Task A_failed_look_up_is_corrected_instead_of_asking_the_user(bool allowed)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            if (allowed) config.Permissions.Add(new PermissionRule("parts", "parts", PermissionEffect.Allow));
            else config.Permissions.Add(new PermissionRule("parts", "**", PermissionEffect.Deny));
            var llm = new ScriptedLlm().ThenCall("find_part", new { }).ThenAnswer("Which line do you mean, A or B?");
            if (allowed) llm.ThenCall("find_part", new { line = "A" }).ThenCall("find_part", new { }).ThenAnswer("It is on line A.");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new PartsTool()), context, new SystemPromptBuilder(repo.Root, config, ProjectScanner.BuildContext(repo.Root, context.Walker)));
            var result = await agent.RunAsync("Where is the part?", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(allowed ? "It is on line A." : "Which line do you mean, A or B?", result.FinalText);
            Assert.Equal(allowed ? 5 : 2, llm.Requests.Count); // the second failure comes after the tool worked: nothing is said
            Assert.Equal(allowed ? 1 : 0, agent.Context.Stats[AgentStats.NudgeCallFailed]);
            if (allowed) Assert.StartsWith("[note] Your last call of find_part failed", llm.Requests[2].Messages.Last().Content);
        }

        [Theory]
        [InlineData("장치를 선택해 주세요: LOADER, MAIN, UNLOADER 중 하나를 입력해 주세요.", true)]
        [InlineData("어느 장치인지 알려 주세요.", true)]
        [InlineData("Which line do you mean?", true)]
        [InlineData("There are two lines. Please specify one.", true)]
        [InlineData("gone.txt does not exist. Let me know if you need anything else.", false)]
        [InlineData("블록은 REQUEST_PORT_STATE_BLOCK이고 주소는 D1021입니다.", false)]
        public void Asking_the_user_back_is_recognised(string answer, bool asks) => Assert.Equal(asks, CodingAgent.AsksBack(answer));

        [Fact]
        public async Task An_answer_from_a_list_of_files_alone_is_not_taken()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var llm = new ScriptedLlm().ThenAnswer("The limit is in GOLD_LIMIT.").ThenCall("read", new { path = "Shelf.cs" }).ThenAnswer("There is no limit.");
            var agent = CreateAgent(repo, llm);
            agent.Locate = (_, _) => Task.FromResult<string?>(CodingAgent.FilesFound + ", by what uses what:\n- Shelf.cs: class Shelf (Fits, Left)");
            var result = await agent.RunAsync("How many things may lie on it?", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("There is no limit.", result.FinalText);
            Assert.Equal(1, agent.Context.Stats[AgentStats.NudgeUnseen]);
            Assert.Contains("an answer made from names is a guess", llm.Requests[1].Messages.Last().Content);
        }

        [Theory]
        [InlineData("밴은 몇 km를 달리면 정비 대상이 되나요?", "MaintenancePlan의 GetInterval이 정하고, 10,000 km입니다.", true)]
        [InlineData("What does StringBuilder do?", "StringBuilder builds a string piece by piece.", false)] // not of this repository
        [InlineData("밴은 몇 km를 달리면 정비 대상이 되나요?", "MaintenancePlan을 볼까요?", false)] // it asks
        [InlineData("안녕하세요", "안녕하세요. 무엇을 도와드릴까요", false)]
        public async Task An_answer_that_names_a_class_nobody_opened_is_not_taken(string request, string answer, bool guess)
        {
            using var repo = new TempRepo();
            repo.Write("src/MaintenancePlan.cs", "class MaintenancePlan { int Interval() => 15000; }\n");
            var llm = new ScriptedLlm().ThenAnswer(answer);
            if (guess) llm.ThenCall("read", new { path = "src/MaintenancePlan.cs" }).ThenAnswer("15,000 km.");
            var agent = CreateAgent(repo, llm);

            Assert.Equal(guess ? "15,000 km." : answer, (await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None)).FinalText);
            Assert.Equal(guess ? 1 : 0, agent.Context.Stats[AgentStats.NudgeUnseen]);
        }

        [Fact]
        public async Task An_answer_after_a_summary_counts_as_one_that_has_seen_the_code()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var llm = new ScriptedLlm().ThenAnswer("Two.");
            var agent = CreateAgent(repo, llm);
            agent.Locate = (_, _) => Task.FromResult<string?>(CodingAgent.FilesFound + ", by what uses what:\n- Shelf.cs: class Shelf (Fits, Left)");
            agent.Session.History.Add(ChatMessage.User("Shelf.cs was read: it has two methods.", MessageKind.Summary));

            Assert.Equal("Two.", (await agent.RunAsync("How many methods does it have?", NullAgentObserver.Instance, CancellationToken.None)).FinalText);
            Assert.Equal(0, agent.Context.Stats[AgentStats.NudgeUnseen]);
        }

        [Theory]
        [InlineData("qwen3-8b", true)]
        [InlineData("some-large-model", false)]
        public async Task After_two_failed_edits_a_small_model_sends_the_whole_method(string model, bool forced)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Llm.ContextWindow = 65536;
            config.Agent.SelfReview = false;
            config.Agent.EditVotes = 1;
            config.Agent.MaxSteps = 4;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            ThenEdit(llm, "Shelf.cs", "if (a == b) { return true; }", "if (b == a) { return true; }");
            ThenEdit(llm, "Shelf.cs", "if (a == b) return true;", "if (b == a) return true;");
            llm.ThenCall("read", new { path = "Shelf.cs", limit = 6 }).ThenAnswer("I changed Shelf.cs.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Fix the bug in Shelf.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(forced ? "replace_symbol" : null, llm.Requests[3].RequiredToolName);
            Assert.Contains("failed 2 times", llm.Requests[3].Messages.Last(m => m.Role == Roles.Tool).Content);
            Assert.Contains("No edit was made for this request", llm.Requests[4].Messages.Last().Content);
        }

        [Theory]
        [InlineData("qwen3-8b", "edit")]
        [InlineData("some-large-model", null)]
        public async Task After_two_broken_rewrites_a_small_model_adds_with_an_edit(string model, string? tool)
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", "class Shelf\n{\n    int a;\n}\n");
            var config = new NexaConfig();
            config.Llm.Model = model;
            config.Llm.ContextWindow = 65536;
            config.Agent.SelfReview = false;
            config.Agent.EditVotes = 1;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" })
                .ThenCall("write", new { path = "Shelf.cs", content = "class Shelf\n{\n    int a;\n    int B( { return 1; }\n}\n" })
                .ThenCall("write", new { path = "Shelf.cs", content = "class Shelf\n{\n    int a;\n    int B() { return 1; \n}\n" })
                .ThenAnswer("It does not work.");
            for (int i = 0; i < 4; i++) llm.ThenAnswer("It does not work.");
            await CreateAgent(repo, llm, config).RunAsync("Add B to Shelf.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Null(llm.Requests[2].RequiredToolName);
            Assert.Equal(tool, llm.Requests[3].RequiredToolName);
        }

        [Fact]
        public async Task The_last_note_names_the_files_that_were_really_changed()
        {
            using var repo = new TempRepo();
            repo.Write("Shelf.cs", Shelf);
            repo.Write("Other.cs", "class Other { }\n");
            var config = new NexaConfig();
            config.Agent.MaxSteps = 3;
            var llm = new ScriptedLlm().ThenCall("read", new { path = "Shelf.cs" });
            ThenEdit(llm, "Shelf.cs", "return a == b;", "return b == a;");
            ThenEdit(llm, "Other.cs", "class Nothing", "class Some").ThenAnswer("Both changed.");
            var agent = CreateAgent(repo, llm, config);
            await agent.RunAsync("Fix the bug in Shelf.", NullAgentObserver.Instance, CancellationToken.None);

            var note = llm.Requests.Last().Messages.Last().Content;
            Assert.Contains("Edited for this request: Shelf.cs; no other edit was made, and nothing was built or tested after the last one.", note);
        }

        [Fact]
        public async Task Plan_mode_offers_only_read_only_tools()
        {
            using var repo = new TempRepo();
            var llm = new ScriptedLlm()
                .ThenCall("edit", new { path = "a.txt", old_string = "", new_string = "x" })
                .ThenAnswer("plan");
            var agent = CreateAgent(repo, llm);
            agent.Session.Mode = AgentMode.Plan;

            await agent.RunAsync("plan it", NullAgentObserver.Instance, CancellationToken.None);

            Assert.DoesNotContain(llm.Requests[0].Tools, t => t.Name is "edit" or "write" or "replace_symbol");
            Assert.Contains("# Mode: PLAN", llm.Requests[0].Messages[0].Content);
            Assert.False(File.Exists(repo.Path_("a.txt")));
            Assert.Contains("disabled in plan mode", agent.Session.History.Single(m => m.Role == Roles.Tool).Content);
        }

        [Fact]
        public async Task Cancellation_leaves_every_tool_call_answered()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "x");
            using var cts = new CancellationTokenSource();
            var llm = new ScriptedLlm().Then(new ChatResponse
            {
                ToolCalls = new ToolCall[] { new ToolCall("1", "read", "{\"path\":\"a.txt\"}"), new ToolCall("2", "read", "{\"path\":\"a.txt\"}") },
            });
            var agent = CreateAgent(repo, llm);
            var observer = new CancelOnFirstResult(cts);

            var result = await agent.RunAsync("go", observer, cts.Token);

            Assert.Equal(AgentStopReason.Cancelled, result.Reason);
            var tools = agent.Session.History.Where(m => m.Role == Roles.Tool).ToList();
            Assert.Equal(2, tools.Count);
            Assert.Contains("cancelled", tools[1].Content);
        }

        sealed class CancelOnFirstResult : NullAgentObserver
        {
            readonly CancellationTokenSource _cts;

            public CancelOnFirstResult(CancellationTokenSource cts) => _cts = cts;

            public override void OnToolResult(ToolCall call, ToolResult result) => _cts.Cancel();
        }

        [Fact]
        public async Task Context_overflow_error_prunes_and_retries()
        {
            using var repo = new TempRepo();
            repo.Write("big.txt", string.Join("\n", Enumerable.Range(1, 300).Select(i => new string('x', 30) + i)));
            var config = new NexaConfig();
            config.Llm.ContextWindow = 1_000_000; // the estimate never triggers pruning; the server error does
            var llm = new OverflowOnceLlm();
            var agent = CreateAgent(repo, llm, config);
            agent.Session.History.Add(ChatMessage.User("earlier"));
            agent.Session.History.Add(ChatMessage.Assistant("", new ToolCall[] { new ToolCall("x", "read", "{}") }));
            agent.Session.History.Add(ChatMessage.Tool("x", "read", new string('y', 50_000)));
            agent.Session.History.Add(ChatMessage.Assistant("ok"));

            var result = await agent.RunAsync("next", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.Equal(2, llm.Calls);
        }

        sealed class OverflowOnceLlm : ILlmClient
        {
            public int Calls;

            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                if (Calls++ == 0) throw new LlmException("context size exceeded", 400);
                Assert.DoesNotContain(request.Messages, m => m.Content?.Length > 40_000);
                return Task.FromResult(new ChatResponse { Content = "fine" });
            }
        }

        [Fact]
        public void Pruner_replaces_old_tool_output_and_keeps_recent_messages()
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 10_000;
            config.Llm.MaxOutputTokens = 1_000;
            var session = new AgentSession();
            session.History.Add(ChatMessage.User("task"));
            for (int i = 0; i < 6; i++)
            {
                session.History.Add(ChatMessage.Assistant("", new ToolCall[] { new ToolCall($"c{i}", "read", "{}") }));
                session.History.Add(ChatMessage.Tool($"c{i}", "read", new string('a', 8_000)));
            }

            int freed = ContextPruner.MaybePrune(session, config, fixedTokens: 500, NullAgentObserver.Instance);

            Assert.True(freed > 0);
            Assert.Equal(ContextPruner.PrunedMarker, session.History[2].Content);
            Assert.Equal(8_000, session.History[session.History.Count - 1].Content!.Length);
            Assert.Equal(13, session.History.Count);
        }

        [Fact]
        public void Eval_checks_report_failures()
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "class A { }");
            var checks = JsonNode.Parse(@"[
  { ""type"": ""fileContains"", ""path"": ""a.cs"", ""value"": ""class A"" },
  { ""type"": ""fileContains"", ""path"": ""a.cs"", ""value"": ""class B"" },
  { ""type"": ""csharpValid"", ""path"": ""a.cs"" },
  { ""type"": ""responseContains"", ""value"": ""done"" }
]")!.AsArray();

            var failures = EvalGrader.Check(checks, repo.Root, "All done.");

            Assert.Equal(new[] { "a.cs does not contain \"class B\"" }, failures);
        }

        [Fact]
        public void System_prompt_says_to_run_the_program_and_names_the_build_tools()
        {
            using var repo = new TempRepo();
            var builder = new SystemPromptBuilder(repo.Root, new NexaConfig(), "", Task.FromResult("Build tools: MSBuild (Visual Studio 2019). There is no .NET SDK."));

            var prompt = builder.Build(AgentMode.Build, Array.Empty<ToolDefinition>());

            Assert.Contains("run it with run_command and report what it printed", prompt);
            Assert.Contains("OS: ", prompt);
            Assert.Contains("Build tools: MSBuild (Visual Studio 2019). There is no .NET SDK.\n", prompt);
        }

        [Fact]
        public void New_program_guide_gives_a_classic_project_for_the_installed_framework()
        {
            var guide = SystemPromptBuilder.NewProgramGuide("2019", "v4.8.1");

            Assert.Contains("<TargetFrameworkVersion>v4.8.1</TargetFrameworkVersion>", guide);
            Assert.Contains("<OutputPath>bin\\</OutputPath>", guide);
            Assert.Contains("<Import Project=\"$(MSBuildToolsPath)\\Microsoft.CSharp.targets\" />", guide);
            Assert.Contains("run bin\\App.exe with run_command", guide);
            Assert.Contains("C# 9 at most", guide);
            Assert.DoesNotContain("C# 9", SystemPromptBuilder.NewProgramGuide(null, "v4.8"));
        }

        [Fact]
        public async Task Toolchain_description_names_a_custom_build_command()
        {
            var text = await SystemPromptBuilder.DescribeToolchainAsync(new BuildOptions { BuildCommand = "build.cmd {configuration}" }, CancellationToken.None);

            Assert.Equal("Build: the build tool runs \"build.cmd {configuration}\" (build.buildCommand in nexacoder.json).", text);
        }
    }
}
