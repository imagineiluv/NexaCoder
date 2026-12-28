using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>
    /// Two projects are compared, and a class of one of them is not found: a search says where it looked and what it left out,
    /// so that the model does not take "nothing found" for "it does not exist".
    /// </summary>
    public class SearchScopeTests
    {
        static FindSymbolTool FindSymbol() => new(new SymbolIndex());

        static void WriteProjects(TempRepo repo)
        {
            repo.Write("ShopA/ShopA.csproj", "<Project />");
            repo.Write("ShopA/Customer.cs", "namespace ShopA { public class Customer { } }");
            repo.Write("ShopB/ShopB.csproj", "<Project />");
            repo.Write("ShopB/Customer.cs", "namespace ShopB { public class Customer { } }");
            repo.Write("ShopB/Services/OrderValidator.cs", "namespace ShopB { public class OrderValidator { } }");
        }

        /// <summary>The first project is the opened folder; the second lies next to it.</summary>
        static NexaCoder.Core.Tools.ToolContext OpenedFirst(TempRepo repo, bool autoApprove = true)
        {
            var config = new NexaConfig();
            // This fixture owns the synthetic secondary folder; authorize only that folder when requested.
            if (autoApprove)
            {
                var outside = PathUtil.ToSlash(repo.Path_("ShopB"));
                config.Permissions.Add(new PermissionRule("external_directory", outside, PermissionEffect.Allow));
                config.Permissions.Add(new PermissionRule("external_directory", outside + "/**", PermissionEffect.Allow));
            }
            var root = PathUtil.Normalize(repo.Path_("ShopA"));
            return new NexaCoder.Core.Tools.ToolContext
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
        public async Task A_class_of_a_project_next_to_the_opened_one_is_not_said_to_be_missing()
        {
            using var repo = new TempRepo();
            WriteProjects(repo);
            var context = OpenedFirst(repo);

            var symbol = (await FindSymbol().Run(context, new { name = "OrderValidator" })).Output;
            var grep = (await new GrepTool().Run(context, new { pattern = "class OrderValidator" })).Output;
            var glob = (await new GlobTool().Run(context, new { pattern = "OrderValidator.cs" })).Output;
            var read = (await new ReadTool().Run(context, new { path = "Services/OrderValidator.cs" })).Output;

            Assert.Contains("Searched 1 files in the repository", symbol);
            Assert.All(new[] { symbol, grep, glob }, text =>
            {
                Assert.Contains($"the repository {PathUtil.ToSlash(context.Root)} only", text);
                Assert.Contains("with path set to the full path of that folder", text);
            });
            Assert.Contains("one in another folder needs its full path", read);
        }

        [Fact]
        public async Task The_other_project_is_found_with_its_full_path_or_from_the_folder_of_both()
        {
            using var repo = new TempRepo();
            WriteProjects(repo);

            var beside = await FindSymbol().Run(OpenedFirst(repo), new { name = "OrderValidator", path = repo.Path_("ShopB") });
            Assert.Contains("ShopB/Services/OrderValidator.cs:1", beside.Output);

            var missing = await FindSymbol().Run(OpenedFirst(repo), new { name = "Nowhere", path = repo.Path_("ShopB") });
            Assert.Contains("ShopB only.", missing.Output);

            var both = await FindSymbol().Run(repo.Context(), new { name = "Customer" });
            Assert.Contains("ShopA/Customer.cs:1", both.Output);
            Assert.Contains("ShopB/Customer.cs:1", both.Output);
        }

        [Fact]
        public async Task A_search_in_one_folder_says_that_the_rest_was_not_searched()
        {
            using var repo = new TempRepo();
            WriteProjects(repo);

            var symbol = await FindSymbol().Run(repo.Context(), new { name = "OrderValidator", path = "ShopA" });
            var grep = await new GrepTool().Run(repo.Context(), new { pattern = "OrderValidator", path = "ShopA" });
            var file = await new GrepTool().Run(repo.Context(), new { pattern = "OrderValidator", path = "ShopA/Customer.cs" });

            Assert.StartsWith("(None in ShopA. These are in the repository ", symbol.Output);
            Assert.Contains("ShopB/Services/OrderValidator.cs:1", symbol.Output);
            Assert.Contains("ShopA only; without path", grep.Output);
            Assert.Contains("Searched ShopA/Customer.cs only.", file.Output);
        }

        [Fact]
        public async Task A_cut_result_names_the_project_it_does_not_show()
        {
            using var repo = new TempRepo();
            WriteProjects(repo);
            for (int i = 10; i < 45; i++) repo.Write($"ShopA/Models/Order{i}.cs", $"namespace ShopA {{ public class Order{i} {{ }} }}");
            var config = new NexaConfig();
            config.Limits.GrepMaxResults = 30;
            config.Limits.GlobMaxResults = 30;

            var symbol = (await FindSymbol().Run(repo.Context(config: config), new { name = "Order", kind = "type" })).Output;
            var grep = (await new GrepTool().Run(repo.Context(config: config), new { pattern = "class Order" })).Output;
            var files = (await new GrepTool().Run(repo.Context(config: config), new { pattern = "class Order", files_only = true })).Output;

            Assert.Contains("... showing 30 of 36 declarations; narrow with a longer name, kind or path. Not shown: ShopA (5), ShopB (1).", symbol);
            Assert.Contains("... showing 30 of 36 matches; narrow with path or include. Not shown: ShopA (5), ShopB (1).", grep);
            Assert.Contains("... showing 30 of 36 files; narrow with path or include. Not shown: ShopA (5), ShopB (1).", files);

            var glob = (await new GlobTool().Run(repo.Context(config: config), new { pattern = "*.cs" })).Output;
            Assert.Contains("... showing 30 of 38 files; narrow the pattern or path. Not shown: ", glob);
        }

        [Fact]
        public async Task A_cut_result_of_one_folder_stays_short_and_a_whole_one_says_nothing()
        {
            using var repo = new TempRepo();
            for (int i = 10; i < 45; i++) repo.Write($"src/Models/Order{i}.cs", $"public class Order{i} {{ }}");

            var cut = (await FindSymbol().Run(repo.Context(), new { name = "Order" })).Output;
            var whole = (await FindSymbol().Run(repo.Context(), new { name = "Order1" })).Output;

            Assert.EndsWith("... showing 30 of 35 declarations; narrow with a longer name, kind or path.", cut);
            Assert.Equal(10, whole.Split('\n').Length);
            Assert.DoesNotContain("showing", whole);
        }

        [Fact]
        public async Task A_class_in_a_folder_that_searches_leave_out_is_pointed_at()
        {
            using var repo = new TempRepo();
            WriteProjects(repo);
            repo.Write(".gitignore", "Generated/\n");
            repo.Write("ShopB/Generated/ApiClient.cs", "public class ApiClient { }");
            repo.Write("ShopB/bin/Old/LegacyParser.cs", "public class LegacyParser { }");
            repo.Write(".git/Hidden.cs", "public class Hidden { }");

            var ignored = (await FindSymbol().Run(repo.Context(), new { name = "ApiClient" })).Output;
            var output = (await FindSymbol().Run(repo.Context(), new { name = "LegacyParser" })).Output;
            var file = (await new GlobTool().Run(repo.Context(), new { pattern = "ApiClient.cs" })).Output;
            var hidden = (await FindSymbol().Run(repo.Context(), new { name = "Hidden" })).Output;

            Assert.Contains("Found only in files that searches leave out (bin, obj, .gitignore): ShopB/Generated/ApiClient.cs:1 class ApiClient.", ignored);
            Assert.Contains("ShopB/bin/Old/LegacyParser.cs:1 class LegacyParser", output);
            Assert.Contains("ShopB/Generated/ApiClient.cs", file);
            Assert.DoesNotContain("Found only", hidden);
            Assert.Contains("ApiClient", (await new ReadTool().Run(repo.Context(), new { path = "ShopB/Generated/ApiClient.cs" })).Output);
        }

        [Fact]
        public async Task A_file_too_large_to_search_is_counted()
        {
            using var repo = new TempRepo();
            repo.Write("Big.cs", "public class Big { }\n// " + new string('x', 3000));
            var config = new NexaConfig();
            config.Limits.MaxFileBytes = 2000;

            Assert.Contains("(1 files over 2 KB were not searched)", (await FindSymbol().Run(repo.Context(config: config), new { name = "Big" })).Output);
            Assert.Contains("(not searched: 1 files over 2 KB)", (await new GrepTool().Run(repo.Context(config: config), new { pattern = "class Big" })).Output);
        }

        [Fact]
        public void The_skipped_files_and_the_others_are_all_files_but_those_of_tools()
        {
            using var repo = new TempRepo();
            repo.Write(".gitignore", "*.log\nout/\n!keep.log\n");
            foreach (var file in new[] { "a.cs", "a.log", "keep.log", "out/b.cs", "out/deep/c.cs", "bin/d.cs", "src/obj/e.cs", ".git/f", "node_modules/g.js", ".nexacoder/h" }) repo.Write(file, "x");
            var walker = new FileWalker(repo.Root);

            string Names(System.Collections.Generic.IEnumerable<string> files) => string.Join(" ", files.Select(f => PathUtil.Relative(repo.Root, f)).OrderBy(f => f, System.StringComparer.Ordinal));

            Assert.Equal(".gitignore a.cs keep.log", Names(walker.EnumerateFiles(repo.Root)));
            Assert.Equal("a.log bin/d.cs out/b.cs out/deep/c.cs src/obj/e.cs", Names(walker.EnumerateSkipped(repo.Root)));
        }
    }
}
