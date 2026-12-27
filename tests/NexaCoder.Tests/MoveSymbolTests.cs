using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Tools.Routing;
using System.Threading.Tasks;
using NexaCoder.Tools;
using NexaCoder.Core.Permissions;
using Xunit;

namespace NexaCoder.Tests
{
    public class MoveSymbolTests
    {
        const string Source = "using System;\nnamespace Shop\n{\n    using System.Collections.Generic;\n    /// <summary>Line</summary>\n    public sealed class OrderLine { public List<int> Items = new List<int>(); }\n    public class Order { public OrderLine Line = new OrderLine(); }\n}\n";
        const string Project = "<Project>\n  <ItemGroup>\n    <Compile Include=\"Order.cs\" />\n  </ItemGroup>\n</Project>\n";
        static void Setup(TempRepo repo, string text = Source, string project = Project)
        {
            repo.Write("Order.cs", text);
            repo.Write("Shop.csproj", project);
        }

        const string NestedSource = "namespace Fixture; public class Moved {} public class Original { public Moved Value = new Moved(); }";
        const string NestedProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>";

        static NexaCoder.Core.Tools.ToolContext NestedSdk(TempRepo repo)
        {
            repo.Write("agentroot/Original.cs", NestedSource);
            repo.Write("agentroot/Fixture.csproj", NestedProject);
            string root = repo.Path_("agentroot");
            var parent = repo.Context();
            return new NexaCoder.Core.Tools.ToolContext
            {
                Root = root, Config = parent.Config, Permissions = parent.Permissions,
                Walker = new NexaCoder.Core.Files.FileWalker(root), Tracker = new NexaCoder.Core.Files.FileTracker(),
                Backups = new NexaCoder.Core.Files.BackupStore(Path.Combine(root, ".nexacoder", "backups", "test")),
            };
        }

        [Theory]
        [InlineData("Directory.Build.props", "<Project><PropertyGroup><DefaultItemExcludes>$(DefaultItemExcludes);Moved.cs</DefaultItemExcludes></PropertyGroup></Project>")]
        [InlineData("Directory.Build.targets", "<Project><ItemGroup><Compile Remove=\"Moved.cs\" /></ItemGroup></Project>")]
        public async Task Ancestor_directory_build_rules_refuse_before_mutation(string file, string rules)
        {
            using var repo = new TempRepo();
            var context = NestedSdk(repo);
            repo.Write(file, rules);
            var sourceBytes = File.ReadAllBytes(repo.Path_("agentroot/Original.cs"));
            var projectBytes = File.ReadAllBytes(repo.Path_("agentroot/Fixture.csproj"));
            var result = await new MoveSymbolTool().Run(context, new { path = "Original.cs", symbol = "Moved", target_path = "Moved.cs" });
            Assert.True(result.IsError, result.Output);
            Assert.Contains("Custom Directory.Build rules", result.Output);
            Assert.Equal(sourceBytes, File.ReadAllBytes(repo.Path_("agentroot/Original.cs")));
            Assert.Equal(projectBytes, File.ReadAllBytes(repo.Path_("agentroot/Fixture.csproj")));
            Assert.False(File.Exists(repo.Path_("agentroot/Moved.cs")));
            Assert.Equal(rules, repo.Read(file));
            Assert.Equal(0, context.Backups.Count);
        }

        [Fact]
        public async Task Nested_sdk_project_without_custom_rules_can_move()
        {
            using var repo = new TempRepo();
            var context = NestedSdk(repo);
            var result = await new MoveSymbolTool().Run(context, new { path = "Original.cs", symbol = "Moved", target_path = "Moved.cs" });
            Assert.False(result.IsError, result.Output);
            Assert.DoesNotContain("class Moved", repo.Read("agentroot/Original.cs"));
            Assert.Contains("class Moved", repo.Read("agentroot/Moved.cs"));
            Assert.Equal(NestedProject, repo.Read("agentroot/Fixture.csproj"));
        }

        [Fact]
        public async Task Moves_class_and_classic_project_item_in_one_call()
        {
            using var repo = new TempRepo();
            Setup(repo);
            var tool = StandardTools.Create().Find("move_symbol");
            Assert.NotNull(tool);
            var context = repo.Context();
            var result = await tool!.Run(context, new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.False(result.IsError, result.Output);
            Assert.DoesNotContain("class OrderLine", repo.Read("Order.cs"));
            Assert.Contains("class Order", repo.Read("Order.cs"));
            Assert.Contains("namespace Shop", repo.Read("OrderLine.cs"));
            Assert.Contains("using System.Collections.Generic", repo.Read("OrderLine.cs"));
            Assert.Contains("/// <summary>Line</summary>", repo.Read("OrderLine.cs"));
            Assert.Contains("class OrderLine", repo.Read("OrderLine.cs"));
            Assert.Contains("Compile Include=\"OrderLine.cs\"", repo.Read("Shop.csproj"));
            Assert.Equal(3, context.Backups.Count);
            Assert.Equal(3, context.Permissions.Audit.Count(a => a.Action == "edit" && a.Event == "execution" && a.Outcome == "written"));
        }

        [Fact]
        public async Task Linked_source_in_another_project_is_not_split_without_updating_that_project()
        {
            using var repo = new TempRepo();
            Setup(repo);
            repo.Write("Consumer/Consumer.csproj", "<Project><ItemGroup><Compile Include=\"../Order.cs\"><Link>Order.cs</Link></Compile></ItemGroup></Project>");
            var context = repo.Context();
            var result = await new MoveSymbolTool().Run(context, new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Contains("Consumer.csproj", result.Output);
            Assert.Equal(Source, repo.Read("Order.cs"));
            Assert.Equal(Project, repo.Read("Shop.csproj"));
            Assert.False(File.Exists(repo.Path_("OrderLine.cs")));
            Assert.Equal(0, context.Backups.Count);
        }

        [Fact]
        public async Task Unrelated_sibling_project_does_not_prevent_class_extraction()
        {
            using var repo = new TempRepo();
            Setup(repo);
            repo.Write("Consumer/Consumer.csproj", "<Project><ItemGroup><Compile Include=\"Consumer.cs\" /></ItemGroup></Project>");
            repo.Write("Consumer/Consumer.cs", "class Consumer {}");
            var result = await new MoveSymbolTool().Run(repo.Context(), new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.False(result.IsError, result.Output);
            Assert.Contains("class OrderLine", repo.Read("OrderLine.cs"));
        }

        [Fact]
        public async Task Ignored_project_metadata_is_not_silently_treated_as_absent()
        {
            using var repo = new TempRepo();
            Setup(repo);
            repo.Write(".gitignore", "hidden/\n");
            repo.Write("hidden/Other.csproj", "<Project><ItemGroup><Compile Include=\"../Order.cs\" /></ItemGroup></Project>");
            var context = repo.Context();
            var result = await new MoveSymbolTool().Run(context, new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Contains("ignored", result.Output, System.StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Source, repo.Read("Order.cs"));
            Assert.False(File.Exists(repo.Path_("OrderLine.cs")));
            Assert.Equal(0, context.Backups.Count);
        }

        [Fact]
        public async Task Dynamic_target_compile_item_cannot_be_moved_into_a_static_group()
        {
            using var repo = new TempRepo();
            const string project = "<Project><ItemGroup><Compile Include=\"Other.cs\" /><Compile Include=\"Third.cs\" /></ItemGroup>" +
                "<Target Name=\"AddSource\" BeforeTargets=\"CoreCompile\"><ItemGroup><Compile Include=\"Order.cs\" /></ItemGroup></Target></Project>";
            Setup(repo, Source, project);
            repo.Write("Other.cs", "class Other {}");
            repo.Write("Third.cs", "class Third {}");
            var context = repo.Context();
            var result = await new MoveSymbolTool().Run(context, new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Contains("dynamic", result.Output, System.StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Source, repo.Read("Order.cs"));
            Assert.Equal(project, repo.Read("Shop.csproj"));
            Assert.False(File.Exists(repo.Path_("OrderLine.cs")));
            Assert.Equal(0, context.Backups.Count);
        }

        [Fact]
        public async Task Conditional_ancestor_cannot_move_a_class_into_an_unconditional_compile_group()
        {
            using var repo = new TempRepo();
            const string project = "<Project><ItemGroup><Compile Include=\"Other.cs\" /><Compile Include=\"Third.cs\" /></ItemGroup>" +
                "<Choose><When Condition=\"'$(Configuration)' == 'Debug'\"><ItemGroup><Compile Include=\"Order.cs\" /></ItemGroup></When></Choose></Project>";
            Setup(repo, Source, project);
            repo.Write("Other.cs", "class Other {}");
            repo.Write("Third.cs", "class Third {}");
            var context = repo.Context();
            var result = await new MoveSymbolTool().Run(context, new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Contains("conditional", result.Output);
            Assert.Equal(Source, repo.Read("Order.cs"));
            Assert.Equal(project, repo.Read("Shop.csproj"));
            Assert.False(File.Exists(repo.Path_("OrderLine.cs")));
            Assert.Equal(0, context.Backups.Count);
        }

        [Fact]
        public async Task Existing_destination_never_overwritten()
        {
            using var repo = new TempRepo();
            Setup(repo);
            repo.Write("OrderLine.cs", "unrelated");
            var result = await StandardTools.Create().Find("move_symbol")!.Run(repo.Context(), new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Equal(Source, repo.Read("Order.cs"));
            Assert.Equal("unrelated", repo.Read("OrderLine.cs"));
            Assert.Equal(Project, repo.Read("Shop.csproj"));
        }
        [Fact]
        public async Task Failed_second_write_restores_source_target_and_project()
        {
            using var repo = new TempRepo();
            Setup(repo);
            int writes = 0;
            var tool = new MoveSymbolTool((stream, bytes) =>
            {
                stream.Position = 0;
                stream.Write(bytes, 0, bytes.Length);
                stream.SetLength(bytes.Length);
                if (++writes == 2) throw new IOException("injected second write failure");
            });
            var context = repo.Context();
            var result = await tool.Run(context, new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Contains("All changes rolled back", result.Output);
            Assert.Equal(2, writes);
            Assert.DoesNotContain(context.Permissions.Audit, a => a.Action == "edit" && a.Event == "execution" && a.Outcome == "written");
            Assert.Equal(Source, repo.Read("Order.cs"));
            Assert.Equal(Project, repo.Read("Shop.csproj"));
            Assert.False(File.Exists(repo.Path_("OrderLine.cs")));
            Assert.Equal(0, context.Backups.Count);
        }

        [Theory]
        [InlineData("OrderLine.cs")]
        [InlineData("Shop.csproj")]
        [InlineData("Order.cs")]
        public async Task Denied_edit_stops_all_files(string denied)
        {
            using var repo = new TempRepo();
            Setup(repo);
            var context = repo.Context(rules: new[] { new PermissionRule("edit", denied, PermissionEffect.Deny) });
            var result = await new MoveSymbolTool().Run(context, new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Equal(Source, repo.Read("Order.cs"));
            Assert.Equal(Project, repo.Read("Shop.csproj"));
            Assert.False(File.Exists(repo.Path_("OrderLine.cs")));
            Assert.Equal(0, context.Backups.Count);
        }

        [Theory]
        [InlineData("namespace Shop { partial class OrderLine {} class Order {} }")]
        [InlineData("namespace Shop { class OrderLine {} } namespace Other { class Order {} }")]
        [InlineData("#if DEBUG\nclass OrderLine {}\n#endif\nclass Order {}")]
        [InlineData("file class Hidden {} class OrderLine {} class Order {}")]
        public async Task Unsupported_syntax_does_not_mutate(string source)
        {
            using var repo = new TempRepo();
            Setup(repo, source);
            var result = await new MoveSymbolTool().Run(repo.Context(), new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.True(result.IsError);
            Assert.Equal(source, repo.Read("Order.cs"));
            Assert.False(File.Exists(repo.Path_("OrderLine.cs")));
        }

        [Fact]
        public async Task Sdk_file_scoped_namespace_compiles_without_project_edit()
        {
            using var repo = new TempRepo();
            const string source = "using System.Collections.Generic;\nnamespace Shop;\npublic class OrderLine { public List<int> Items = new(); }\npublic class Order { public OrderLine Line = new(); }\n";
            const string project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>";
            Setup(repo, source, project);
            var tool = new MoveSymbolTool();
            Assert.Equal(ToolGroups.Edit, ToolGroups.Of(tool));
            var result = await tool.Run(repo.Context(), new { path = "Order.cs", symbol = "OrderLine", target_path = "OrderLine.cs" });
            Assert.False(result.IsError, result.Output);
            Assert.Equal(project, repo.Read("Shop.csproj"));
            var compile = CSharpCompilation.Create("Shop", new[] { CSharpSyntaxTree.ParseText(repo.Read("Order.cs")), CSharpSyntaxTree.ParseText(repo.Read("OrderLine.cs")) },
                new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) }, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.Empty(compile.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        }
    }
}
