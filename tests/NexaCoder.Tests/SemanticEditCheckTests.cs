using System;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Errors that only a compiler sees are reported with the edit that caused them.</summary>
    public class SemanticEditCheckTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>";
        const string Order = "namespace Shop\n{\n    public class Order\n    {\n        public int TotalPrice { get; set; }\n        public void Submit() { }\n        public static Order Create() => new Order();\n    }\n}\n";
        const string User = "namespace Shop\n{\n    class User\n    {\n        int Get(Order order)\n        {\n            return 0;\n        }\n    }\n}\n";

        static async Task<(TempRepo Repo, ToolContext Context)> OpenAsync(string user = User, string project = Project, NexaConfig? config = null)
        {
            var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", project);
            repo.Write("Shop/Order.cs", Order);
            repo.Write("Shop/User.cs", user);
            var context = repo.Context(config: config);
            await new ReadTool().Run(context, new { path = "Shop/User.cs" });
            return (repo, context);
        }

        static Task<ToolResult> EditAsync(ToolContext context, string oldText, string newText, SemanticEditCheck? check = null) =>
            new EditTool(check ?? new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "Shop/User.cs", old_string = oldText, new_string = newText });

        [Fact]
        public async Task A_member_that_does_not_exist_is_reported_with_the_real_name()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var result = await EditAsync(context, "return 0;", "order.Send();\n            Order.Creat();\n            return order.Totalprice;");

                Assert.False(result.IsError);
                Assert.Contains("adds compile errors", result.Output);
                Assert.Contains("line 9: CS1061", result.Output);
                Assert.Contains("> return order.Totalprice;", result.Output);
                Assert.Contains("Did you mean TotalPrice?", result.Output);
                Assert.Contains("line 8: CS0117", result.Output);
                Assert.Contains("Did you mean Create?", result.Output);
                Assert.Contains("Order has: ", result.Output);
                Assert.Contains("Submit", result.Output);
                Assert.Equal(1, context.Stats[AgentStats.EditCompileErrors]);
            }
        }

        [Fact]
        public async Task Only_errors_the_edit_added_are_reported_and_the_next_edit_starts_from_them()
        {
            var (repo, context) = await OpenAsync(User.Replace("return 0;", "Missing();\n            return 0;"));
            using (repo)
            {
                var check = new SemanticEditCheck(new SemanticWorkspace());
                var fine = await EditAsync(context, "return 0;", "return order.TotalPrice;", check);
                Assert.DoesNotContain("compile errors", fine.Output);

                var wrong = await EditAsync(context, "return order.TotalPrice;", "return \"x\";", check);
                Assert.Contains("CS0029", wrong.Output);
                Assert.DoesNotContain("CS0103", wrong.Output);

                var other = await EditAsync(context, "int Get(", "public int Get(", check);
                Assert.DoesNotContain("compile errors", other.Output);
            }
        }

        [Fact]
        public async Task A_change_in_another_file_is_seen()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var check = new SemanticEditCheck(new SemanticWorkspace());
                await new WriteTool(check).Run(context, new { path = "Shop/Extra.cs", content = "namespace Shop { static class Extra { public static int One(this Order o) => 1; } }\n" });
                var result = await EditAsync(context, "return 0;", "return order.One();", check);
                Assert.DoesNotContain("compile errors", result.Output);

                var created = await new WriteTool(check).Run(context, new { path = "Shop/Bad.cs", content = "namespace Shop { class Bad { Ordr x; } }\n" });
                Assert.Contains("CS0246", created.Output);
            }
        }

        [Fact]
        public async Task Language_features_newer_than_the_project_are_reported()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var result = await EditAsync(context, "namespace Shop\n{\n    class User", "namespace Shop\n{\n    record struct P(int X);\n    class User");
                Assert.Contains("CS8773", result.Output);
            }
        }

        [Fact]
        public async Task It_is_silent_when_it_cannot_tell()
        {
            // A reference that is not there.
            var broken = Project.Replace("</PropertyGroup>", "</PropertyGroup><ItemGroup><Reference Include=\"Gone\"><HintPath>lib\\Gone.dll</HintPath></Reference></ItemGroup>");
            var (repo, context) = await OpenAsync(project: broken);
            using (repo) Assert.DoesNotContain("compile errors", (await EditAsync(context, "return 0;", "return order.Nope;")).Output);

            // The other part of a partial class may be generated from XAML.
            (repo, context) = await OpenAsync(User.Replace("class User", "partial class User"));
            using (repo) Assert.DoesNotContain("compile errors", (await EditAsync(context, "return 0;", "InitializeComponent();\n            return this.Button;")).Output);

            var off = new NexaConfig();
            off.Agent.SemanticCheck = "off";
            (repo, context) = await OpenAsync(config: off);
            using (repo) Assert.DoesNotContain("compile errors", (await EditAsync(context, "return 0;", "return order.Nope;")).Output);

            // Too slow.
            (repo, context) = await OpenAsync();
            using (repo)
            {
                var slow = new SemanticEditCheck(new SemanticWorkspace()) { TimeLimit = TimeSpan.Zero };
                Assert.DoesNotContain("compile errors", (await EditAsync(context, "return 0;", "return order.Nope;", slow)).Output);
            }
        }

        [Fact]
        public void The_closest_names_come_first()
        {
            Assert.Equal(new[] { "SubmitAsync" }, NameSimilarity.Closest("Submit", new[] { "Cancel", "SubmitAsync", "Total" }));
            Assert.Equal("file_path", NameSimilarity.Closest("filePath", new[] { "path", "file_path" })[0]);
            Assert.Empty(NameSimilarity.Closest("Zebra", new[] { "Cancel", "Total" }));
        }
    }
}
