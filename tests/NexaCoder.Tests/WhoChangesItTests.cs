using System;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>For a bug: who sets the value that a condition depends on, and where else a value is set that an edit changes.</summary>
    public class WhoChangesItTests
    {
        const string Bug = "주문을 취소해도 한도가 0으로 계산되는 버그가 있습니다. 원인을 찾아 고쳐 주세요.";
        const string Policy =
            "public class Policy\n{\n    public decimal LimitFor(Customer customer, Invoice invoice)\n    {\n        if (customer.Due is { } due && due < Now) return 0;\n" +
            "        if (invoice.State == InvoiceState.Paid) return customer.Limit;\n        return customer.Open + invoice.Total <= 10 ? 1 : 2;\n    }\n}\n";

        const string Gateway = "public class Gateway\n{\n    void Charge(Customer customer, Invoice invoice)\n    {\n        customer.Open += invoice.Total;\n        customer.Due ??= invoice.Date;\n    }\n}\n";

        static ToolContext Open(TempRepo repo, string request = Bug, string connected = "on")
        {
            repo.Write("src/Customer.cs", "public class Customer\n{\n    public System.DateTime? Due { get; set; }\n    public decimal Open { get; set; }\n    public decimal Limit { get; set; }\n}\n");
            repo.Write("src/Invoice.cs", "public class Invoice\n{\n    public bool Paid { get; set; }\n    public int State { get; set; }\n    public decimal Total { get; }\n    public System.DateTime Date { get; }\n}\npublic enum InvoiceState { Paid }\n");
            repo.Write("src/Policy.cs", Policy);
            repo.Write("src/Gateway.cs", Gateway);
            repo.Write("src/Refund.cs", "public class Refund\n{\n    void Cancel(Customer customer, Invoice invoice)\n    {\n        invoice.Paid = false;\n        if (customer.Open <= 0) customer.Due = null;\n    }\n}\n");
            repo.Write("tests/PolicyTests.cs", "public class PolicyTests\n{\n    void Sets(Customer customer) { customer.Due = null; }\n}\n");
            var context = repo.Context();
            context.Request = request;
            context.Config.Agent.ConnectedCode = connected;
            return context;
        }

        static async Task<string> Connected(ToolContext context, string path, int? offset = null)
        {
            await new ReadTool(new SymbolIndex()).Run(context, new { path });
            var output = (await new ReadTool(new SymbolIndex()).Run(context, new { path, offset })).Output;
            int at = output.IndexOf("[connected code", StringComparison.Ordinal);
            return at < 0 ? "" : output.Substring(output.IndexOf('\n', at) + 1);
        }

        [Fact]
        public async Task A_file_with_a_condition_names_who_sets_its_value()
        {
            using var repo = new TempRepo();
            var context = Open(repo);

            // Not Paid, which is one of the enum here, nor Limit and State, which nobody sets, nor Total: it decides, and nobody can set it.
            const string due = "- Due, which line 5 depends on, is set in Gateway.Charge (src/Gateway.cs:6), Refund.Cancel (src/Refund.cs:6)";
            const string open = "- Open, which line 7 depends on, is set in Gateway.Charge (src/Gateway.cs:5)";
            Assert.Equal(due + "\n" + open, await Connected(context, "src/Policy.cs"));
            Assert.Equal(open, await Connected(context, "src/Policy.cs", offset: 7));
            Assert.Equal(due.Replace(", which line 5 depends on,", "") + "\n" + open.Replace(", which line 7 depends on,", ""), await Connected(context, "src/Customer.cs"));

            context.Request = "고객 등급별 한도를 추가해 주세요.";
            Assert.Equal("", await Connected(context, "src/Policy.cs"));
        }

        [Fact]
        public async Task A_value_that_is_set_all_over_the_code_is_left_out()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            for (int i = 0; i < 3; i++) repo.Write($"src/Import{i}.cs", $"public class Import{i}\n{{\n    void Run(Customer customer) {{ customer.Due = null; }}\n}}\n");
            Assert.StartsWith("- Open, which line 7 depends on,", await Connected(context, "src/Policy.cs"));
        }

        [Theory]
        [InlineData(Bug, "on", "customer.Due ??= invoice.Date;", "customer.Due = invoice.Date;", true)]
        [InlineData(Bug, "off", "customer.Due ??= invoice.Date;", "customer.Due = invoice.Date;", false)]
        [InlineData("외상 주문에 결제일을 추가해 주세요.", "on", "customer.Due ??= invoice.Date;", "customer.Due = invoice.Date;", false)]
        [InlineData(Bug, "on", "customer.Open += invoice.Total;", "customer.Open -= invoice.Total;", false)] // set only here
        [InlineData(Bug, "on", "void Charge(", "public void Charge(", false)] // no such statement is changed
        [InlineData(Bug, "on", "        customer.Due ??= invoice.Date;\n", "", true)]
        public async Task An_edit_names_where_else_the_value_is_set(string request, string connected, string old, string code, bool said)
        {
            using var repo = new TempRepo();
            var context = Open(repo, request, connected);
            var index = new SymbolIndex();
            await new ReadTool(index).Run(context, new { path = "src/Gateway.cs" });
            var result = await new EditTool(null, index).Run(context, new { path = "src/Gateway.cs", old_string = old, new_string = code });
            Assert.False(result.IsError, result.Output);
            const string note = "\n[note] Due is also set in Refund.Cancel (src/Refund.cs:6), and you have not read that yet. The cause can be there: read it before you go on.";
            Assert.Equal(said, result.Output.EndsWith(note, StringComparison.Ordinal));
            Assert.Equal(said ? 1 : 0, context.Stats[AgentStats.EditSetElsewhere]);
        }

        [Fact]
        public async Task A_place_that_was_read_is_not_named()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            var index = new SymbolIndex();
            foreach (var path in new[] { "src/Gateway.cs", "src/Refund.cs" }) await new ReadTool(index).Run(context, new { path });
            var code = "    void Charge(Customer customer, Invoice invoice)\n    {\n        customer.Open += invoice.Total;\n        customer.Due = invoice.Date;\n    }";
            var result = await new ReplaceSymbolTool(null, index).Run(context, new { path = "src/Gateway.cs", symbol = "Gateway.Charge", new_code = code });
            Assert.False(result.IsError, result.Output);
            Assert.DoesNotContain("also set in", result.Output);

            context.Tracker.Forget(repo.Path_("src/Refund.cs"));
            result = await new ReplaceSymbolTool(null, index).Run(context, new { path = "src/Gateway.cs", symbol = "Gateway.Charge", new_code = code.Replace("customer.Due =", "customer.Due ??=") });
            Assert.Contains("Due is also set in Refund.Cancel (src/Refund.cs:6)", result.Output);
        }
    }
}
