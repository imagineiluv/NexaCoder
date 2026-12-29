using System;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>
    /// Asked for tests of a service, an 8B model set customer.TotalSpent, which only the service can set. "The set accessor is inaccessible" did not tell it
    /// what to call instead: it sent the same line again until its steps were used up.
    /// </summary>
    public class WhoSetsItTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup>{0}</Project>";
        const string Customer = "namespace Shop\n{\n    public class Customer\n    {\n        public Customer(string name, int grade = 0) { Name = name; Grade = grade; }\n        public string Name { get; }\n" +
            "        public int Grade { get; internal set; }\n        public decimal Spent { get; internal set; }\n        public decimal Left => 100m -\n            Spent;\n        public int Visits { get; private set; }\n" +
            "        public void Visit(\n            int times) => Visits += times;\n        public int Never { get; private set; }\n    }\n}\n";
        const string Service = "namespace Shop\n{\n    public class CustomerService\n    {\n        public void RecordPurchase(Customer customer, decimal amount)\n        {\n            customer.Spent += amount;\n            Promote(customer);\n        }\n\n" +
            "        static void Promote(Customer customer)\n        {\n            if (customer.Spent > 10m) customer.Grade = 1;\n        }\n    }\n}\n";

        [Theory]
        [InlineData("customer.Spent = 5m;", "Only code of the project Shop can set Spent. Its value comes from: CustomerService.RecordPurchase(Customer customer, decimal amount). Remove the assignment and use that.")]
        [InlineData("customer.Grade = 1;", "Only code of the project Shop can set Grade. Its value comes from: new Customer(string name, int grade = 0); CustomerService.RecordPurchase(Customer customer, decimal amount). Remove the assignment and use one of them.")]
        [InlineData("customer.Visits = 2;", "Only Customer itself can set Visits. Its value comes from: Customer.Visit(int times). Remove the assignment and use that.")]
        [InlineData("customer.Name = \"Lee\";", "Name has no setter. Its value comes from: new Customer(string name, int grade = 0). Remove the assignment and use that.")]
        [InlineData("customer.Left = 5m;", "Left is worked out from other values (100m - Spent): give it those, not Left itself.")]
        [InlineData("new CustomerService().Promote(customer);", "Only CustomerService itself can call Promote. It is called by: CustomerService.RecordPurchase(Customer customer, decimal amount). Call that here, and leave Promote as it is.")]
        [InlineData("customer.Never = 5;", null)]
        [InlineData("\"abc\".Length = 5;", null)] // not of this repository
        public async Task An_assignment_the_compiler_refuses_comes_with_what_to_call_instead(string code, string? hint)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", string.Format(Project, ""));
            repo.Write("Shop/Customer.cs", Customer);
            repo.Write("Shop/CustomerService.cs", Service);
            repo.Write("Tests/Tests.csproj", string.Format(Project, "<ItemGroup><ProjectReference Include=\"..\\Shop\\Shop.csproj\" /></ItemGroup>"));
            var result = await new WriteTool(new SemanticEditCheck(new SemanticWorkspace())).Run(repo.Context(), new { path = "Tests/T.cs", content = "using Shop;\n\nclass T\n{\n    void Silver()\n    {\n        var customer = new Customer(\"Kim\");\n        " + code + "\n        " + code + "\n    }\n}\n" });

            Assert.Contains("adds compile errors", result.Output);
            if (hint is not null) Assert.Contains("\n    " + hint, result.Output);
            Assert.Equal(hint is null ? -1 : result.Output.IndexOf(hint, StringComparison.Ordinal), hint is null ? result.Output.IndexOf("Its value comes from", StringComparison.Ordinal) : result.Output.LastIndexOf(hint, StringComparison.Ordinal)); // once
        }

        [Theory] // the build sees the project Shop as a DLL, without its internal members
        [InlineData("customer.Spent = 5m;", "CS0200", "line 8: Only code of the project Shop can set Spent. Its value comes from: CustomerService.RecordPurchase(")]
        [InlineData("customer.Spent = 5m;", "CS0272", "line 8: Only code of the project Shop can set Spent. Its value comes from: CustomerService.RecordPurchase(")]
        [InlineData("new CustomerService().Raise(customer);", "CS1061", "line 8: Only code of the project Shop can call Raise. It is called by: CustomerService.RecordPurchase(")]
        [InlineData("customer.Spent = 5m;", "CS1061", null)]
        public async Task A_build_names_the_same_error_differently(string code, string ofBuild, string? hint)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", string.Format(Project, ""));
            repo.Write("Shop/Customer.cs", Customer);
            repo.Write("Shop/CustomerService.cs", Service.Replace("static void Promote", "internal void Raise").Replace("Promote(", "Raise("));
            repo.Write("Tests/Tests.csproj", string.Format(Project, "<ItemGroup><ProjectReference Include=\"..\\Shop\\Shop.csproj\" /></ItemGroup>"));
            repo.Write("Tests/T.cs", "using Shop;\n\nclass T\n{\n    void Silver()\n    {\n        var customer = new Customer(\"Kim\");\n        " + code + "\n    }\n}\n");
            var context = repo.Context();
            var hints = await new SemanticEditCheck(new SemanticWorkspace()).HintsAsync(context.Root, context.Walker, repo.Path_("Tests/T.cs"), new[] { (8, ofBuild) }, CancellationToken.None);
            if (hint is null) Assert.Null(hints);
            else Assert.StartsWith(hint, hints);
        }
    }

    /// <summary>
    /// A cancelled order had to change the due date of its customer to the one of the oldest order left. An 8B model wrote customer.Orders, which is not there,
    /// until its steps were used up. The class had _invoices.Unpaid(customerId) all the time.
    /// </summary>
    public class FoundFromHereTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup>{0}</Project>";
        const string Data = "using System.Collections.Generic;\n\nnamespace Shop.Data\n{\n    public class Customer { public string Id { get; set; } = \"\"; }\n    public class Order { }\n    public class Invoice { }\n\n" +
            "    public class Orders\n    {\n        public IEnumerable<Order> Of(string customerId) => new Order[0];\n        public bool Any(string customerId) => false;\n    }\n\n" +
            "    public class Invoices\n    {\n        public List<Invoice> Unpaid(string customerId) => new();\n        public Invoice? ForOrder(string orderId) => null;\n        public void Drop(Customer customer) { }\n        List<Invoice> Old(Customer customer) => new();\n    }\n}\n";
        const string Refunds = "using Shop.Data;\n\nnamespace Shop\n{\n    class Refunds\n    {\n        readonly Invoices _invoices = new();\n\n        void Cancel(Customer customer)\n        {\n            // here\n        }\n    }\n}\n";
        const string Here = " What can be called here with a Customer: _invoices.Unpaid(string customerId) -> List<Invoice>.";

        [Theory] // the date by which an order has to be paid is in its invoice
        [InlineData("order.DueDate", " DueDate is a property of Invoice (Data.cs), not of Order. An Order has InvoiceId: get the Invoice with it.")]
        [InlineData("order.Reason", " Reason is a property of Return (Data.cs), not of Order. A Return has OrderId: look for the Return of the Order with it.")]
        [InlineData("order.Color", " Color is a property of Box (Data.cs), not of Order.")]
        [InlineData("order.Name", "")] // too many have it
        [InlineData("order.Weight", "")]
        [InlineData("order.Secret", "")]
        public async Task A_property_of_another_type_comes_with_the_way_to_it(string code, string hint)
        {
            using var repo = new TempRepo();
            repo.Write("Shop.csproj", string.Format(Project, ""));
            repo.Write("Data.cs", "class Order { public string Id { get; } = \"\"; public string? InvoiceId { get; set; } }\nclass Invoice { public System.DateTime DueDate { get; set; } string Secret { get; } = \"\"; }\n" +
                "class Return { public string OrderId { get; } = \"\"; public string Reason { get; } = \"\"; }\nclass Box { public int Color { get; } }\n" +
                "class A { public string Name { get; } = \"\"; }\nclass B { public string Name { get; } = \"\"; }\nclass C { public string Name { get; } = \"\"; }\nclass D { public string Name { get; } = \"\"; }\n");
            var result = await new WriteTool(new SemanticEditCheck(new SemanticWorkspace())).Run(repo.Context(), new { path = "Bills.cs", content = "class Bills\n{\n    object Of(Order order) => " + code + ";\n}\n" });

            Assert.Contains("Order (Data.cs) has: string Id; string? InvoiceId." + hint, result.Output);
            if (hint.Length == 0) Assert.DoesNotContain("is a property of", result.Output);
        }

        [Theory]
        [InlineData("_ = customer.Orders;", "Customer (Data.cs) has: string Id." + Here + " Orders of a Customer come from Orders.Of(string customerId) -> IEnumerable<Order>, which this code does not have yet.")]
        [InlineData("_ = customer.Payments;", "Customer (Data.cs) has: string Id." + Here)]
        [InlineData("_ = customer.Idd;", "Did you mean Id? Customer (Data.cs) has: string Id.")] // a slip: nothing else is meant
        [InlineData("_ = _invoices.Total;", "Invoices (Data.cs) has: List<Invoice> Unpaid(string customerId); Invoice? ForOrder(string orderId); void Drop(Customer customer).")]
        public async Task A_member_that_is_not_there_comes_with_what_gives_it(string code, string hint)
        {
            using var repo = new TempRepo();
            repo.Write("Data/Data.csproj", string.Format(Project, ""));
            repo.Write("Data/Data.cs", Data);
            repo.Write("Shop/Shop.csproj", string.Format(Project, "<ItemGroup><ProjectReference Include=\"..\\Data\\Data.csproj\" /></ItemGroup>"));
            var result = await new WriteTool(new SemanticEditCheck(new SemanticWorkspace())).Run(repo.Context(), new { path = "Shop/Refunds.cs", content = Refunds.Replace("// here", code) });
            Assert.EndsWith("\n    " + hint, result.Output.Split(new[] { "\n\n[" }, System.StringSplitOptions.None)[0].TrimEnd());
        }
    }
}
