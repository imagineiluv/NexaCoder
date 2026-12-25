using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"Pen" and "pen" are two groups, and one product in the stock.</summary>
    public class KeyComparerTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        static string Shop(string comparer) =>
            "using System;\nusing System.Collections.Generic;\n\nnamespace Shop\n{\n    public class Line { public string Product; public string Place; public int Quantity; public int Number; }\n    public class Order { public List<Line> Lines = new(); }\n" +
            "    public interface IStock { int Of(string product); }\n    public class Stock : IStock\n    {\n        readonly Dictionary<string, int> _stock;\n" +
            "        public Stock() { _stock = new Dictionary<string, int>(" + comparer + "); }\n" +
            "        public int Of(string product) => _stock.TryGetValue(product, out var n) ? n : 0;\n        public void Take(string product, int quantity) { _stock[product] -= quantity; }\n        public void Log(string text) { }\n    }\n}\n";

        static string File(string body) =>
            "using System;\nusing System.Collections.Generic;\nusing System.Linq;\n\nnamespace Shop\n{\n    class Service\n    {\n        readonly Stock _stock = new();\n        readonly IStock _other = new Stock();\n\n" +
            "        void Pay(Order order)\n        {\n" + body + "\n        }\n    }\n}\n";

        static async Task<string?> In(string body, string comparer = "StringComparer.OrdinalIgnoreCase", string? before = null, string? request = null)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Shop.cs", Shop(comparer));
            repo.Write("Shop/Service.cs", File(body));
            if (before is not null) repo.Write("before.txt", File(before));
            var files = new[] { new ChangedFile(repo.Path_("Shop/Service.cs"), before is null ? null : repo.Path_("before.txt"), new[] { 1 }) };
            return request is null ? await Check.OtherComparerAsync(repo.Context(), files, CancellationToken.None) : await Check.HalfWayAsync(repo.Context(), request, files, CancellationToken.None);
        }

        const string Grouped = "foreach (var g in order.Lines.GroupBy(l => l.Product))\nif (_stock.Of(g.Key) < g.Sum(l => l.Quantity)) throw new Exception();";

        [Theory]
        [InlineData(Grouped, "Shop/Service.cs, line 14: GroupBy(l => l.Product) tells \"Pen\" from \"pen\", and Stock.Of (line 15) does not: it uses StringComparer.OrdinalIgnoreCase. So one key there can be two here. Use the same: GroupBy(l => l.Product, StringComparer.OrdinalIgnoreCase).")]
        [InlineData("foreach (var g in order.Lines.GroupBy(l => l.Product))\nif (_other.Of(g.Key) < g.Count()) throw new Exception();", "and Stock.Of (line 15) does not")] // through an interface
        [InlineData("var sums = order.Lines.GroupBy(l => l.Product).ToList();\nforeach (var line in order.Lines) _stock.Take(line.Product, 1);", "and Stock.Take (line 15) does not")]
        [InlineData("var needed = new Dictionary<string, int>();\nforeach (var l in order.Lines) needed[l.Product] = l.Quantity;\nforeach (var p in needed) if (_stock.Of(p.Key) < p.Value) throw new Exception();",
            "line 14: the Dictionary<string, int> needed tells \"Pen\" from \"pen\", and Stock.Of (line 16) does not: it uses StringComparer.OrdinalIgnoreCase. So one key there can be two here. Use the same: new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase).")]
        public async Task It_is_named(string body, string expected) => Assert.Contains(expected, await In(body));

        [Theory]
        [InlineData("foreach (var g in order.Lines.GroupBy(l => l.Product, StringComparer.OrdinalIgnoreCase)) _stock.Take(g.Key, 1);")]
        [InlineData("foreach (var g in order.Lines.GroupBy(l => l.Number)) _stock.Take(\"x\", g.Key);")] // a number
        [InlineData("var places = order.Lines.GroupBy(l => l.Place).Count();\nforeach (var line in order.Lines) _stock.Take(line.Product, 1);")] // another key
        [InlineData("foreach (var g in order.Lines.GroupBy(l => l.Product)) _stock.Log(g.Key);")] // looks nothing up
        [InlineData("var names = new List<string>(); foreach (var line in order.Lines) { names.Add(line.Product); _stock.Take(line.Product, 1); }")]
        public async Task What_is_the_same_is_not(string body) => Assert.Null(await In(body));

        [Fact]
        public async Task Nor_when_both_tell_them_apart() => Assert.Null(await In(Grouped, ""));

        [Fact]
        public async Task Nor_a_method_that_was_not_changed() => Assert.Null(await In(Grouped, before: Grouped));

        [Fact]
        public async Task The_note_about_sums_gives_the_comparer_at_once() =>
            Assert.EndsWith("(order.Lines.GroupBy(x => x.Product, StringComparer.OrdinalIgnoreCase)), and check the sums.",
                await In("foreach (var line in order.Lines) if (_stock.Of(line.Product) < line.Quantity) throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);",
                    request: "실패하면 재고가 하나도 바뀌지 않게 고쳐 주세요."));
    }
}
