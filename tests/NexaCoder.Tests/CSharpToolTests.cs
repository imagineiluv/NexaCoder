using System;
using System.Linq;
using System.Threading.Tasks;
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
