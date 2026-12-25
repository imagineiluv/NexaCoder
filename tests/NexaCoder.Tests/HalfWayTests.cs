using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"Nothing changes when it fails", and code that changes something before it can throw.</summary>
    public class HalfWayTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Request = "결제가 실패하면 재고가 하나도 바뀌지 않게 고쳐 주세요.";

        const string Shop =
            "using System;\nusing System.Collections.Generic;\n\nnamespace Shop\n{\n    public class Line { public string Product; public int Quantity; }\n    public class Order { public List<Line> Lines = new(); public string Status; }\n" +
            "    public interface IStock { int Of(string product); void Take(string product, int quantity); }\n" +
            "    public class Stock : IStock\n    {\n        readonly Dictionary<string, int> _stock = new();\n        public int Of(string product) => _stock[product];\n" +
            "        public void Take(string product, int quantity)\n        {\n            if (Of(product) < quantity) throw new InvalidOperationException();\n            _stock[product] -= quantity;\n        }\n" +
            "        public void Check(Order order) { foreach (var l in order.Lines) if (Of(l.Product) < l.Quantity) throw new InvalidOperationException(); }\n    }\n}\n";

        static string File(string body) =>
            "using System;\nusing System.Collections.Generic;\nusing System.Linq;\n\nnamespace Shop\n{\n    class Service\n    {\n        readonly Stock _stock = new();\n        readonly IStock _other = new Stock();\n        int _paid;\n\n" +
            "        void Pay(Order order)\n        {\n" + body + "\n        }\n    }\n}\n";

        static async Task<string?> In(string body, string request = Request, string? before = null)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Shop.cs", Shop);
            repo.Write("Shop/Service.cs", File(body));
            if (before is not null) repo.Write("before.txt", File(before));
            return await Check.HalfWayAsync(repo.Context(), request, new[] { new ChangedFile(repo.Path_("Shop/Service.cs"), before is null ? null : repo.Path_("before.txt"), new[] { 1 }) }, CancellationToken.None);
        }

        const string InOneLoop = "foreach (var line in order.Lines)\n{\nif (_stock.Of(line.Product) < line.Quantity) throw new InvalidOperationException();\n_stock.Take(line.Product, line.Quantity);\n}";

        [Theory]
        [InlineData(InOneLoop, "the loop over order.Lines in line 15 changes something in each round (line 18: _stock.Take(line.Product, line.Quantity)) and can throw in a later one (line 17: throw).")]
        [InlineData("foreach (var line in order.Lines)\n_stock.Take(line.Product, line.Quantity);", "the loop over order.Lines in line 15 changes something in each round (line 16: _stock.Take(line.Product, line.Quantity)) and can throw in a later one (line 16).")]
        [InlineData("foreach (var line in order.Lines)\n_other.Take(line.Product, line.Quantity);", "can throw in a later one (line 16).")] // through an interface
        [InlineData("for (int i = 0; i < order.Lines.Count; i++)\n_stock.Take(order.Lines[i].Product, 1);", "the loop over order.Lines in line 15 changes something in each round")]
        [InlineData("if (order.Status != \"open\") throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, 1);", "the loop over order.Lines in line 16")] // checks something else
        [InlineData("_paid++;\nif (order.Lines.Count == 0) throw new Exception();", "line 15 (_paid++) changes something, and line 16 (throw) can throw after it.")]
        [InlineData("order.Status = \"paid\";\nif (_paid > 5) throw new Exception();", "line 15 (order.Status = \"paid\") changes something, and line 16")]
        public async Task It_is_named(string body, string expected)
        {
            var found = await In(body);
            Assert.StartsWith("Shop/Service.cs, Pay: ", found);
            Assert.Contains(expected, found);
            Assert.EndsWith(" What was changed before that stays changed. Do all checks for all items before the first change.", found);
        }

        [Theory]
        [InlineData("foreach (var line in order.Lines) if (_stock.Of(line.Product) < line.Quantity) throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);", "_stock.Of(line.Product) < line.Quantity")]
        [InlineData("foreach (var line in order.Lines)\n{\nint there = _stock.Of(line.Product);\nif (line.Quantity > there) throw new Exception();\n}\nforeach (var l in order.Lines) _other.Take(l.Product, l.Quantity);", "line.Quantity > there")]
        [InlineData("if (order.Lines.Any(l => _stock.Of(l.Product) < l.Quantity)) throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);", "_stock.Of(l.Product) < l.Quantity")]
        [InlineData("foreach (var line in order.Lines)\n{\nstring name = line.Product;\nint wanted = line.Quantity;\nint there = _stock.Of(name);\nif (there < wanted) throw new Exception();\n}\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);", "there < wanted")]
        public async Task A_check_of_each_line_alone_is_named(string body, string check)
        {
            var found = await In(body);
            Assert.StartsWith("Shop/Service.cs, Pay: the check in line ", found);
            Assert.Contains($"({check}) looks at each of order.Lines alone. Two of them with the same Product can each pass and be too much together", found);
            Assert.EndsWith("Add up Quantity for each Product first (order.Lines.GroupBy(x => x.Product)), and check the sums.", found);
        }

        [Theory]
        [InlineData("foreach (var group in order.Lines.GroupBy(l => l.Product)) if (_stock.Of(group.Key) < group.Sum(l => l.Quantity)) throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);")]
        [InlineData("var needed = new Dictionary<string, int>();\nforeach (var l in order.Lines) { needed.TryGetValue(l.Product, out var n); needed[l.Product] = n + l.Quantity; }\nforeach (var l in order.Lines) if (_stock.Of(l.Product) < needed[l.Product]) throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);")]
        [InlineData("foreach (var line in order.Lines) if (line.Quantity < 1) throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);")] // looks nothing up
        [InlineData("foreach (var line in order.Lines) if (_stock.Of(line.Product) < line.Quantity) throw new Exception();\n_paid++;")] // takes nothing
        [InlineData("var missing = order.Lines.GroupBy(l => l.Product).FirstOrDefault(g => _stock.Of(g.Key) < g.Sum(l => l.Quantity));\nif (missing != null) throw new Exception();\nforeach (var line in order.Lines) _stock.Take(line.Product, 1);")]
        [InlineData("_stock.Check(order);\nforeach (var line in order.Lines) _stock.Take(line.Product, line.Quantity);")]
        [InlineData("var needed = new Dictionary<string, int>();\nforeach (var line in order.Lines)\n{\nneeded[line.Product] = line.Quantity;\nif (_stock.Of(line.Product) < needed[line.Product]) throw new Exception();\n}\n_paid++;")] // its own list
        [InlineData("try { foreach (var line in order.Lines) _stock.Take(line.Product, 1); } catch (Exception) { _paid = 0; }")] // may put it back
        [InlineData("foreach (var line in order.Lines)\n{\nif (line.Quantity == 0) throw new Exception();\nif (line.Quantity > 9) { _paid++; break; }\n}")]
        [InlineData("if (_paid > 5) { _paid = 0; return; }\nthrow new Exception();")]
        [InlineData("if (_paid > 5) throw new Exception();\n_paid++;")]
        public async Task What_checks_first_is_not(string body) => Assert.Null(await In(body));

        [Theory]
        [InlineData("결제 메서드를 추가해 주세요. 재고가 부족하면 예외를 던집니다.", false)] // does not say what may be left
        [InlineData("실패한 뒤에 보면 앞쪽 상품의 재고가 이미 줄어 있습니다.", true)]
        [InlineData("When a payment fails, the stock must not change.", true)]
        [InlineData("Make the import atomic: if a line throws, nothing is saved.", true)]
        [InlineData("Rename Pay to Checkout.", false)]
        [InlineData("여러 스레드에서 부르면 가끔 예외가 납니다. 안전하게 고쳐 주세요. 공개 멤버의 이름은 그대로 두세요.", false)]
        [InlineData("TryRemove로 바꾼 뒤로 빌드가 안 됩니다(모자라면 예외 대신 false를 돌려주고 재고는 그대로입니다). 나머지를 고쳐 주세요.", false)]
        [InlineData("모두 실패하면 마지막 예외를 그대로 던집니다.", false)]
        [InlineData("모자라면 InvalidOperationException을 던지고 재고는 그대로 두도록 고쳐 주세요.", true)]
        public async Task Only_when_the_request_speaks_of_it(string request, bool expected) => Assert.Equal(expected, await In(InOneLoop, request) is not null);

        [Fact]
        public async Task A_method_that_was_not_changed_is_left_alone() => Assert.Null(await In(InOneLoop, before: InOneLoop));
    }
}
