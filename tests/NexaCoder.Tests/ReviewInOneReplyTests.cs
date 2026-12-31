using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The check of the changes before a request ends, in a conversation that has no room for it.</summary>
    public class ReviewInOneReplyTests
    {
        const string Request = "Write the ten names into names.txt, one on each line.";

        sealed class Notices : NullAgentObserver
        {
            public List<string> Texts { get; } = new();
            public override void OnNotice(string message) => Texts.Add(message);
        }

        /// <summary>Gives the answers of <see cref="ScriptedLlm"/>, and at one request something else happens.</summary>
        sealed class At : ILlmClient
        {
            readonly ILlmClient _llm;
            readonly int _request;
            readonly Action _happens;
            int _count;
            public At(ILlmClient llm, int request, Action happens) => (_llm, _request, _happens) = (llm, request, happens);

            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken)
            {
                if (++_count == _request) _happens();
                cancellationToken.ThrowIfCancellationRequested();
                return _llm.CompleteAsync(request, observer, cancellationToken);
            }
        }

        /// <summary>The model reads two long files, writes twelve lines and answers; then come <paramref name="more"/>. The check is the fifth request.</summary>
        static async Task<(ScriptedLlm Llm, Notices Seen, ToolContext Context, AgentRunResult Result)> RunAsync(TempRepo repo, int window, Func<ScriptedLlm, ScriptedLlm> more, Action? atCheck = null, CancellationToken token = default)
        {
            foreach (var file in new[] { "long.txt", "longer.txt" }) repo.Write(file, string.Join("\n", Enumerable.Range(0, 330).Select(i => $"{i}: a line that takes some room")) + "\n");
            var config = new NexaConfig();
            config.Build.Verify = "off";
            config.Llm.ContextWindow = window;
            config.Llm.MaxOutputTokens = 500;
            var llm = more(new ScriptedLlm()
                .ThenCall("read", new { path = "long.txt" })
                .ThenCall("read", new { path = "longer.txt" })
                .ThenCall("write", new { path = "names.txt", content = string.Join("\n", Enumerable.Range(1, 12).Select(i => "name " + i)) + "\n" })
                .ThenAnswer("I wrote the names."));
            var context = repo.Context(true, null, config);
            var agent = new CodingAgent(atCheck is null ? llm : new At(llm, 5, atCheck), StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""), new AgentSession());
            var seen = new Notices();
            return (llm, seen, context, await agent.RunAsync(Request, seen, token));
        }

        static (int Apart, int Wrong, int Asked) Counted(ToolContext context) =>
            (context.Stats[AgentStats.ReviewApart], context.Stats[AgentStats.ReviewApartWrong], context.Stats[AgentStats.ReviewAsked]);

        [Theory]
        [InlineData("OK")]
        [InlineData("**OK**\nAll twelve lines are there.")]
        [InlineData("I cannot tell.")]
        [InlineData("WRONG")] // and not what
        public async Task The_answer_stands_when_nothing_is_said_to_be_wrong(string reply)
        {
            using var repo = new TempRepo();
            var (llm, seen, context, result) = await RunAsync(repo, 9000, m => m.ThenAnswer(reply));

            Assert.Equal((AgentStopReason.Completed, "I wrote the names.", 5), (result.Reason, result.FinalText, llm.Requests.Count));
            var check = llm.Requests[4];
            Assert.Empty(check.Tools);
            var given = Assert.Single(check.Messages).Content!;
            Assert.Contains("The request:\n" + Request + "\n\nThe change:\n", given);
            Assert.Contains("+name 12", given);
            Assert.DoesNotContain("a line that takes some room", given);
            Assert.Equal((1, 0, 0), Counted(context));
            Assert.Contains(seen.Texts, t => t.StartsWith("Checking the changes against the request in one reply of its own"));
        }

        [Fact]
        public async Task What_is_said_to_be_wrong_goes_back_into_the_conversation_once()
        {
            using var repo = new TempRepo();
            var (llm, _, context, result) = await RunAsync(repo, 9000, m => m
                .ThenAnswer("**WRONG**\nnames.txt:11: twelve names, the request asks for ten.")
                .ThenCall("write", new { path = "names.txt", content = "ten names\n" })
                .ThenAnswer("There were two too many; now it is ten."));

            Assert.Equal((AgentStopReason.Completed, "There were two too many; now it is ten."), (result.Reason, result.FinalText));
            var told = llm.Requests[5].Messages.Last(m => m.Role == Roles.User).Content!;
            Assert.StartsWith("[review] Before you finish: a check of your changes", told);
            Assert.Contains("says this is wrong:\n\nnames.txt:11: twelve names, the request asks for ten.\n\nIf that is so, fix it now", told);
            Assert.Equal("ten names\n", repo.Read("names.txt"));
            Assert.Equal((1, 1, 1), Counted(context));
        }

        [Fact]
        public async Task A_reply_that_was_cut_off_says_nothing()
        {
            using var repo = new TempRepo();
            var (llm, _, context, result) = await RunAsync(repo, 9000, m => m.Then(new ChatResponse { Content = "WRONG or not? Let me count the names", FinishReason = "length" }));
            Assert.Equal(("I wrote the names.", 5), (result.FinalText, llm.Requests.Count));
            Assert.Equal((1, 0, 0), Counted(context));
        }

        /// <summary>The changes are made and the answer is there: no reason to fail.</summary>
        [Fact]
        public async Task The_answer_stands_when_the_server_gives_no_reply()
        {
            using var repo = new TempRepo();
            var (_, seen, _, result) = await RunAsync(repo, 9000, m => m, () => throw new LlmException("Nothing came."));
            Assert.Equal((AgentStopReason.Completed, "I wrote the names."), (result.Reason, result.FinalText));
            Assert.Contains("The check came to no result: Nothing came.", seen.Texts);
        }

        /// <summary>The time was up during a check like this one, and the program died of it.</summary>
        [Fact]
        public async Task Stopping_during_the_check_ends_the_request_with_its_answer()
        {
            using var repo = new TempRepo();
            using var stop = new CancellationTokenSource();
            var (_, _, _, result) = await RunAsync(repo, 9000, m => m, stop.Cancel, stop.Token);
            Assert.Equal((AgentStopReason.Cancelled, "I wrote the names."), (result.Reason, result.FinalText));
        }

        /// <summary>There the model still sees what it read, and mostly confirms in one reply.</summary>
        [Fact]
        public async Task With_room_the_conversation_does_it()
        {
            using var repo = new TempRepo();
            var (llm, _, context, result) = await RunAsync(repo, 32000, m => m.ThenAnswer("OK"));
            Assert.Equal("I wrote the names.", result.FinalText);
            Assert.Contains("[review] Before you finish, check your changes against the request.", llm.Requests[4].Messages.Last().Content);
            Assert.Equal((0, 0, 1), Counted(context));
        }
    }
}
