using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Tools.Routing;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What two projects have and do not have is counted from their code, not left to the model.</summary>
    public class CompareProjectsTests
    {
        static TempRepo Projects()
        {
            var repo = new TempRepo();
            repo.Write("work/ShopA/ShopA.sln", "x");
            repo.Write("work/ShopA/src/ShopA/ShopA.csproj", "<Project />");
            repo.Write("work/ShopA/src/ShopA/Customer.cs", "namespace ShopA\n{\n    public class Customer\n    {\n        public string Name { get; set; }\n        public int Age { get; set; }\n        public void Save(int id) { Go(1); }\n        void Go(int x) { }\n    }\n}\n");
            repo.Write("work/ShopA/src/ShopA/Money.cs", "namespace ShopA { public struct Money { public decimal Value; } }");
            repo.Write("work/ShopA/src/ShopA/Invoice.cs", "namespace ShopA { public class Invoice { class Line { } } }");
            repo.Write("work/ShopA/src/ShopA/Level.cs", "namespace ShopA { public enum Level { Low, High } }");
            repo.Write("work/ShopA/src/ShopA/app.config", "<a/>");
            repo.Write("work/ShopA/src/ShopA/obj/Debug/Temp.cs", "class Temp { }");
            repo.Write("work/ShopB/ShopB.sln", "x");
            repo.Write("work/ShopB/src/ShopB/ShopB.csproj", "<Project />");
            repo.Write("work/ShopB/src/ShopB/Customer.cs", "namespace ShopB\n{\n    // the same person\n    public sealed class Customer\n    {\n        public string Name { get; set; }\n        public void Save(int id)\n        {\n            Go(2);\n        }\n        void Go(int x) { }\n        public void Delete() { }\n    }\n}\n");
            repo.Write("work/ShopB/src/ShopB/Level.cs", "namespace ShopB { public enum Level { High, Low } }");
            repo.Write("work/ShopB/src/ShopB.Core/ShopB.Core.csproj", "<Project />");
            repo.Write("work/ShopB/src/ShopB.Core/Money.cs", "namespace ShopB.Core\n{\n    /* an amount */\n    public struct Money\n    {\n        public decimal Value;\n    }\n}\n");
            repo.Write("work/ShopB/src/ShopB.Core/OrderValidator.cs", "namespace ShopB.Core { public class OrderValidator { } }");
            repo.Write("work/ShopB/src/ShopB/app.config", "<b/>");
            return repo;
        }

        static ToolContext Opened(TempRepo repo, string folder = "work", bool autoApprove = true, string profile = "full")
        {
            var config = new NexaConfig();
            // This fixture owns the synthetic secondary folder; authorize only that folder when requested.
            if (autoApprove)
            {
                var outside = PathUtil.ToSlash(repo.Path_("work/ShopB"));
                config.Permissions.Add(new PermissionRule("external_directory", outside, PermissionEffect.Allow));
                config.Permissions.Add(new PermissionRule("external_directory", outside + "/**", PermissionEffect.Allow));
            }
            config.Agent.Profile = profile;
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

        static async Task<string> CompareAsync(ToolContext context, object args) => (await new CompareProjectsTool().Run(context, args)).Output;

        static async Task<string> NoteAsync(ToolContext context, string request) => await new RequestLocator(context, new SymbolIndex()).LocateAsync(request, CancellationToken.None) ?? "";

        [Fact]
        public async Task Types_members_and_files_are_set_side_by_side()
        {
            using var repo = Projects();

            Assert.Equal(string.Join("\n",
                "A = ShopA: 4 C# files, 5 types",
                "B = ShopB: 4 C# files, 4 types",
                "The paths below are inside A or B: put the folder in front to read a file.",
                "",
                "Types only in A: 2",
                "- Invoice  src/ShopA/Invoice.cs:1",
                "- Invoice.Line  src/ShopA/Invoice.cs:1",
                "",
                "Types only in B: 1",
                "- OrderValidator  src/ShopB.Core/OrderValidator.cs:1",
                "",
                "Types in both that differ: 2",
                "- Customer  A: src/ShopA/Customer.cs:3  B: src/ShopB/Customer.cs:4",
                "    declared in A as: public class Customer",
                "    declared in B as: public sealed class Customer",
                "    only in A: public int Age",
                "    only in B: public void Delete()",
                "    different code: Save(int id)",
                "- Level  A: src/ShopA/Level.cs:1  B: src/ShopB/Level.cs:1",
                "    different: attributes, values or the order of members",
                "",
                "Types in both with the same code: 1",
                "Money",
                "",
                "Other files only in A: 1",
                "src/ShopA/app.config",
                "",
                "Other files only in B: 1",
                "src/ShopB/app.config"), await CompareAsync(Opened(repo), new { a = "ShopA", b = "ShopB" }));
        }

        [Fact]
        public async Task Files_that_are_not_compared_are_named()
        {
            using var repo = Projects();
            repo.Write("work/ShopB/.gitignore", "Generated/\n");
            repo.Write("work/ShopB/Generated/ApiClient.cs", "class ApiClient { }");

            Assert.Contains("B = ShopB: 4 C# files, 4 types (1 C# files that .gitignore excludes are not compared: Generated/ApiClient.cs)\n", await CompareAsync(Opened(repo), new { a = "ShopA", b = "ShopB" }));
        }

        [Fact]
        public async Task A_name_or_a_subfolder_narrows_it()
        {
            using var repo = Projects();

            var one = await CompareAsync(Opened(repo), new { a = "ShopA", b = "ShopB", name = "customer" });
            Assert.Contains("Types only in A: 0\n\nTypes only in B: 0\n\nTypes in both that differ: 1\n- Customer", one);
            Assert.DoesNotContain("app.config", one);

            var inner = await CompareAsync(Opened(repo), new { a = "ShopA/src/ShopA", b = "ShopB/src/ShopB" });
            Assert.Contains("Types only in A: 3\n- Invoice  Invoice.cs:1", inner);
            Assert.Contains("Other files in both that differ: 1\napp.config", inner);
        }

        [Fact]
        public async Task A_project_of_the_request_can_be_named_without_its_path()
        {
            using var repo = Projects();
            var context = Opened(repo, "work/ShopA");
            Assert.Contains("is not a directory.", await CompareAsync(context, new { a = "ShopA", b = "ShopB" }));

            context.Others.Set(new[] { PathUtil.Normalize(repo.Path_("work/ShopB")) });
            var text = await CompareAsync(context, new { a = "ShopA", b = "ShopB" });

            Assert.StartsWith($"A = {PathUtil.ToSlash(context.Root)} (the opened folder): 4 C# files", text);
            Assert.Contains("Types only in B: 1\n- OrderValidator", text);
            Assert.Contains("a and b are the same folder. The opened folder is ", await CompareAsync(context, new { a = ".", b = "ShopA" }));
            Assert.Contains("needs approval", await CompareAsync(Opened(repo, "work/ShopA", autoApprove: false), new { a = ".", b = "../ShopB" }));
        }

        [Fact]
        public async Task Long_lists_become_names_and_keep_their_numbers()
        {
            using var repo = Projects();
            for (int i = 0; i < 900; i++) repo.Write($"work/ShopB/src/ShopB/Many/Generated{i:000}.cs", $"class ManyMoreTypes{i:000} {{ }}");

            var text = await CompareAsync(Opened(repo), new { a = "ShopA", b = "ShopB" });

            Assert.True(text.Length < 13_000, text.Length.ToString());
            Assert.Contains("Types only in B: 901\nManyMoreTypes000, ManyMoreTypes001, ", text);
            Assert.Matches(@", \.\.\. and \d+ more \(give name for one type, or subfolders as a and b\)", text);
            Assert.Contains("- Invoice  src/ShopA/Invoice.cs:1", text); // the short lists stay whole
            Assert.Contains("only in B: public void Delete()", text);
        }

        [Theory]
        [InlineData("work", "두 프로젝트를 비교해줘", true)]
        [InlineData("work", "ShopA와 ShopB의 차이를 알려줘", true)]
        [InlineData("work", "What is different between ShopB and ShopA?", true)]
        [InlineData("work", "ShopA의 문자열 비교를 고쳐줘", false)]
        [InlineData("work", "ShopA와 ShopB를 빌드해줘", false)]
        [InlineData("work/ShopA", "ShopB와 비교해줘", true)]
        [InlineData("work/ShopA", "문자열 비교를 고쳐줘", false)]
        public async Task A_request_that_compares_two_projects_gets_the_comparison(string opened, string request, bool expected)
        {
            using var repo = Projects();
            var context = Opened(repo, opened);

            var note = await NoteAsync(context, request);

            Assert.Equal(expected, note.Contains("compared by NexaCoder"));
            Assert.Equal(expected ? 1 : 0, context.Stats[AgentStats.RequestCompared]);
            if (!expected) return;
            Assert.Contains("- OrderValidator  src/ShopB.Core/OrderValidator.cs:1", note);
            Assert.Contains("Types in both with the same code: 1\nMoney", note);
        }

        [Fact]
        public async Task It_comes_once_and_only_with_permission()
        {
            using var repo = Projects();
            var context = Opened(repo, "work/ShopA");
            var locator = new RequestLocator(context, new SymbolIndex());

            Assert.Contains("compared by NexaCoder", await locator.LocateAsync("ShopB와 비교해줘", CancellationToken.None));
            Assert.DoesNotContain("compared by NexaCoder", await locator.LocateAsync("ShopB와 비교해서 더 알려줘", CancellationToken.None));
            repo.Write("work/ShopA/New.cs", "class New { }");
            Assert.Contains("- New  New.cs:1", await locator.LocateAsync("ShopB와 다시 비교해줘", CancellationToken.None));

            Assert.DoesNotContain("compared by NexaCoder", await NoteAsync(Opened(repo, "work/ShopA", autoApprove: false), "ShopB와 비교해줘"));
        }

        [Fact]
        public async Task A_solution_is_all_its_projects()
        {
            using var repo = Projects();
            var context = Opened(repo);
            var check = new MissingClaims(context, new SymbolIndex());
            Task<NexaCoder.Core.Agent.AnswerProblem?> CheckAsync(string answer) => check.CheckAsync("비교해줘", answer, new string[0], CancellationToken.None);

            Assert.Contains("- OrderValidator is in ShopB: ShopB/src/ShopB.Core/OrderValidator.cs:1", (await CheckAsync("OrderValidator는 ShopB에 없습니다."))!.Note);
            Assert.Null(await CheckAsync("OrderValidator는 ShopB에는 없고 ShopB.Core에 있습니다."));
            Assert.Null(await CheckAsync("OrderValidator는 ShopA에 없습니다."));
        }

        [Fact]
        public async Task A_wrong_path_is_looked_up_in_the_other_project()
        {
            using var repo = Projects();
            var context = Opened(repo, "work/ShopA");
            context.Others.Set(new[] { PathUtil.Normalize(repo.Path_("work/ShopB")) });

            var read = await new ReadTool().Run(context, new { path = "src/OrderValidator.cs" });

            Assert.Contains($"Did you mean: {PathUtil.ToSlash(repo.Path_("work/ShopB"))}/src/ShopB.Core/OrderValidator.cs?", read.Output);
        }
    }
}
