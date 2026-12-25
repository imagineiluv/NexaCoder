using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Editing;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An edit with a line that the model remembers wrongly and does not want to change.</summary>
    public class FileLinesTests
    {
        const string Refund =
            "public class Refunds\n{\n    public void Cancel(Invoice invoice)\n    {\n        if (!invoice.PaidWith.StartsWith(\"CREDIT-\", StringComparison.Ordinal)) return;\n" +
            "        var customer = _customers.Get(invoice.CustomerId);\n        customer.Outstanding -= invoice.Total;\n        if (customer.Outstanding <= 0) customer.Oldest = null;\n" +
            "        _customers.Save(customer);\n    }\n}\n";

        const string Wrong = "        if (!invoice.PaidWith.StartsWith(\"CREDIT-\")) return;\n";
        const string Rest = "        var customer = _customers.Get(invoice.CustomerId);\n        customer.Outstanding -= invoice.Total;\n";
        const string Last = "        if (customer.Outstanding <= 0) customer.Oldest = null;\n";
        const string Better = "        customer.Oldest = _invoices.OldestOf(customer.Id);\n";

        static async Task<(ToolResult Result, ToolContext Context)> EditAsync(TempRepo repo, string old, string code)
        {
            repo.Write("Refunds.cs", Refund);
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Refunds.cs" });
            return (await new EditTool().Run(context, new { path = "Refunds.cs", old_string = old, new_string = code }), context);
        }

        [Fact]
        public async Task The_line_of_the_file_stays_and_the_rest_is_changed()
        {
            using var repo = new TempRepo();
            var (result, context) = await EditAsync(repo, Wrong + Rest + Last, Wrong + Rest + Better);
            Assert.False(result.IsError, result.Output);
            Assert.EndsWith("\n[note] old_string was not the code of Refunds.cs to the letter, and new_string had the same difference: line 5 is " +
                            "`if (!invoice.PaidWith.StartsWith(\"CREDIT-\", StringComparison.Ordinal)) return;`, not `if (!invoice.PaidWith.StartsWith(\"CREDIT-\")) return;`. " +
                            "That line stays as it is in the file, and the rest of the edit was made. To change it, send another edit.", result.Output);
            Assert.Equal(Refund.Replace(Last, Better), repo.Read("Refunds.cs"));
            Assert.Equal(1, context.Stats[AgentStats.EditFileLines]);
            Assert.Equal(0, context.Stats[AgentStats.EditNotFound]);
        }

        [Fact]
        public async Task Code_can_be_added_after_a_method_that_is_not_remembered_to_the_letter()
        {
            const string method = "    public void Cancel(Invoice invoice)\n    {\n" + Wrong + Rest + Last + "        _customers.Save(customer);\n    }\n";
            const string added = "\n    public void Close(Invoice invoice)\n    {\n" + Wrong + "        Close();\n    }\n"; // the same line once more, in new code: that is not touched
            using var repo = new TempRepo();
            var (result, _) = await EditAsync(repo, method, method + added);
            Assert.False(result.IsError, result.Output);
            Assert.Equal(Refund.Replace("(customer);\n    }\n", "(customer);\n    }\n" + added), repo.Read("Refunds.cs"));
        }

        [Theory]
        [InlineData(Wrong + Rest + Last, Rest + Better)] // the line is to go
        [InlineData(Wrong + Rest + Last, "        if (invoice.PaidWith is null) return;\n" + Rest + Last)] // it is to be another one
        [InlineData(Wrong + Rest + Last, Wrong + Rest + Wrong + Rest + Better)] // which of the two?
        [InlineData("        if (invoice.Total == 0) return;\n" + Rest + Last, "        if (invoice.Total == 0) return;\n" + Rest + Better)] // no line like this
        [InlineData(Wrong + "        var customer = invoice.Customer;\n" + Last, Wrong + "        var customer = invoice.Customer;\n" + Better)] // too many
        [InlineData(Wrong + "    {\n    }\n", Wrong + "    {\n        Log();\n    }\n")]
        public async Task Otherwise_the_edit_fails_as_before(string old, string code)
        {
            using var repo = new TempRepo();
            var (result, context) = await EditAsync(repo, old, code);
            Assert.True(result.IsError, result.Output);
            Assert.Contains("old_string was not found", result.Output);
            Assert.Equal(Refund, repo.Read("Refunds.cs"));
            Assert.Equal(1, context.Stats[AgentStats.EditNotFound]);
        }

        [Fact]
        public void Two_places_that_are_equally_close_are_not_decided()
        {
            const string block = "    int A()\n    {\n        var total = Sum(1);\n        Log(total);\n        return total;\n    }\n";
            var twice = block + "\n" + block.Replace("Sum(1)", "Sum(2)");
            var call = block.Replace("Sum(1)", "Sum(3)");
            Assert.Null(FileLines.Correct(twice, call, call.Replace("Log(total);", "Log(total + 1);")));
            Assert.NotNull(FileLines.Correct(block, call, call.Replace("Log(total);", "Log(total + 1);")));
        }

        [Fact]
        public async Task The_error_shows_the_test_that_was_meant_and_not_the_first_one()
        {
            const string first = "    [Fact]\n    public void One()\n    {\n        Assert.Equal(1, Shelf.Count());\n    }\n";
            const string second = "    [Fact]\n    public void Two()\n    {\n        var shelf = Shelf.With(\"Pen\", \"Note\");\n        Assert.Equal(2, shelf.Count());\n    }\n";
            using var repo = new TempRepo();
            repo.Write("ShelfTests.cs", "public class ShelfTests\n{\n" + first + "\n" + second + "}\n");
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "ShelfTests.cs" });
            var result = await new EditTool().Run(context, new { path = "ShelfTests.cs", old_string = second.Replace("Shelf.With", "new Shelf"), new_string = second.Replace("Shelf.With(\"Pen\", \"Note\")", "Shelf.Empty") });
            Assert.True(result.IsError);
            Assert.Contains("The most similar text starts at line 9:", result.Output);
        }
    }
}
