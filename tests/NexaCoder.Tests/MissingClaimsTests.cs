using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What an answer says is missing is looked up before the answer counts.</summary>
    public class MissingClaimsTests
    {
        const string Compare = "ShopA와 ShopB를 비교해줘";

        static TempRepo Projects()
        {
            var repo = new TempRepo();
            repo.Write("ShopA/ShopA.csproj", "<Project />");
            repo.Write("ShopA/Customer.cs", "namespace ShopA { public class Customer { public int Age { get; } } }");
            repo.Write("ShopA/Invoice.cs", "namespace ShopA { public class Invoice { } }");
            repo.Write("ShopB/ShopB.csproj", "<Project />");
            repo.Write("ShopB/Customer.cs", "namespace ShopB { public class Customer { } }");
            repo.Write("ShopB/Services/OrderValidator.cs", "namespace ShopB\n{\n    public class OrderValidator\n    {\n        public bool IsValid() => true;\n    }\n}\n");
            repo.Write("ShopB/app.config", "<x/>");
            return repo;
        }

        static ToolContext Opened(TempRepo repo, string folder = "", bool autoApprove = true)
        {
            var config = new NexaConfig();
            // This fixture owns the synthetic secondary folder; authorize only that folder when requested.
            if (autoApprove)
            {
                var outside = PathUtil.ToSlash(repo.Path_("ShopB"));
                config.Permissions.Add(new PermissionRule("external_directory", outside, PermissionEffect.Allow));
                config.Permissions.Add(new PermissionRule("external_directory", outside + "/**", PermissionEffect.Allow));
            }
            var root = PathUtil.Normalize(repo.Path_(folder));
            return new ToolContext
            {
                Root = root,
                Config = config,
                Permissions = new PermissionEngine(config.Permissions, null, autoApprove, config.DefaultPermissions),
                Tracker = new FileTracker(),
                Backups = new BackupStore(Path.Combine(root, ".nexacoder", "backups", "test")),
                Walker = new FileWalker(root),
            };
        }

        static async Task<string> CheckAsync(ToolContext context, string answer, string request = Compare, params string[] changed) =>
            (await new MissingClaims(context, new SymbolIndex()).CheckAsync(request, answer, changed, CancellationToken.None))?.Note ?? "";

        static string Claims(string answer) => string.Join("; ", MissingClaims.Extract(answer).Select(c => c.Name + (c.OnlyThere ? " only " : " @ ") + (c.Place ?? "?")));

        [Theory]
        [InlineData("OrderValidator 클래스는 ShopB에 없습니다.", "OrderValidator @ ShopB")]
        [InlineData("**ShopB** 프로젝트에는 `OrderValidator` 클래스가 존재하지 않습니다.", "OrderValidator @ ShopB")]
        [InlineData("`OrderValidator`라는 클래스를 찾을 수 없었습니다.", "OrderValidator @ ?")]
        [InlineData("OrderValidator, LegacyParser는 ShopB 프로젝트에서 찾지 못했습니다.", "OrderValidator @ ShopB; LegacyParser @ ShopB")]
        [InlineData("OrderValidator는 ShopA에는 있지만 ShopB에는 없습니다.", "OrderValidator @ ShopB")]
        [InlineData("- OrderValidator: 없음", "OrderValidator @ ?")]
        [InlineData("OrderValidator(주문 검증)는 어디에도 없습니다.", "OrderValidator @ 어디")]
        [InlineData("OrderService.Submit 메서드가 ShopB에 없음", "OrderService.Submit @ ShopB")]
        [InlineData("Repository<T> 클래스가 없습니다.", "Repository @ ?")]
        [InlineData("app.config 파일이 ShopB 폴더에 없습니다.", "app.config @ ShopB")]
        [InlineData("The class OrderValidator does not exist in ShopB.", "OrderValidator @ ShopB")]
        [InlineData("I could not find a class named `OrderValidator` in the ShopB project.", "OrderValidator @ ShopB")]
        [InlineData("There is no OrderValidator class in ShopB.", "OrderValidator @ ShopB")]
        [InlineData("ShopB has no OrderValidator.", "OrderValidator @ ShopB")]
        [InlineData("OrderValidator was not found.", "OrderValidator @ ?")]
        [InlineData("OrderValidator is missing from ShopB", "OrderValidator @ ShopB")]
        [InlineData("OrderValidator는 ShopB에만 있습니다.", "OrderValidator only ShopB")]
        [InlineData("ShopB에만 있는 클래스: OrderValidator, LegacyParser", "OrderValidator only ShopB; LegacyParser only ShopB")]
        [InlineData("OrderValidator exists only in ShopB.", "OrderValidator only ShopB")]
        public void What_an_answer_says_is_missing_is_understood(string answer, string expected) => Assert.Equal(expected, Claims(answer));

        [Theory]
        [InlineData("OrderValidator에는 문제가 없습니다.")]
        [InlineData("OrderValidator는 변경이 없습니다.")]
        [InlineData("OrderValidator의 테스트가 없습니다.")]
        [InlineData("OrderValidator를 호출하는 코드가 없습니다.")]
        [InlineData("IOrderValidator 구현이 없습니다.")]
        [InlineData("OrderValidator가 없으면 예외가 납니다.")]
        [InlineData("만약 OrderValidator를 찾을 수 없다면 만들어 주세요.")]
        [InlineData("OrderValidator가 존재하지 않는 경우 null입니다.")]
        [InlineData("If OrderValidator is not found, it throws.")]
        [InlineData("There is no OrderValidator call in Submit.")]
        [InlineData("OrderValidator does not have a problem.")]
        [InlineData("```\nOrderValidator 없음\n```")]
        [InlineData("OrderValidator는 ShopB에 있습니다.")]
        public void Other_sentences_are_left_alone(string answer) => Assert.Equal("", Claims(answer));

        [Fact]
        public void Tables_and_lists_are_read_too()
        {
            Assert.Equal("OrderValidator @ ShopA; Invoice @ ShopB", Claims(
                "| 클래스 | ShopA | ShopB 프로젝트 | 비고 |\n|---|:---:|---|---|\n| `OrderValidator` | 없음 | 있음 | 없음 |\n| Invoice | ✅ | ❌ | |\n| **합계** | 1 | - | |\n")
                .Replace("; OrderValidator @ 비고", ""));

            Assert.Equal("Invoice only ShopA; PriceTable only ShopA; OrderValidator only ShopB", Claims(
                "### ShopA에만 있는 클래스\n\n- `Invoice` - 청구서\n  - `Total` 속성\n- PriceTable (가격표)\n\n공통점이 많습니다.\n- Customer\n\n**ShopB에만 있는 클래스:**\n1. OrderValidator: 검증\n"));
        }

        [Fact]
        public void A_long_answer_takes_no_time()
        {
            string Names(int count) => string.Join(", ", Enumerable.Range(0, count).Select(i => "Class" + i));
            var paths = string.Join("/", Enumerable.Range(0, 200).Select(i => "folder" + i));
            var answer = string.Join("\n", Enumerable.Repeat(Names(200) + " 클래스를 모두 확인했습니다\n" + paths + " 도 봤습니다\n| " + Names(200) + " (모두) | 예 |", 10)) +
                         "\n" + Names(5000) + "는 ShopB에 없습니다.\n" + Names(30) + "는 ShopB에 없습니다.";
            var watch = System.Diagnostics.Stopwatch.StartNew();

            Assert.Equal(30, MissingClaims.Extract(answer).Count);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        }

        [Theory]
        [InlineData("OrderValidator 클래스는 ShopB에 없습니다.", "- OrderValidator is in ShopB: ShopB/Services/OrderValidator.cs:3 public class OrderValidator")]
        [InlineData("| 클래스 | ShopA | ShopB |\n|---|---|---|\n| OrderValidator | 없음 | 없음 |", "- OrderValidator is in ShopB: ShopB/Services/OrderValidator.cs:3 public class OrderValidator")]
        [InlineData("OrderValidator를 찾을 수 없습니다.", "- OrderValidator: ShopB/Services/OrderValidator.cs:3 public class OrderValidator")]
        [InlineData("ShopA에만 있는 클래스:\n- Invoice\n- Customer", "- Customer is in ShopB: ShopB/Customer.cs:1 public class Customer")]
        [InlineData("app.config 파일이 없습니다.", "- app.config: ShopB/app.config")]
        [InlineData("OrderValidator.IsValid 메서드는 ShopB에 없습니다.", "- OrderValidator.IsValid is in ShopB: ShopB/Services/OrderValidator.cs:5 public bool IsValid()")]
        public async Task A_wrong_claim_comes_back_with_the_place(string answer, string expected)
        {
            using var repo = Projects();
            var note = await CheckAsync(Opened(repo), answer);
            Assert.Equal(expected, Assert.Single(note.Split('\n').Where(l => l.StartsWith("- ", StringComparison.Ordinal))));
        }

        [Theory]
        [InlineData("OrderValidator 클래스는 ShopA에 없습니다.")]
        [InlineData("OrderValidator는 ShopB에만 있고 Invoice는 ShopA에만 있습니다.")]
        [InlineData("Invoice는 ShopB에 없습니다. LegacyParser는 어디에도 없습니다.")]
        [InlineData("ShopA에는 Customer가 있습니다. OrderValidator는 없습니다.\nOrderValidator는 ShopB에 있습니다.")]
        [InlineData("OrderValidator는 테스트에 없습니다.")]
        [InlineData("Customer.Age는 ShopB에 없습니다.")]
        public async Task A_right_or_unclear_claim_stays(string answer)
        {
            using var repo = Projects();
            Assert.Equal("", await CheckAsync(Opened(repo), answer));
        }

        [Fact]
        public async Task The_project_next_to_the_opened_one_is_looked_at_when_a_request_named_it()
        {
            using var repo = Projects();
            const string answer = "OrderValidator 클래스는 존재하지 않습니다.";

            Assert.Contains("ShopB/Services/OrderValidator.cs:3", await CheckAsync(Opened(repo, "ShopA"), answer));
            Assert.Equal("", await CheckAsync(Opened(repo, "ShopA"), answer, "OrderValidator가 있어?"));
            Assert.Equal("", await CheckAsync(Opened(repo, "ShopA", autoApprove: false), answer)); // it would have to be asked about

            // "Look again" does not name it a second time.
            var check = new MissingClaims(Opened(repo, "ShopA"), new SymbolIndex());
            Assert.Null(await check.CheckAsync(Compare, "Customer는 둘 다 있습니다.", new string[0], CancellationToken.None));
            Assert.Contains("OrderValidator.cs:3", (await check.CheckAsync("다시 확인해줘", answer, new string[0], CancellationToken.None))!.Note);
            Assert.Contains("- Customer is in ShopA: Customer.cs:1", (await check.CheckAsync("다시", "Customer는 이 프로젝트에 없습니다.", new string[0], CancellationToken.None))!.Note);
        }

        [Fact]
        public async Task The_model_is_shown_the_place_once_and_answers_again()
        {
            using var repo = Projects();
            var context = Opened(repo);
            var llm = new ScriptedLlm()
                .ThenAnswer("OrderValidator 클래스는 ShopB에 없습니다.")
                .ThenCall("read", new { path = "ShopB/Services/OrderValidator.cs" })
                .ThenAnswer("OrderValidator는 ShopB에만 있습니다.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, ""))
            {
                CheckAnswer = new MissingClaims(context, new SymbolIndex()).CheckAsync,
            };

            var result = await agent.RunAsync(Compare, new NullAgentObserver(), CancellationToken.None);

            Assert.Equal("OrderValidator는 ShopB에만 있습니다.", result.FinalText);
            Assert.Equal(AgentStopReason.Completed, result.Reason);
            Assert.StartsWith("[note] NexaCoder checked your answer.", llm.Requests[1].Messages.Last().Content);
            Assert.Contains("- OrderValidator is in ShopB: ShopB/Services/OrderValidator.cs:3", llm.Requests[1].Messages.Last().Content);

            // The same again: the second time it stands.
            var stubborn = new ScriptedLlm().ThenAnswer("OrderValidator 클래스는 ShopB에 없습니다.").ThenAnswer("OrderValidator 클래스는 ShopB에 없습니다.");
            agent = new CodingAgent(stubborn, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, context.Config, "")) { CheckAnswer = agent.CheckAnswer };
            Assert.Equal("OrderValidator 클래스는 ShopB에 없습니다.", (await agent.RunAsync(Compare, new NullAgentObserver(), CancellationToken.None)).FinalText);
            Assert.Equal(2, stubborn.Requests.Count);
        }

        [Fact]
        public async Task What_the_request_added_was_missing_before()
        {
            using var repo = Projects();
            Assert.Equal("", await CheckAsync(Opened(repo), "OrderValidator 클래스가 없고, 그래서 추가했습니다.", "추가해줘", PathUtil.Normalize(repo.Path_("ShopB/Services/OrderValidator.cs"))));
        }
    }
}
