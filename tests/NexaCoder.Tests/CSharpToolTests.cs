using System;
using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    public class CSharpToolTests
    {
        const string Service = @"using System;

namespace Shop.Orders;

/// <summary>Order handling.</summary>
public sealed class OrderService : IOrderService
{
    private readonly int _limit = 10;

    public OrderService(int limit) => _limit = limit;

    public string Name { get; set; } = """";

    /// <summary>Submits an order.</summary>
    [Obsolete(""use SubmitAsync"")]
    public bool Submit(int id)
    {
        return id > 0;
    }

    public bool Submit(string code)
    {
        return code.Length > 0;
    }

    internal sealed class Nested
    {
        public void Run() { }
    }
}

public interface IOrderService
{
    bool Submit(int id);
}
";

        [Fact]
        public void Collects_declarations_with_containers_and_lines()
        {
            var symbols = CSharpStructure.Collect(CSharpStructure.Parse(Service));

            var type = symbols.Single(s => s.Name == "OrderService" && s.Kind == "class");
            Assert.Equal("Shop.Orders", type.Container);
            Assert.Equal(6, type.StartLine);
            Assert.Contains("public sealed class OrderService : IOrderService", type.Signature);

            var submit = symbols.First(s => s.Name == "Submit");
            Assert.Equal("Shop.Orders.OrderService", submit.Container);
            Assert.Equal(15, submit.StartLine); // the attribute line
            Assert.Equal("public bool Submit(int id)", submit.Signature);

            Assert.Contains(symbols, s => s.Kind == "ctor" && s.Name == "OrderService");
            Assert.Contains(symbols, s => s.Kind == "field" && s.Name == "_limit");
            Assert.Contains(symbols, s => s.Kind == "method" && s.QualifiedName == "Shop.Orders.OrderService.Nested.Run");
        }

        [Fact]
        public void Finds_symbols_by_qualified_name_and_prefers_type_over_ctor()
        {
            var tree = CSharpStructure.Parse(Service);
            Assert.Equal(2, CSharpStructure.FindSymbols(tree, "OrderService.Submit").Count);
            Assert.Single(CSharpStructure.FindSymbols(tree, "IOrderService.Submit"));
            Assert.Equal("class", Assert.Single(CSharpStructure.FindSymbols(tree, "OrderService")).Kind);
            Assert.Single(CSharpStructure.FindSymbols(tree, "nested.run()"));
        }

        [Fact]
        public void Parses_csharp_14_syntax()
        {
            var code = @"public static class Ext
{
    extension(string s)
    {
        public bool IsBlank => string.IsNullOrWhiteSpace(s);
    }
}

public class C
{
    public int Value { get => field; set => field = value; }
}";

            Assert.Empty(SyntaxChecker.Errors(code));
            var symbols = CSharpStructure.Collect(CSharpStructure.Parse(code));
            Assert.Contains(symbols, s => s.Kind == "extension");
            Assert.Contains(symbols, s => s.Name == "IsBlank");
        }

        [Fact]
        public async Task Outline_lists_members_with_ranges()
        {
            using var repo = new TempRepo();
            repo.Write("src/OrderService.cs", Service);

            var result = await new OutlineTool().Run(repo.Context(), new { path = "src/OrderService.cs" });

            Assert.Contains("namespace Shop.Orders", result.Output);
            Assert.Contains("  public sealed class OrderService : IOrderService  [6-", result.Output);
            Assert.Contains("    public bool Submit(string code)  [", result.Output);
        }

        [Fact]
        public async Task Find_symbol_searches_the_repository()
        {
            using var repo = new TempRepo();
            repo.Write("src/OrderService.cs", Service);
            repo.Write("src/Other.cs", "class SubmitHelper { void SubmitAll() { } }");
            var tool = new FindSymbolTool(new SymbolIndex());

            var exact = await tool.Run(repo.Context(), new { name = "OrderService.Submit" });
            Assert.Contains("src/OrderService.cs:15-19  method  public bool Submit(int id)", exact.Output);
            Assert.DoesNotContain("SubmitAll", exact.Output);

            var types = await tool.Run(repo.Context(), new { name = "submit", kind = "type" });
            Assert.Contains("SubmitHelper", types.Output);
            Assert.DoesNotContain("SubmitAll", types.Output);
        }

        [Fact]
        public async Task Read_by_symbol_includes_doc_comment()
        {
            using var repo = new TempRepo();
            repo.Write("src/OrderService.cs", Service);

            var result = await new ReadTool().Run(repo.Context(), new { path = "src/OrderService.cs", symbol = "OrderService.Submit" });

            Assert.Contains("(lines 14-19 of", result.Output);
            Assert.Contains("/// <summary>Submits an order.</summary>", result.Output);
            Assert.Contains("others start at line 21", result.Output);
        }

        /// <summary>A model read the class with the wrong value ten times and never asked who sets it.</summary>
        [Fact]
        public async Task Read_names_who_sets_the_properties_and_who_takes_the_events()
        {
            using var repo = new TempRepo();
            repo.Write("src/Customer.cs", "public class Customer\n{\n    public string Id { get; }\n    public decimal Open { get; set; }\n    public int Note { get; private set; }\n    public int State { get; set; }\n}\n");
            repo.Write("src/Ledger.cs", "public class Ledger\n{\n    Bus _bus;\n    void Move(string id)\n    {\n        _bus.Publish(new LevelChanged(id));\n        var kept = new Customer();\n    }\n}\npublic record LevelChanged(string Id);\n");
            repo.Write("src/Reserver.cs", "public class Reserver\n{\n    public int State { get; set; }\n    public void OnLevel(LevelChanged changed) { }\n    void Take(Customer c)\n    {\n        c.Open -= 1;\n        c.State = 2;\n    }\n}\n");
            repo.Write("src/Issuer.cs", "public class Issuer\n{\n    void Issue(Customer c)\n    {\n        c.Open = 5;\n        c.Open++;\n    }\n}\n");
            repo.Write("tests/LedgerTests.cs", "public class LedgerTests\n{\n    void Sets(Customer c) { c.Open = 1; }\n    void OnLevel(LevelChanged changed) { }\n}\n");
            var context = repo.Context();
            var read = new ReadTool(new SymbolIndex());
            Task<string> Connected(string path, int? offset = null) => ConnectedAsync(read, context, path, offset);

            Assert.Equal("", await Connected("src/Customer.cs"));
            context.Config.Agent.ConnectedCode = "on";

            // Not Id and Note, which only the class sets, nor State, which two types have.
            Assert.Equal("- Open is set in Issuer.Issue (src/Issuer.cs:5), Reserver.Take (src/Reserver.cs:7)", await Connected("src/Customer.cs"));
            Assert.Equal("- LevelChanged, sent here, goes to Reserver.OnLevel (src/Reserver.cs:4)", await Connected("src/Ledger.cs"));
            Assert.Equal("- OnLevel gets its LevelChanged from Ledger.Move (src/Ledger.cs:6)", await Connected("src/Reserver.cs"));
            Assert.Equal("", await Connected("src/Reserver.cs", offset: 5));
            Assert.Equal("", await Connected("src/Issuer.cs"));
            Assert.True(context.Stats["read.connected"] > 0);

            context.Config.Agent.ConnectedCode = "auto";
            context.Config.Llm.Model = "qwen3-8b";
            Assert.NotEqual("", await Connected("src/Customer.cs"));
        }

        static async Task<string> ConnectedAsync(ReadTool read, ToolContext context, string path, int? offset = null)
        {
            await read.Run(context, new { path }); // a second read shows only the lines asked for
            var output = (await read.Run(context, new { path, offset })).Output;
            int at = output.IndexOf("[connected code", StringComparison.Ordinal);
            return at < 0 ? "" : output.Substring(output.IndexOf('\n', at) + 1);
        }

        /// <summary>For new Order(new Customer("Kim")) a model was told 68 times that the customer goes to two methods of a service, which nothing there calls.</summary>
        [Fact]
        public async Task An_object_goes_to_the_method_that_is_called_with_it()
        {
            using var repo = new TempRepo();
            repo.Write("src/Order.cs", "public class Order\n{\n    public Order(Customer customer) { }\n    public void Add(Line line) { }\n}\npublic class Customer { }\npublic class Line { }\npublic class Placed { }\n");
            repo.Write("src/Service.cs", "public class Service\n{\n    public void Promote(Customer customer) { }\n    public void Check(Line line) { }\n    public void OnPlaced(Placed placed) { }\n}\n");
            repo.Write("src/Maker.cs", "public class Maker\n{\n    void Make(Bus bus)\n    {\n        var order = new Order(new Customer());\n        order.Add(new Line());\n        bus?.Publish(new Placed());\n    }\n}\n");
            var context = repo.Context();
            context.Config.Agent.ConnectedCode = "on";
            var read = new ReadTool(new SymbolIndex());

            Assert.Equal("- Line, sent here, goes to Order.Add (src/Order.cs:4)\n- Placed, sent here, goes to Service.OnPlaced (src/Service.cs:5)", await ConnectedAsync(read, context, "src/Maker.cs"));
            Assert.Equal("- OnPlaced gets its Placed from Maker.Make (src/Maker.cs:7)", await ConnectedAsync(read, context, "src/Service.cs"));
            Assert.Equal("- Add gets its Line from Maker.Make (src/Maker.cs:6)", await ConnectedAsync(read, context, "src/Order.cs"));
        }

        const string Stock = "using System;\nusing System.Collections.Generic;\n\nnamespace Shop\n{\n    public sealed class Inventory\n    {\n        readonly Dictionary<string, int> _stock = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);\n\n" +
                             "        public int Count => _stock.Count;\n\n        public int StockOf(string product) => _stock.TryGetValue(product, out var stock) ? stock : 0;\n\n        /// <summary>Takes a quantity out of stock.</summary>\n" +
                             "        public void Remove(string product, int quantity)\n        {\n            _stock[product] = StockOf(product) - quantity;\n        }\n    }\n}\n";

        const string NewRemove = "    /// <summary>Takes a quantity out of stock.</summary>\n    public void Remove(string product, int quantity)\n    {\n        if (StockOf(product) < quantity) throw new InvalidOperationException(\"Not enough.\");\n        _stock[product] = StockOf(product) - quantity;\n    }";

        static async Task<(ToolResult Result, string Text, ToolContext Context)> ReplaceIn(string file, string symbol, string newCode)
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", file);
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "a.cs" });
            var result = await new ReplaceSymbolTool().Run(context, new { path = "a.cs", symbol, new_code = newCode });
            return (result, repo.Read("a.cs"), context);
        }

        static readonly string Fixed = Stock.Replace("            _stock[product] = StockOf", "            if (StockOf(product) < quantity) throw new InvalidOperationException(\"Not enough.\");\n            _stock[product] = StockOf");

        [Fact]
        public async Task Replace_symbol_takes_the_member_out_of_a_whole_class()
        {
            // As a small model wrote it: the file from memory, with another _stock and another StockOf.
            var whole = "using System;\nusing System.Collections.Generic;\n\nclass Inventory\n{\n    private Dictionary<string, int> _stock = new Dictionary<string, int>();\n\n" + NewRemove +
                        "\n\n    private int StockOf(string product)\n    {\n        return _stock.TryGetValue(product, out int stock) ? stock : 0;\n    }\n}";
            var (result, text, context) = await ReplaceIn(Stock, "Inventory.Remove", whole);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(Fixed, text);
            Assert.Contains("[note] new_code was a whole class Inventory; only Remove was taken from it. _stock, StockOf: declared in the file already, left as it is there.", result.Output);
            Assert.Equal(1, context.Stats[AgentStats.EditUnwrapped]);

            // The same with its namespace, and a helper the class does not have yet.
            whole = "namespace Shop\n{\n    public class Inventory\n    {\n" + NewRemove.Replace("StockOf(product) < quantity", "!Has(product, quantity)") + "\n\n    bool Has(string product, int quantity) => StockOf(product) >= quantity;\n    }\n}\n";
            (result, text, _) = await ReplaceIn(Stock, "Remove", whole);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(Fixed.Replace("StockOf(product) < quantity", "!Has(product, quantity)").Replace("- quantity;\n        }\n", "- quantity;\n        }\n\n        bool Has(string product, int quantity) => StockOf(product) >= quantity;\n"), text);
            Assert.EndsWith("only Remove, Has was taken from it.", result.Output);

            (result, text, _) = await ReplaceIn(Stock, "Remove", "class Inventory\n{\n    public int Total() => 1;\n}");
            Assert.True(result.IsError);
            Assert.Contains("new_code is a whole class Inventory without Remove.", result.Output);
            Assert.Equal(Stock, text);
        }

        [Fact]
        public async Task Replace_symbol_leaves_members_that_the_type_has_already()
        {
            var (result, text, _) = await ReplaceIn(Stock, "Inventory.Remove", NewRemove + "\n\n    private int StockOf(string product)\n    {\n        return 0;\n    }");
            Assert.Equal(Fixed, text);
            Assert.Contains("[note] StockOf: declared in the file already, left as it is there. To change it, replace it in a call of its own.", result.Output);

            // Another overload is new, and so is a new name: written as they are.
            var more = NewRemove + "\n\n    public int StockOf(string product, int least) => Math.Max(least, StockOf(product));";
            (result, text, _) = await ReplaceIn(Stock, "Inventory.Remove", more);
            Assert.DoesNotContain("[note]", result.Output);
            Assert.Contains("        public int StockOf(string product, int least) =>", text);

            (result, text, _) = await ReplaceIn(Stock, "Inventory.Count", "public int Products => _stock.Count;");
            Assert.False(result.IsError, result.Output);
            Assert.Contains("        public int Products => _stock.Count;\n", text);
            Assert.DoesNotContain("[note]", result.Output);
        }

        const string Sales = "using System.Collections.Generic;\n\nnamespace Shop\n{\n    public static class Report\n    {\n        public static Line Make(string name)\n        {\n            return new Line();\n        }\n    }\n\n    public class Line\n    {\n        public string Name { get; }\n    }\n}\n";

        [Fact]
        public async Task Replace_symbol_takes_the_constructor_of_the_class_below_too()
        {
            const string constructor = "        public Line(string name)\n        {\n            Name = name;\n        }\n";
            var whole = Sales.Replace("new Line()", "new Line(name)").Replace("Name { get; }\n", "Name { get; }\n" + constructor);
            var (result, text, _) = await ReplaceIn(Sales, "Report.Make", whole);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(whole.Replace("Name { get; }\n", "Name { get; }\n\n"), text);
            Assert.EndsWith("[note] new_code was a whole class Report; only Make was taken from it. Added too, because the new code uses it: the constructor of Line.", result.Output);
        }

        [Fact]
        public async Task Replace_symbol_names_what_it_did_not_take_from_other_types()
        {
            // A property that the class does not have may be a mistake of memory: named, not added. The same for a class the file does not have.
            var whole = Sales.Replace("new Line()", "new Line { Title = name }").Replace("Name { get; }\n", "Name { get; set; }\n        public string Title { get; set; }\n").TrimEnd('\n', '}') + "}\n\n    class Extra { }\n}\n";
            var (result, text, _) = await ReplaceIn(Sales, "Report.Make", whole);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(Sales.Replace("new Line()", "new Line { Title = name }"), text);
            Assert.EndsWith("Not taken from new_code: Line.Name, Line.Title, class Extra (the file has none). To change that as well, make a call of its own for it.", result.Output);

            // Nothing else changes: the error says what the code had besides.
            (result, text, _) = await ReplaceIn(Sales, "Report.Make", Sales.Replace("Name { get; }", "Name { get; set; }"));
            Assert.True(result.IsError);
            Assert.Contains("has exactly this code already", result.Output);
            Assert.Contains("Not taken from new_code: Line.Name.", result.Output);
            Assert.Equal(Sales, text);
        }

        [Fact]
        public async Task Replace_symbol_leaves_the_lines_around_a_declaration_out()
        {
            var (result, text, _) = await ReplaceIn(Stock, "Inventory.Remove", "using System;\n\n" + NewRemove);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(Fixed, text);

            // The class itself, given as a file.
            (result, text, _) = await ReplaceIn(Stock, "Inventory", Fixed);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(Fixed, text);
            Assert.EndsWith("[note] new_code was a whole file; only Inventory was taken from it.", result.Output);
        }

        [Fact]
        public async Task Replace_symbol_keeps_the_using_directives_that_come_with_the_code()
        {
            const string member = "public int Kinds() => _stock.Keys.Count(k => k.Length > 0);";
            var usings = "using System;\nusing System.Linq;\nusing static System.Math;\n\n";
            var (result, text, _) = await ReplaceIn(Stock, "Inventory.Count", usings + member);
            Assert.False(result.IsError, result.Output);
            Assert.Contains("NexaCoder also added what was missing at the top: using System.Linq; using static System.Math;", result.Output);
            Assert.Contains("using System.Linq;\n", text);
            Assert.Contains("        " + member + "\n", text);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "using System;").Cast<System.Text.RegularExpressions.Match>());

            // The same code once more, as a whole file that now has the directive: that is the change.
            var (again, file, _) = await ReplaceIn(Fixed, "Inventory", "using System.Linq;\n" + Fixed);
            Assert.False(again.IsError, again.Output);
            Assert.Contains("using System.Linq;\n", file);
            Assert.Equal(Fixed, file.Replace("using System.Linq;\n", ""));
        }

        [Fact]
        public async Task Replace_symbol_replaces_one_overload_and_keeps_doc_comment()
        {
            using var repo = new TempRepo();
            repo.Write("src/OrderService.cs", Service);
            var ctx = repo.Context();
            await new ReadTool().Run(ctx, new { path = "src/OrderService.cs" });
            var tool = new ReplaceSymbolTool();

            var ambiguous = await tool.Run(ctx, new { path = "src/OrderService.cs", symbol = "OrderService.Submit", new_code = "public bool Submit(int id) => true;" });
            Assert.True(ambiguous.IsError);
            Assert.Contains("line 15", ambiguous.Output);

            var result = await tool.Run(ctx, new
            {
                path = "src/OrderService.cs",
                symbol = "OrderService.Submit",
                line = 17,
                new_code = "public bool Submit(int id)\n{\n    return id > 0 && id < _limit;\n}",
            });

            Assert.False(result.IsError, result.Output);
            var text = repo.Read("src/OrderService.cs");
            Assert.Contains("    /// <summary>Submits an order.</summary>\n    public bool Submit(int id)\n    {\n        return id > 0 && id < _limit;\n    }", text);
            Assert.DoesNotContain("Obsolete", text);
            Assert.Contains("return code.Length > 0;", text);
            Assert.Empty(SyntaxChecker.Errors(text));
        }

        [Fact]
        public void New_errors_ignore_existing_ones()
        {
            var before = "class A { void M() { int x = 1 } }";
            var after = "class A { void M() { int x = 1 } void N( }";
            var errors = SyntaxChecker.NewErrors(before, after);
            Assert.NotEmpty(errors);
            Assert.DoesNotContain(errors, e => e.Id == "CS1002" && e.Column < 34);
        }
    }
}
