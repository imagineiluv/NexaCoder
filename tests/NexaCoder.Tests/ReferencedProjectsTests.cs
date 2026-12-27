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
    /// <summary>Code of the program that lies outside the opened folder, and answers about code that nobody looked at.</summary>
    public class ReferencedProjectsTests
    {
        static TempRepo Projects()
        {
            var repo = new TempRepo();
            repo.Write("App/App.sln", "Project(\"{FAE04EC0}\") = \"App\", \"App\\App.csproj\", \"{1}\"\nEndProject\nProject(\"{FAE04EC0}\") = \"Common\", \"..\\libs\\Common\\Common.csproj\", \"{2}\"\nEndProject\n");
            repo.Write("App/App/App.csproj", "<Project><ItemGroup><ProjectReference Include=\"..\\..\\libs\\Common\\Common.csproj\" /><ProjectReference Include=\"$(Other)\\Gone.csproj\" /></ItemGroup></Project>");
            repo.Write("App/App/OrderService.cs", "class OrderService { }");
            repo.Write("libs/Common/Common.csproj", "<Project><ItemGroup><ProjectReference Include=\"..\\Base\\Base.csproj\" /></ItemGroup></Project>");
            repo.Write("libs/Common/MoneyText.cs", "public class MoneyText { }");
            repo.Write("libs/Base/Base.csproj", "<Project />");
            repo.Write("libs/Base/Guard.cs", "public class GuardClause { }");
            repo.Write("libs/Unused/Nobody.cs", "public class NobodyKnows { }");
            return repo;
        }

        static ToolContext Opened(TempRepo repo, bool autoApprove = true)
        {
            var config = new NexaConfig();
            // This fixture owns the synthetic secondary folder; authorize only that folder when requested.
            if (autoApprove)
            {
                var outside = PathUtil.ToSlash(repo.Path_("libs"));
                config.Permissions.Add(new PermissionRule("external_directory", outside, PermissionEffect.Allow));
                config.Permissions.Add(new PermissionRule("external_directory", outside + "/**", PermissionEffect.Allow));
            }
            var root = PathUtil.Normalize(repo.Path_("App"));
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

        [Fact]
        public async Task A_class_of_a_referenced_project_is_found()
        {
            using var repo = Projects();
            var context = Opened(repo);
            var libs = PathUtil.ToSlash(repo.Path_("libs"));

            Assert.Equal(new[] { "Common", "Base" }, RequestFolders.Referenced(context, CancellationToken.None).Select(Path.GetFileName));

            var symbol = new FindSymbolTool(new SymbolIndex());
            Assert.Contains($"These are in {libs}/Common:)\n{libs}/Common/MoneyText.cs:1", (await symbol.Run(context, new { name = "MoneyText" })).Output);
            Assert.Contains($"{libs}/Base/Guard.cs:1", (await symbol.Run(context, new { name = "GuardClause", path = "App" })).Output);
            Assert.Contains($"{libs}/Common/MoneyText.cs:1: public class", (await new GrepTool().Run(context, new { pattern = "class MoneyText" })).Output);
            Assert.EndsWith($"{libs}/Common/MoneyText.cs", (await new GlobTool().Run(context, new { pattern = "MoneyText.cs" })).Output);
            Assert.Contains($"Did you mean: {libs}/Common/MoneyText.cs?", (await new ReadTool().Run(context, new { path = "App/MoneyText.cs" })).Output);

            var none = (await symbol.Run(context, new { name = "NobodyKnows" })).Output;
            Assert.Contains($"and in {libs}/Common, {libs}/Base only", none);
            Assert.DoesNotContain("also names", (await symbol.Run(context, new { name = "OrderService" })).Output);
        }

        [Fact]
        public async Task One_that_must_be_asked_about_is_named()
        {
            using var repo = Projects();
            var result = await new FindSymbolTool(new SymbolIndex()).Run(Opened(repo, autoApprove: false), new { name = "MoneyText" });
            Assert.StartsWith("No C# declarations match", result.Output);
            Assert.Contains("/libs/Common, ", result.Output);
            Assert.Contains("not searched either: give that as path.", result.Output);
        }

        [Fact]
        public async Task An_answer_that_says_it_is_missing_is_corrected()
        {
            using var repo = Projects();
            var problem = await new MissingClaims(Opened(repo), new SymbolIndex()).CheckAsync("MoneyText 설명해줘", "MoneyText 클래스는 존재하지 않습니다.", new string[0], CancellationToken.None);
            Assert.Contains("/libs/Common/MoneyText.cs:1", problem!.Note);
        }

        static CodingAgent Agent(ToolContext context, ScriptedLlm llm) => new(llm, StandardTools.Create(), context, new SystemPromptBuilder(context.Root, context.Config, ""))
        {
            Locate = new RequestLocator(context, new SymbolIndex()).LocateAsync,
        };

        [Fact]
        public async Task An_answer_about_named_code_without_a_look_is_asked_for_again()
        {
            using var repo = Projects();
            var context = Opened(repo);
            var llm = new ScriptedLlm().ThenAnswer("It submits orders.").ThenCall("read", new { path = "App/OrderService.cs" }).ThenAnswer("It is empty.").ThenAnswer("Still empty.");
            var agent = Agent(context, llm);

            Assert.Equal("It is empty.", (await agent.RunAsync("OrderService가 하는 일을 설명해줘", new NullAgentObserver(), CancellationToken.None)).FinalText);
            Assert.StartsWith("[note] You answered without looking at the code.", llm.Requests[1].Messages.Last().Content);
            Assert.Equal(1, context.Stats[AgentStats.NudgeUnseen]);

            // It has seen the code: a second question may be answered from that.
            Assert.Equal("Still empty.", (await agent.RunAsync("OrderService 다시 설명해줘", new NullAgentObserver(), CancellationToken.None)).FinalText);
            Assert.Equal(4, llm.Requests.Count);
        }

        [Fact]
        public async Task Other_answers_come_through()
        {
            using var repo = Projects();
            var llm = new ScriptedLlm().ThenAnswer("Hello.");
            Assert.Equal("Hello.", (await Agent(Opened(repo), llm).RunAsync("안녕?", new NullAgentObserver(), CancellationToken.None)).FinalText);
            Assert.Single(llm.Requests);

            var asks = new ScriptedLlm().ThenAnswer("Which part of OrderService do you mean?");
            await Agent(Opened(repo), asks).RunAsync("OrderService 고쳐줘", new NullAgentObserver(), CancellationToken.None);
            Assert.Single(asks.Requests);

            var attached = new ScriptedLlm().ThenAnswer("It is empty.");
            await Agent(Opened(repo), attached).RunAsync("@App/OrderService.cs 의 OrderService 설명해줘", new NullAgentObserver(), CancellationToken.None);
            Assert.Single(attached.Requests);
        }

        [Fact]
        public async Task An_outline_of_a_folder_says_what_it_leaves_out()
        {
            using var repo = Projects();
            repo.Write("App/Tool/bin/Old.cs", "class Old { }");
            repo.Write("App/out/readme.txt", "x");
            for (int i = 0; i < 62; i++) repo.Write($"App/Many/A/C{i:00}.cs", $"class C{i:00} {{ }}");
            repo.Write("App/Many/B/Last.cs", "class Last { }");
            var context = Opened(repo);

            Assert.Contains("(bin, obj, .gitignore): Tool/bin/Old.cs.", (await new OutlineTool().Run(context, new { path = "Tool" })).Output);
            Assert.Equal("No C# files under out.", (await new OutlineTool().Run(context, new { path = "out" })).Output);
            Assert.EndsWith("... 3 more C# files; outline a subdirectory. Not shown: Many/A (2), Many/B (1).", (await new OutlineTool().Run(context, new { path = "Many" })).Output);
        }
    }
}
