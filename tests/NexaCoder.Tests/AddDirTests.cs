using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Cli;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using NexaCoder.Tools.Hosting;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>/add-dir: a second folder that is open for every request, wherever it lies.</summary>
    public class AddDirTests
    {
        static TempRepo Projects()
        {
            var repo = new TempRepo();
            repo.Write("work/ShopA/ShopA.csproj", "<Project />");
            repo.Write("work/ShopA/Customer.cs", "namespace ShopA { public class Customer { } }");
            repo.Write("work/ShopNext/ShopNext.csproj", "<Project />");
            repo.Write("far/away/old/ShopB/ShopB.csproj", "<Project />");
            repo.Write("far/away/old/ShopB/Customer.cs", "namespace ShopB { public class Customer { } }");
            repo.Write("far/away/old/ShopB/OrderValidator.cs", "namespace ShopB { public class OrderValidator { } }");
            repo.Write("far/away/old/ShopB/.env", "SECRET=OrderValidator");
            return repo;
        }

        static AppHost Host(TempRepo repo, Action<NexaConfig>? change = null, string? resume = null, IEnumerable<string>? folders = null)
        {
            var config = new NexaConfig { AutoApprove = false };
            change?.Invoke(config);
            return AppHost.Create(PathUtil.Normalize(repo.Path_("work/ShopA")), config, prompt: null, resumeId: resume, folders: folders);
        }

        static string Far(TempRepo repo) => PathUtil.Normalize(repo.Path_("far/away/old/ShopB"));

        [Fact]
        public async Task An_added_folder_is_read_and_searched_without_asking()
        {
            using var repo = Projects();
            using var app = Host(repo, c => c.DefaultPermissions["external_read"] = PermissionEffect.Ask);
            var far = PathUtil.ToSlash(Far(repo));
            Assert.Contains("needs approval", (await new ReadTool().Run(app.Context, new { path = far + "/OrderValidator.cs" })).Output);

            Assert.True(app.RunAddDir($"\"{Far(repo)}\"").Ok);

            Assert.Contains("class OrderValidator", (await new ReadTool().Run(app.Context, new { path = far + "/OrderValidator.cs" })).Output);
            var symbol = new FindSymbolTool(new SymbolIndex());
            Assert.Contains($"{far}/OrderValidator.cs:1", (await symbol.Run(app.Context, new { name = "OrderValidator" })).Output);
            Assert.Contains($"In {far}, which the user opened too:\n{far}/Customer.cs:1", (await symbol.Run(app.Context, new { name = "Customer" })).Output);
            var grep = (await new GrepTool().Run(app.Context, new { pattern = "OrderValidator" })).Output;
            Assert.Contains($"{far}/OrderValidator.cs:1", grep);
            Assert.DoesNotContain("SECRET", grep);
            Assert.Contains($"The user also opened {far}: give that as path", (await new GrepTool().Run(app.Context, new { pattern = "class Customer" })).Output);

            // Protected files and changes are asked about as before.
            Assert.Contains("needs approval", (await new ReadTool().Run(app.Context, new { path = far + "/.env" })).Output);
            Assert.Contains("needs approval", (await new WriteTool().Run(app.Context, new { path = far + "/New.cs", content = "class New { }" })).Output);
        }

        [Fact]
        public void What_cannot_be_added_is_said()
        {
            using var repo = Projects();
            using var app = Host(repo);

            Assert.StartsWith("No other folder is open. /add-dir <folder>", app.RunAddDir("").Text);
            Assert.Contains("There is no folder", app.RunAddDir("Gone").Text);
            Assert.Contains("is in the opened folder", app.RunAddDir(".").Text);
            Assert.Contains("is around the opened folder", app.RunAddDir("..").Text);
            Assert.Contains("is not a path", app.RunAddDir("a|b").Text);
            Assert.Contains("Which one? No other folder is open.", app.RunAddDir("remove ShopB").Text);
            Assert.Empty(app.Context.Others.Added);

            using var denied = Host(repo, c => c.Permissions.Add(new PermissionRule("external_directory", "**/old/**", PermissionEffect.Deny)));
            Assert.False(denied.RunAddDir(Far(repo)).Ok);
        }

        [Fact]
        public void A_folder_is_added_once_and_removed_by_name()
        {
            using var repo = Projects();
            using var app = Host(repo);

            Assert.True(app.RunAddDir("ShopNext").Ok); // next to the opened folder
            Assert.True(app.RunAddDir(Far(repo)).Ok);
            Assert.EndsWith("is open already.", app.RunAddDir(Far(repo)).Text);
            Assert.Equal(new[] { "ShopNext", "ShopB" }, app.Context.Others.Added.Select(Path.GetFileName));

            Assert.True(app.RunAddDir(repo.Path_("far/away")).Ok); // takes ShopB in
            Assert.Equal(new[] { "ShopNext", "away" }, app.Context.Others.Added.Select(Path.GetFileName));

            Assert.True(app.RunAddDir("remove shopnext").Ok);
            Assert.Equal(new[] { "away" }, app.Context.Others.List.Select(Path.GetFileName));
        }

        [Fact]
        public void The_model_is_told_in_the_system_prompt()
        {
            using var repo = Projects();
            using var app = Host(repo);
            var prompt = new SystemPromptBuilder(app.Root, app.Config, "") { Folders = app.Context.Others };
            string Build(SystemPromptBuilder p) => p.Build(AgentMode.Build, new ToolDefinition[0]);
            Assert.DoesNotContain("Other folders", Build(prompt));

            app.RunAddDir(Far(repo));

            var line = $"Other folders the user opened: {PathUtil.ToSlash(Far(repo))}.";
            Assert.Contains(line, Build(prompt));
            Assert.Contains(line, Build(prompt.ForSubagent("Look.")));
            app.RunAddDir("remove ShopB");
            Assert.DoesNotContain("Other folders", Build(prompt));
        }

        [Fact]
        public void It_is_saved_with_the_session_and_kept_in_a_new_one()
        {
            using var repo = Projects();
            string id;
            using (var app = Host(repo))
            {
                app.RunAddDir(Far(repo));
                app.Agent.Session.History.Add(ChatMessage.User("hello"));
                app.Agent.Checkpoint();
                id = app.Agent.Session.Id;
                using var next = Host(repo, folders: app.Agent.Session.Folders.Added);
                Assert.Equal(new[] { Far(repo) }, next.Context.Others.Added);
            }

            using var resumed = Host(repo, resume: id);
            Assert.Equal(new[] { Far(repo) }, resumed.Context.Others.Added);
        }

        [Theory]
        [InlineData("두 c#프로젝트을 비교해달라", true)]
        [InlineData("두 프로젝트의 차이를 알려줘", true)]
        [InlineData("ShopB와 비교해줘", true)]
        [InlineData("Compare the two C# projects", true)]
        [InlineData("두 문자열 비교를 고쳐줘", false)]
        [InlineData("compare two strings without regard to case", false)]
        [InlineData("Customer의 비교 연산자를 고쳐줘", false)]
        public async Task A_comparison_takes_the_added_folder_when_the_request_means_it(string request, bool expected)
        {
            using var repo = Projects();
            using var app = Host(repo);
            app.RunAddDir(Far(repo));

            var note = await new RequestLocator(app.Context, new SymbolIndex()).LocateAsync(request, CancellationToken.None) ?? "";

            Assert.Equal(expected, note.Contains("compared by NexaCoder"));
            if (expected) Assert.Contains("Types only in B: 1\n- OrderValidator  OrderValidator.cs:1", note);
        }

        [Fact]
        public async Task A_name_of_the_request_is_located_there()
        {
            using var repo = Projects();
            using var app = Host(repo);
            app.RunAddDir(Far(repo));
            var locator = new RequestLocator(app.Context, new SymbolIndex());
            var far = PathUtil.ToSlash(Far(repo));

            Assert.Contains($"- {far} (opened by the user too)\n  - {far}/OrderValidator.cs:1-1", await locator.LocateAsync("OrderValidator 설명해줘", CancellationToken.None));
            Assert.Null(await locator.LocateAsync("안녕?", CancellationToken.None));
        }

        [Fact]
        public void The_command_line_takes_several()
        {
            var options = CliOptions.Parse(new[] { "run", "--add-dir", "../ShopB", "--add-dir", "D:/x", "compare" });
            Assert.Equal(new[] { "../ShopB", "D:/x" }, options.AddDirs);
            Assert.Equal("compare", options.Prompt);
        }
    }
}
