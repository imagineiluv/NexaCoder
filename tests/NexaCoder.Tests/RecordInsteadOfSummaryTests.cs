using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
    /// <summary>In a small window what NexaCoder knows takes the place of a summary by the model (agent.compaction).</summary>
    public class RecordInsteadOfSummaryTests
    {
        const string Request = "Write the ten names into names.txt, one on each line.";
        const int Turn = 3;

        static ChatMessage Of(ChatMessage message, int turn = Turn)
        {
            message.Turn = turn;
            return message;
        }

        static ToolCall Call(string id, string name, object args) => new(id, name, JsonSerializer.Serialize(args));

        static ChatMessage Calls(string? words, params ToolCall[] calls) => Of(ChatMessage.Assistant(words ?? "", calls));

        static ChatMessage Result(string id, string name, string text) => Of(ChatMessage.Tool(id, name, text));

        /// <summary>A long read in the middle, so that it is worth it, and the newest step, which stays.</summary>
        static AgentSession Session(params ChatMessage[] before)
        {
            var session = new AgentSession { Turns = Turn, CurrentRequest = Request };
            session.History.AddRange(before);
            session.History.Add(Calls(null, Call("r", "read", new { path = "long.txt" })));
            session.History.Add(Result("r", "read", string.Join("\n", Enumerable.Range(0, 700).Select(i => $"{i}: a line that takes some room"))));
            session.History.Add(Calls(null, Call("n", "read", new { path = "newest.txt" })));
            session.History.Add(Result("n", "read", "the newest result"));
            return session;
        }

        static async Task<(string Text, ScriptedLlm Llm)> CompactAsync(AgentSession session, CompactMode mode = CompactMode.Auto, string? facts = "Files changed: a.txt", bool ofAgent = false)
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 9000;
            config.Llm.MaxOutputTokens = 500;
            var llm = new ScriptedLlm().ThenAnswer("What the model writes about it all.");
            int freed = await Compactor.CompactAsync(session, llm, config, 3000, NullAgentObserver.Instance, mode, CancellationToken.None, ofAgent ? null : (_, _) => Task.FromResult(facts), factsAlone: !ofAgent, neverAsk: ofAgent);
            Assert.True(freed > 0);
            Assert.Equal(MessageKind.Summary, session.History[0].Kind);
            return (session.History[0].Content!, llm);
        }

        [Fact]
        public async Task The_facts_and_what_came_with_the_request_stay_without_asking_the_model()
        {
            var session = Session(
                Of(ChatMessage.User("[note] Say the value in the message.", MessageKind.Note)),
                Of(ChatMessage.User(Request)),
                Calls("I look for the names first.", Call("1", "grep", new { pattern = "name\\d" })),
                Result("1", "grep", "No match.\nTry another pattern."),
                Of(ChatMessage.User("[note] A nudge on the way.", MessageKind.Note)),
                Calls(null, Call("1", "glob", new { pattern = "*.names" }), Call("2", "build", new { })), // the id comes again
                Result("1", "glob", "a.names"),
                Result("2", "build", "Build OK"));
            var (text, llm) = await CompactAsync(session);

            Assert.Empty(llm.Requests);
            Assert.Equal(
                Compactor.SummaryHeader + "\n[note] Say the value in the message.\n\n" + Compactor.RecordHeader + "\nFiles changed: a.txt\n" +
                "Other calls and how their results began:\n- grep {\"pattern\":\"name\\\\d\"}: No match.\n- glob {\"pattern\":\"*.names\"}: a.names\n" +
                "You said last: I look for the names first.\n\n" + Compactor.CurrentRequestHeader + "\n" + Request, text);
            Assert.Equal((3, "the newest result"), (session.History.Count, session.History[2].Content));
            Assert.Equal((Turn, 1), (session.History[0].Turn, session.Summaries));
        }

        [Fact]
        public async Task The_second_time_the_old_record_goes_and_the_rest_stays()
        {
            var first = await CompactAsync(Session(Of(ChatMessage.User("[note] A rule.", MessageKind.Note)), Of(ChatMessage.User(Request))), facts: "old facts");
            var (text, llm) = await CompactAsync(Session(Of(ChatMessage.User(first.Text, MessageKind.Summary))), facts: "new facts");

            Assert.Empty(llm.Requests);
            Assert.Equal(Compactor.SummaryHeader + "\n[note] A rule.\n\n" + Compactor.RecordHeader + "\nnew facts\n\n" + Compactor.CurrentRequestHeader + "\n" + Request, text);
        }

        /// <summary>For a subagent there are no facts: then all its calls are named.</summary>
        [Fact]
        public async Task Without_facts_the_calls_stay()
        {
            var (text, llm) = await CompactAsync(Session(Of(ChatMessage.User(Request))), ofAgent: true);
            Assert.Empty(llm.Requests);
            Assert.Equal(Compactor.SummaryHeader + "\n" + Compactor.RecordHeader + "\nCalls and how their results began:\n- read {\"path\":\"long.txt\"}: 0: a line that takes some room\n\n" + Compactor.CurrentRequestHeader + "\n" + Request, text);
        }

        /// <summary>The summary of what was asked before was written by the model, and nothing else knows it.</summary>
        [Fact]
        public async Task A_summary_of_earlier_requests_stays()
        {
            var earlier = Compactor.SummaryHeader + "\nThe user wants short names.\n\n" + Compactor.FactsHeader + "\nold facts";
            var (text, llm) = await CompactAsync(Session(Of(ChatMessage.User(earlier, MessageKind.Summary), Turn - 1), Of(ChatMessage.User(Request))));

            Assert.Empty(llm.Requests);
            Assert.StartsWith(Compactor.SummaryHeader + "\nThe user wants short names.\n\n" + Compactor.RecordHeader + "\nFiles changed: a.txt", text);
            Assert.DoesNotContain("old facts", text);
        }

        [Theory]
        [InlineData(CompactMode.Auto, true)] // with an earlier request in it
        [InlineData(CompactMode.Manual, false)] // /compact
        public async Task Else_the_model_sums_up(CompactMode mode, bool earlier)
        {
            var session = Session(earlier ? new[] { Of(ChatMessage.User("What is a name?"), Turn - 1), Of(ChatMessage.Assistant("A word."), Turn - 1), Of(ChatMessage.User(Request)) } : new[] { Of(ChatMessage.User(Request)) });
            var (text, llm) = await CompactAsync(session, mode);
            Assert.Single(llm.Requests);
            Assert.StartsWith(Compactor.SummaryHeader + "\nWhat the model writes about it all.", text);
        }

        sealed class SumsUp : ILlmClient
        {
            readonly ILlmClient _llm;
            readonly bool _fails;
            public SumsUp(ILlmClient llm, bool fails) => (_llm, _fails) = (llm, fails);

            public Task<ChatResponse> CompleteAsync(ChatRequest request, IStreamObserver? observer, CancellationToken cancellationToken) =>
                request.Messages[0].Content!.StartsWith("You summarize") ? _fails ? throw new LlmException("Nothing came.") : Task.FromResult(new ChatResponse { Content = "What the model writes about it all." }) : _llm.CompleteAsync(request, observer, cancellationToken);
        }

        /// <summary>The notes that came with a request were taken for turns of their own, and with a note on the way the request itself went.</summary>
        [Fact]
        public void Old_turns_go_but_nothing_of_the_request_in_progress()
        {
            var session = new AgentSession { Turns = Turn, CurrentRequest = Request };
            void Add(int turn, params ChatMessage[] messages) => session.History.AddRange(messages.Select(m => Of(m, turn)));
            Add(Turn - 1, ChatMessage.User("What is a name?"), ChatMessage.Assistant("A word."));
            Add(Turn, ChatMessage.User("[note] A rule.", MessageKind.Note), ChatMessage.User(Request), ChatMessage.Assistant("I look."), ChatMessage.User("[note] A nudge.", MessageKind.Note));
            for (int i = 0; i < 8; i++) Add(Turn, ChatMessage.Assistant(string.Concat(Enumerable.Repeat("and another thing ", 100))));

            var config = new NexaConfig();
            config.Llm.ContextWindow = 9000;
            config.Llm.MaxOutputTokens = 500;
            Assert.True(ContextPruner.DropOldTurns(session, config, 3000, 10, NullAgentObserver.Instance) > 0);
            Assert.Equal(new[] { "[note] A rule.", Request, "I look.", "[note] A nudge." }, session.History.Take(4).Select(m => m.Content));
        }

        /// <summary>Many short words of the model, which are never pruned: only a summary or the record makes room for more.</summary>
        [Theory]
        [InlineData("auto", 9000, true)]
        [InlineData("summary", 9000, false)]
        [InlineData("auto", 30000, false)]
        [InlineData("facts", 30000, true)]
        [InlineData("summary", 30000, true, true)] // the model could not
        [InlineData("drop", 9000, true)] // there is no earlier turn to drop
        public async Task The_agent_goes_on_from_the_record(string compaction, int window, bool recorded, bool fails = false)
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Build.Verify = "off";
            config.Agent.Compaction = compaction;
            config.Agent.SelfReview = false;
            config.Agent.MaxSteps = 200;
            config.Llm.ContextWindow = window;
            config.Llm.MaxOutputTokens = 500;
            var llm = new ScriptedLlm().ThenCall("write", new { path = "names.txt", content = "ten names\n" });
            for (int i = 0; i < window / 220; i++) llm.ThenCall("glob", new { pattern = $"*.{i}" }, $"Thought {i}: " + string.Concat(Enumerable.Repeat("and another thing ", 33)));
            llm.ThenAnswer("Done.");
            var context = repo.Context(true, null, config);
            var session = new AgentSession();
            var result = await new CodingAgent(new SumsUp(llm, fails), StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, ""), session)
                .RunAsync(Request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal("Done.", result.FinalText);
            int records = context.Stats[AgentStats.ContextRecorded], summaries = context.Stats[AgentStats.ContextSummarized];
            Assert.Equal((recorded, !recorded), (records > 0, summaries > 0));
            var text = session.History[0].Content!;
            Assert.Contains("- names.txt (", text);
            Assert.Equal(recorded, text.Contains(Compactor.RecordHeader));
            Assert.Equal(!recorded, text.Contains("What the model writes about it all."));
            Assert.EndsWith(Compactor.CurrentRequestHeader + "\n" + Request, text);
        }
    }
}
