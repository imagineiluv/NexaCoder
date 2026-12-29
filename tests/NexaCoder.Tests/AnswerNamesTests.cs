using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    public class AnswerNamesTests
    {
        const string Request = "Server의 이벤트 처리에서 동시성 문제가 될 곳을 찾아 줘";

        static TempRepo Line()
        {
            var repo = new TempRepo();
            repo.Write("Server.cs", @"public class Server
{
    readonly Queue<Item> _items = new Queue<Item>();
    public Server(Bus bus) { bus.Arrived += OnArrived; }
    void OnArrived(Item item) { SendItem(item); }
    public void SendItem(Item item) { lock (_items) Write(item); }
    void Write(Item item) { }

    bool QueueSendItem(Item item)
    {
        _items.Enqueue(item);
        return true;
    }

    // ReadLastItem is called by name.
    void ReadLastItem() { }

    [OnEvent]
    void MarkedItem() { }

    public void PublicItem() { }
}
");
            return repo;
        }

        static Task<string?> Look(TempRepo repo, string answer, string request = Request)
        {
            var context = repo.Context();
            return new AnswerNames(context, new SymbolIndex()).LookAsync(request, answer, CancellationToken.None);
        }

        /// <summary>A model wrote "PLC V_Common" for PLCV_Common all through its answer: searched for, that is found nowhere.</summary>
        [Fact]
        public async Task Gives_back_the_names_the_model_broke_up()
        {
            using var repo = Line();
            repo.Write("PLCV_Common.cs", "public class PLCV_Common { public void Run() { } }\n");
            Assert.Equal("NexaCoder looked up the names in the answer:\n- In the code, written without the space: PLCV_Common.", await Look(repo, "- `PLC V_Common`은 공통 기능입니다. `PLC V_Common`이 `git status`를 부릅니다."));
            var both = await Look(repo, "`PLC V_Common`과 `Server.QueueSendItem`");
            Assert.Contains("without the space: PLCV_Common.\n- Nothing calls Server.QueueSendItem", both);
            Assert.Null(await Look(repo, "`Server Send`는 `new Server`로 만듭니다."));
        }

        [Fact]
        public async Task Says_what_is_nowhere_in_the_code_and_what_nothing_calls()
        {
            using var repo = Line();
            var told = await Look(repo, "- `Server.cs:9`의 `QueueItem`은 락 없이 `Enqueue`합니다.\n- `Server.SendItem()`은 락 안에서 씁니다.");
            Assert.Equal("NexaCoder looked up the names in the answer:\n" +
                "- QueueItem is nowhere in the code; most like it is QueueSendItem (Server.cs:9).\n" +
                "- Nothing calls Server.QueueSendItem (Server.cs:9): what the answer says about it may never happen.", told);
            Assert.Contains("Nothing calls Server.QueueSendItem", await Look(repo, "`Server.QueueSendItem(item)`에 락이 없습니다."));
            Assert.Contains("SendItms is nowhere in the code; most like it is SendItem (Server.cs:6)", await Look(repo, "See `SendItms` for it."));
        }

        [Theory]
        [InlineData("`OnArrived`가 `SendItem`을 부릅니다.")] // connected to an event, and called
        [InlineData("`ReadLastItem`, `MarkedItem`과 `PublicItem`이 있습니다.")] // a comment, an attribute, callers elsewhere
        [InlineData("`QueueNextItem`을 새로 두어 락으로 보호합니다.")] // a proposal
        [InlineData("`ConcurrentQueue`와 `BeginInvoke`를 봅니다.")] // not of this code, and like nothing in it
        [InlineData("QueueItem without quotes is a word.")]
        public async Task Says_nothing_of_names_that_are_right_or_not_known(string answer)
        {
            using var repo = Line();
            Assert.Null(await Look(repo, answer));
        }

        [Fact]
        public async Task The_user_reads_it_below_the_answer_and_the_model_with_the_next_request()
        {
            using var repo = Line();
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm().ThenAnswer("`QueueItem`에 락이 없습니다.").ThenAnswer("네.").ThenAnswer("`QueueItem`을 고쳤습니다.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")) { LookAtAnswer = new AnswerNames(context, new SymbolIndex()).LookAsync };
            var notices = new Notices();

            var result = await agent.RunAsync(Request, notices, CancellationToken.None);
            Assert.Equal("`QueueItem`에 락이 없습니다.", result.FinalText);
            Assert.Single(llm.Requests);
            Assert.Contains(notices.All, n => n.Contains("QueueItem is nowhere in the code"));
            Assert.Equal(1, context.Stats[AgentStats.AnswerNames]);

            await agent.RunAsync("그래?", notices, CancellationToken.None);
            Assert.Contains(llm.Requests.Last().Messages, m => m.Content?.StartsWith("[note] About your last answer. NexaCoder looked up", System.StringComparison.Ordinal) == true);
            Assert.Equal(1, context.Stats[AgentStats.AnswerNames]);
        }

        sealed class Notices : NullAgentObserver
        {
            public System.Collections.Generic.List<string> All { get; } = new();

            public override void OnNotice(string message) => All.Add(message);
        }
    }
}
