using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A request about two projects while one is open: the model is told where the other one is.</summary>
    public class RequestFoldersTests
    {
        static TempRepo Projects()
        {
            var repo = new TempRepo();
            repo.Write("work/ShopA/ShopA.csproj", "<Project />");
            repo.Write("work/ShopA/Customer.cs", "namespace ShopA { public class Customer { } }");
            repo.Write("work/ShopA/Common/Text.cs", "namespace ShopA { public class Text { } }");
            repo.Write("work/ShopB/ShopB.csproj", "<Project />");
            repo.Write("work/ShopB/Customer.cs", "namespace ShopB { public class Customer { } }");
            repo.Write("work/ShopB/Services/OrderValidator.cs", "namespace ShopB\n{\n    public class OrderValidator\n    {\n    }\n}\n");
            repo.Write("work/Shop/Shop.csproj", "<Project />");
            repo.Write("work/My Shop/src/My.csproj", "<Project />");
            repo.Write("work/Common/Common.csproj", "<Project />");
            repo.Write("work/docs/readme.md", "x");
            repo.Write("Legacy.Core/Legacy.sln", "x");
            return repo;
        }

        static ToolContext Opened(TempRepo repo, string folder = "work/ShopA", string outside = "ask", bool autoApprove = false)
        {
            var config = new NexaConfig();
            var root = PathUtil.Normalize(repo.Path_(folder));
            var rules = new[] { new PermissionRule { Action = "external_directory", Path = "**", Effect = (PermissionEffect)System.Enum.Parse(typeof(PermissionEffect), outside, ignoreCase: true) } };
            return new ToolContext
            {
                Root = root,
                Config = config,
                Permissions = new PermissionEngine(rules, null, autoApprove, config.DefaultPermissions),
                Tracker = new FileTracker(),
                Backups = new BackupStore(Path.Combine(root, ".nexacoder", "backups", "test")),
                Walker = new FileWalker(root),
            };
        }

        static Task<string?> LocateAsync(ToolContext context, string request) => new RequestLocator(context, new SymbolIndex()).LocateAsync(request, CancellationToken.None);

        static string Found(string request)
        {
            using var repo = Projects();
            var root = PathUtil.Normalize(repo.Path_("work/ShopA"));
            var folders = RequestFolders.Find(request.Replace("$", repo.Root), root, () => new FileWalker(root).EnumerateFiles(root).ToList(), CancellationToken.None);
            return string.Join(", ", folders.Select(f => PathUtil.Relative(repo.Root, f.Folder)));
        }

        [Theory]
        [InlineData(@"$\work\ShopB 폴더에서 OrderValidator를 찾아서 비교해줘", "work/ShopB")]
        [InlineData(@"$\work\ShopB와 비교해줘", "work/ShopB")]
        [InlineData(@"""$\work\ShopB""랑 비교", "work/ShopB")]
        [InlineData(@"compare with $\work\ShopB\Services\OrderValidator.cs.", "work/ShopB/Services")]
        [InlineData(@"$/work/ShopB/ 와 $\Legacy.Core 비교", "work/ShopB, Legacy.Core")]
        [InlineData(@"$\work\My Shop 프로젝트도 봐줘", "work/My Shop")]
        [InlineData(@"..\ShopB\Customer.cs와 달라?", "work/ShopB")]
        [InlineData(@"$\work\ShopBeta 봐줘", "")] // not C:\work\Shop, which exists
        [InlineData(@"$\work\Shop\Gone\X.cs 봐줘", "")]
        [InlineData(@"$\work\ShopA\Customer.cs 고쳐줘", "")] // in the opened folder
        [InlineData(@"C:\ 전체를 봐줘", "")]
        [InlineData(@"see https://example.com/work/ShopB", "")]
        public void A_path_of_the_request_is_found_whatever_follows_it(string request, string expected) => Assert.Equal(expected, Found(request));

        [Theory]
        [InlineData("ShopA와 ShopB 프로젝트를 비교해줘", "work/ShopB")]
        [InlineData("compare shopb with this one", "work/ShopB")]
        [InlineData("Legacy.Core에 있는 클래스가 여기에도 있어?", "Legacy.Core")]
        [InlineData("Common 폴더 정리해줘", "")] // it has one itself
        [InlineData("work 폴더 봐줘", "")] // the opened folder is in it
        [InlineData("docs를 업데이트해줘", "")] // no project
        [InlineData("OrderValidator를 만들어줘", "")]
        public void The_name_of_a_project_next_to_the_opened_one_is_found(string request, string expected) => Assert.Equal(expected, Found(request));

        [Fact]
        public async Task The_model_is_told_where_the_other_project_is_and_what_it_has()
        {
            using var repo = Projects();
            const string request = "ShopA와 ShopB를 비교해줘. OrderValidator는 어디가 달라?";
            var other = PathUtil.ToSlash(repo.Path_("work/ShopB"));

            var asks = await LocateAsync(Opened(repo), request);
            Assert.Contains($"outside the opened folder {PathUtil.ToSlash(repo.Path_("work/ShopA"))}.", asks);
            Assert.Contains("Do not say that something is missing before you searched there.", asks);
            Assert.EndsWith($"- {other} (a project next to the opened folder)", asks); // its code is not read without asking

            var allowed = await LocateAsync(Opened(repo, outside: "allow"), request);
            Assert.EndsWith($"- {other} (a project next to the opened folder)\n  - {other}/Services/OrderValidator.cs:3-5  public class OrderValidator", allowed);

            Assert.Equal(allowed, await LocateAsync(Opened(repo, autoApprove: true), request));
            Assert.Null(await LocateAsync(Opened(repo, outside: "deny", autoApprove: true), request));
        }

        [Fact]
        public async Task What_the_opened_folder_has_follows()
        {
            using var repo = Projects();

            var note = await LocateAsync(Opened(repo, outside: "allow"), "ShopB의 Customer와 비교해줘");

            Assert.Contains("ShopB/Customer.cs:1-1  public class Customer", note);
            Assert.EndsWith("\n- Customer.cs:1-1  public class Customer", note);
            Assert.DoesNotContain("outside the opened folder", await LocateAsync(Opened(repo, "work", "allow"), "ShopB의 Customer와 비교해줘"));
        }
    }
}
