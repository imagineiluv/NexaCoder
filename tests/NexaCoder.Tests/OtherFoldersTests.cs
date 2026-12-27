using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Searches that find nothing look in the other project of the request, and try again more loosely.</summary>
    public class OtherFoldersTests
    {
        static TempRepo Projects()
        {
            var repo = new TempRepo();
            repo.Write("ShopA/ShopA.csproj", "<Project />");
            repo.Write("ShopA/Customer.cs", "namespace ShopA\n{\n    public class Customer { public string Name { get; set; } }\n}\n");
            repo.Write("ShopA/Models/Invoice.cs", "namespace ShopA { public class Invoice { } }");
            repo.Write("ShopB/ShopB.csproj", "<Project />");
            repo.Write("ShopB/Customer.cs", "namespace ShopB { public class Customer { } }");
            repo.Write("ShopB/Services/OrderValidator.cs", "namespace ShopB { public class OrderValidator { } }");
            repo.Write("ShopB/.env", "class OrderSecret");
            return repo;
        }

        static ToolContext Opened(TempRepo repo, bool autoApprove = true, bool other = true)
        {
            var config = new NexaConfig();
            if (autoApprove) config.Permissions.Add(new PermissionRule("external_directory", PathUtil.ToSlash(repo.Path_("ShopB")) + "/**", PermissionEffect.Allow));
            if (autoApprove) config.Permissions.Add(new PermissionRule("external_directory", PathUtil.ToSlash(repo.Path_("ShopB")), PermissionEffect.Allow));
            var root = PathUtil.Normalize(repo.Path_("ShopA"));
            var context = new ToolContext
            {
                Root = root,
                Config = config,
                Permissions = new PermissionEngine(config.Permissions, null, autoApprove, config.DefaultPermissions),
                Tracker = new FileTracker(),
                Backups = new BackupStore(Path.Combine(root, ".nexacoder", "backups", "test")),
                Walker = new FileWalker(root),
            };
            if (other) context.Others.Set(new[] { PathUtil.Normalize(repo.Path_("ShopB")) });
            return context;
        }

        static async Task<string> Symbol(ToolContext context, object args) => (await new FindSymbolTool(new SymbolIndex()).Run(context, args)).Output;

        static async Task<string> Grep(ToolContext context, object args) => (await new GrepTool().Run(context, args)).Output;

        static async Task<string> Glob(ToolContext context, object args) => (await new GlobTool().Run(context, args)).Output;

        [Fact]
        public async Task The_other_project_is_searched_when_the_opened_one_has_nothing()
        {
            using var repo = Projects();
            string a = PathUtil.ToSlash(repo.Path_("ShopA")), b = PathUtil.ToSlash(repo.Path_("ShopB"));
            var header = $"(None in the repository {a}. These are in {b}:)\n{b}/Services/OrderValidator.cs";

            Assert.StartsWith(header + ":1  class  public class OrderValidator", await Symbol(Opened(repo), new { name = "OrderValidator" }));
            Assert.StartsWith(header + ":1: namespace ShopB", await Grep(Opened(repo), new { pattern = "class OrderValidator" }));
            Assert.Equal(header, await Glob(Opened(repo), new { pattern = "OrderValidator.cs" }));

            Assert.Contains($"Searched 4 files in the repository {a} and in {b} only", await Symbol(Opened(repo), new { name = "Nowhere" }));
            Assert.StartsWith("No matches for 'class OrderSecret'", await Grep(Opened(repo), new { pattern = "class OrderSecret" })); // .env has to be asked about
            Assert.Contains("(not searched: 1 protected files)", await Grep(Opened(repo), new { pattern = "class OrderSecret" }));
        }

        [Fact]
        public async Task What_the_opened_project_has_is_shown_with_its_counterpart()
        {
            using var repo = Projects();
            var b = PathUtil.ToSlash(repo.Path_("ShopB"));

            var symbol = await Symbol(Opened(repo), new { name = "Customer" });
            Assert.StartsWith("Customer.cs:3  class  public class Customer   (in ShopA)", symbol);
            Assert.EndsWith($"In {b}, which the request also names:\n{b}/Customer.cs:1  class  public class Customer   (in ShopB)", symbol);
            Assert.EndsWith($"(Nothing named Invoice in {b}, which the request also names.)", await Symbol(Opened(repo), new { name = "Invoice" }));

            var note = $"(Only the opened folder was searched. The request also names {b}: give that as path to search there.)";
            Assert.EndsWith(note, await Grep(Opened(repo), new { pattern = "class Customer" }));
            Assert.EndsWith(note, await Glob(Opened(repo), new { pattern = "Customer.cs" }));
            Assert.DoesNotContain("also names", await Symbol(Opened(repo, other: false), new { name = "Customer" }));
            Assert.DoesNotContain("also names", await Grep(Opened(repo), new { pattern = "class Customer", path = "Customer.cs" }));
        }

        [Fact]
        public async Task A_folder_that_must_be_asked_about_is_named_but_not_searched()
        {
            using var repo = Projects();
            var context = Opened(repo, autoApprove: false);
            var b = PathUtil.ToSlash(repo.Path_("ShopB"));

            foreach (var text in new[] { await Symbol(context, new { name = "OrderValidator" }), await Grep(context, new { pattern = "OrderValidator" }), await Glob(context, new { pattern = "OrderValidator.cs" }) })
            {
                Assert.StartsWith("No ", text);
                Assert.Contains($"The request also names {b}: search again with path set to that.", text);
            }
        }

        [Fact]
        public async Task The_request_fills_the_list_and_look_again_keeps_it()
        {
            using var repo = Projects();
            var context = Opened(repo, other: false);
            var locator = new RequestLocator(context, new SymbolIndex());

            await locator.LocateAsync("ShopB와 비교해줘", CancellationToken.None);
            Assert.Equal("ShopB", Path.GetFileName(Assert.Single(context.Others.List)));
            await locator.LocateAsync("다시 확인해줘", CancellationToken.None);
            Assert.Contains("These are in", await Symbol(context, new { name = "OrderValidator" }));
        }

        [Fact]
        public async Task A_miss_is_tried_again_more_loosely()
        {
            using var repo = Projects();
            var context = Opened(repo, other: false);

            Assert.StartsWith("(no match with these upper and lower case letters; without regard to case:)\nCustomer.cs:3:", await Grep(context, new { pattern = "CLASS CUSTOMER" }));
            Assert.DoesNotContain("regard to case", await Grep(context, new { pattern = "CLASS CUSTOMER", ignore_case = true }));
            Assert.StartsWith("(nothing of the kind method; of any kind:)\nCustomer.cs:3", await Symbol(context, new { name = "Customer", kind = "method" }));
            Assert.StartsWith("(no 'ShopB.Customer'; declarations named Customer:)\nCustomer.cs:3", await Symbol(context, new { name = "ShopB.Customer" }));
            Assert.StartsWith("(None in Models. These are in the repository ", await Symbol(context, new { name = "Customer", path = "Models" }));
            Assert.Contains(" Similar names: Customer.", await Symbol(context, new { name = "Custoner" }));
            Assert.DoesNotContain("Similar names", await Symbol(context, new { name = "Zebra" }));
        }
    }
}
