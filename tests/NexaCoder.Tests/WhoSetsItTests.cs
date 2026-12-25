using System;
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
    }
}
