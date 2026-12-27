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
    public class RecipeTests
    {
        [Theory]
        [InlineData("Order.Total 이름을 Sum으로 바꿔줘", "rename")]
        [InlineData("rename Order.Total to Sum", "rename")]
        [InlineData("합계가 잘못 나와요. 고쳐 주세요", "bug")]
        [InlineData("Fix the crash when the order is empty and add a test", "bug")]
        [InlineData("빌드 오류 고쳐줘", "build")]
        [InlineData("CS0103 fix", "build")]
        [InlineData("OrderService 테스트 추가해줘", "tests")]
        [InlineData("write unit tests for Order", "tests")]
        [InlineData("OrderService에 대한 단위 테스트를 tests/Shop.Tests에 추가해 주세요. 제품 코드는 고치지 마세요.", "tests")]
        [InlineData("OrderService를 읽어 주세요. 그리고 테스트를 추가해 주세요.", "tests")]
        [InlineData("새로 추가한 LowStock 메서드의 테스트를 작성해 주세요", "tests")]
        [InlineData("테스트도 추가해 주세요", "tests")]
        [InlineData("테스트 클래스를 만들고 경계값 테스트를 추가해 주세요", "tests")]
        [InlineData("Add a test class and a test for Order", "tests")]
        [InlineData("write integration and unit tests for Order", "tests")]
        [InlineData("Inventory에 LowStock 메서드를 추가하고 테스트도 작성해 주세요", "feature")]
        [InlineData("합계가 100,000원 이상이면 10% 할인해 주세요. 테스트도 추가해 주세요.", "feature")]
        [InlineData("Add a LowStock method and tests", "feature")]
        [InlineData("Implement a cache. Then add tests.", "feature")]
        [InlineData("할인 계산을 새 클래스로 옮기고 테스트도 추가해 주세요", "refactor")]
        [InlineData("OrderService를 리팩터링해줘", "refactor")]
        [InlineData("주문 취소 기능을 추가해줘", "feature")]
        [InlineData("Add cancel to orders", "feature")]
        [InlineData("주문이 없으면 안내를 창에 보여 주세요", "feature")]
        [InlineData("실패하면 다시 해 보는 도우미를 새 파일로 추가해 주세요: Retry 클래스", "feature")]
        [InlineData("파일을 읽는 클래스를 추가해 주세요.\n- 잘못된 줄은 건너뜁니다.", "feature")]
        [InlineData("Add a helper that tries again when the call fails", "feature")]
        [InlineData("Implement an importer. Wrong lines are skipped.", "feature")]
        [InlineData("Total 메서드를 없애고 Order의 속성으로 옮겨 주세요. 부르는 곳도 새 속성을 쓰게 고치고 동작은 그대로 두세요.", "refactor")]
        [InlineData("Total을 부르는 곳에서 null이면 죽는데, 검사를 추가해 주세요", "bug")]
        [InlineData("결제하면 실패하는데 원인을 찾아 고쳐 주세요. 테스트도 추가해 주세요", "bug")]
        [InlineData("합계가 틀립니다. 반올림을 추가해 주세요", "bug")]
        [InlineData("저장이 안 됩니다. 고쳐 주세요", "bug")]
        [InlineData("메서드를 바꾼 뒤로 빌드가 안 됩니다. 나머지 코드를 맞게 고쳐 주세요", "build")]
        [InlineData("Total을 부르는 곳을 보여 주세요", null)]
        [InlineData("왜 합계가 잘못 나오나요? 코드는 고치지 마세요", null)]
        [InlineData("Where is the total computed?", null)]
        [InlineData("안녕", null)]
        [InlineData("장비 상태 화면 UI 디자인 개선해줘", "ui")]
        [InlineData("update the dashboard layout", "ui")]
        [InlineData("Improve the UI", "ui")]
        [InlineData("Redesign the dashboard", "ui")]
        [InlineData("Improve the architecture", "architecture")]
        [InlineData("Explain how to redesign the dashboard", null)]
        [InlineData("fix the dashboard layout crash", "bug")]
        [InlineData("아키텍처 개선해줘", "architecture")]
        [InlineData("refactor the service architecture", "architecture")]
        [InlineData("이 버그는 왜 생기나요?", null)]
        [InlineData("Explain how to refactor the architecture", null)]
        [InlineData("UI 디자인을 어떻게 개선할지 설명해줘", null)]
        public void Knows_the_kind_of_a_request(string request, string? kind) => Assert.Equal(kind, Recipes.KindOf(request));

        [Fact]
        public void The_repository_adds_and_replaces_recipes()
        {
            using var repo = new TempRepo();
            repo.Write("AGENTS.md", "# Shop\n\n## Recipe: 화면 추가 (새 화면, window)\n1. Read OrderView.xaml.\n\n## Recipe: bug\n1. Ask QA.\n\n## Notes\n- other\n");
            repo.Write("wiki/index.md", "# Wiki\n");
            repo.Write("wiki/report.md", "---\ntitle: Reports\ntags: [recipe, 보고서]\n---\n1. Use ReportBase.\n");
            var recipes = new Recipes(new ProjectInstructions(repo.Root), ProjectWiki.Find(repo.Root, new WikiOptions()));
            var config = new NexaConfig();
            config.Llm.Model = "big";

            Assert.EndsWith("(화면 추가). Leave out what does not apply; the request itself comes first:\n1. Read OrderView.xaml.", recipes.For("주문 취소용 새 화면을 만들어줘", config));
            Assert.EndsWith("\n1. Ask QA.", recipes.For("버그 고쳐줘", config));
            Assert.EndsWith("\n1. Use ReportBase.", recipes.For("월별 보고서 만들어줘", config));
            Assert.Null(recipes.For("Add cancel to orders", config)); // built in, and the model is not small
            config.Agent.Recipes = "on";
            Assert.Contains("(feature)", recipes.For("Add cancel to orders", config));
            config.Agent.Recipes = "off";
            Assert.Null(recipes.For("버그 고쳐줘", config));
        }

        [Theory]
        [InlineData("Stats.Median 계산의 정수 오버플로를 수정하세요.")]
        [InlineData("SensorCache.Apply가 늦게 도착한 이전 이벤트로 최신 값을 덮어쓰는 오류를 수정하세요.")]
        [InlineData("통신 타임아웃을 수정해 주세요.")]
        public void Korean_explicit_symptom_repair_uses_bug_recipe(string request)
        {
            Assert.Equal(Recipes.Bug, Recipes.KindOf(request));
            Assert.True(FixPipeline.Fits(request));
        }

        [Theory]
        [InlineData("설정값을 수정해 주세요.")]
        [InlineData("오류 메시지 문구를 수정해 주세요.")]
        [InlineData("오류 원인을 설명해 주세요. 코드를 수정하지 마세요.")]
        [InlineData("센서 캐시 기능을 추가해 주세요.")]
        [InlineData("변수 이름을 변경해 주세요.")]
        [InlineData("클래스를 다른 파일로 분리해 주세요.")]
        public void Regular_changes_and_read_only_requests_do_not_enter_bug_pipeline(string request)
        {
            Assert.NotEqual(Recipes.Bug, Recipes.KindOf(request));
            Assert.False(FixPipeline.Fits(request));
        }

        [Fact]
        public void Bug_recipe_requires_the_same_regression_and_does_not_claim_unrun_tests_passed()
        {
            var config = new NexaConfig();
            config.Agent.Recipes = "on";
            var note = new Recipes().For("Fix the wrong total", config)!;
            Assert.Contains("exact failing test", note);
            Assert.Contains("same case", note);
            Assert.Contains("not verified", note);
        }

        [Fact]
        public void Feature_recipe_starts_with_a_failing_test_and_preserves_existing_behavior()
        {
            var config = new NexaConfig();
            config.Agent.Recipes = "on";
            var note = new Recipes().For("Add cancel to orders", config)!;
            Assert.Contains("before changing production code", note);
            Assert.Contains("fails for the intended reason", note);
            Assert.Contains("existing behavior", note);
        }

        [Fact]
        public void Refactor_recipe_requires_a_baseline_and_reports_scope_honestly()
        {
            var config = new NexaConfig();
            config.Agent.Recipes = "on";
            var note = new Recipes().For("refactor OrderService", config)!;
            Assert.Contains("baseline", note);
            Assert.Contains("same tests", note);
            Assert.Contains("move_symbol", note);
            Assert.Contains("not the full suite", note);
        }

        [Fact]
        public void Skill_recipes_are_targeted_short_and_do_not_push_read_only_requests_to_edit()
        {
            var config = new NexaConfig();
            config.Agent.Recipes = "on";
            var recipes = new Recipes();
            var ui = recipes.For("update the dashboard layout", config)!;
            Assert.Contains("existing design system", ui);
            Assert.Contains("keyboard focus", ui);
            Assert.Contains("error", ui);
            Assert.DoesNotContain("redesign the service architecture", ui);
            Assert.True(ui.Length <= 1500);
            var architecture = recipes.For("refactor the service architecture", config)!;
            Assert.Contains("public contracts", architecture);
            Assert.Contains("module boundary", architecture);
            Assert.Contains("rollback", architecture);
            Assert.True(architecture.Length <= 1500);
            Assert.Null(recipes.For("Explain how to refactor the architecture", config));
            using var repo = new TempRepo();
            repo.Write("AGENTS.md", "## Recipe: dashboard (dashboard)\n1. Update UI.\n");
            Assert.Null(new Recipes(new ProjectInstructions(repo.Root)).For("Where is the dashboard?", config));
        }

        [Fact]
        public async Task The_recipe_goes_just_before_the_request()
        {
            using var repo = new TempRepo();
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            var llm = new ScriptedLlm().ThenAnswer("Done.").ThenAnswer("It is here.").ThenAnswer("Done.");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")) { Recipes = new Recipes() };
            await agent.RunAsync("Fix the wrong total", NullAgentObserver.Instance, CancellationToken.None);
            await agent.RunAsync("Where is it?", NullAgentObserver.Instance, CancellationToken.None);
            await agent.RunAsync("[goal] The goal is not reached yet. Fix the bug.", NullAgentObserver.Instance, CancellationToken.None);
            Assert.StartsWith("[note] Steps that work well for a request of this kind (bug)", llm.Requests[0].Messages.Reverse().Skip(1).First().Content);
            Assert.Equal("Fix the wrong total", llm.Requests[0].Messages.Last().Content);
            Assert.Equal(1, context.Stats[AgentStats.RequestRecipe]);
        }
    }
}
