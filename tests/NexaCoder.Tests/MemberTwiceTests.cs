using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"Type 'OrderForm' already defines a member called 'InitializeComponent'": where the other one is, and which of them has no code.</summary>
    public class MemberTwiceTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Real = "namespace Shop\n{\n    partial class OrderForm\n    {\n        int _made;\n\n        void InitializeComponent()\n        {\n            _made = 1;\n        }\n    }\n}\n";
        const string Empty = "namespace Shop\n{\n    public partial class OrderForm\n    {\n        public OrderForm()\n        {\n            InitializeComponent();\n        }\n\n        void InitializeComponent()\n        {\n            // made by the designer\n        }\n    }\n}\n";

        static async Task<string> Written(string first, string firstCode, string second, string secondCode)
        {
            using var repo = new TempRepo();
            repo.Write("Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write(first, firstCode);
            var result = await new WriteTool(Check).ExecuteAsync(new ToolArgs(new JsonObject { ["path"] = second, ["content"] = secondCode }), repo.Context(), CancellationToken.None);
            Assert.False(result.IsError, result.Output);
            return result.Output;
        }

        static void Has(string told, string output) => Assert.True(output.Contains(told), output);

        [Fact]
        public async Task The_empty_one_in_the_other_file_is_named() =>
            Has("InitializeComponent is also declared in OrderForm.cs, lines 10-13, with no code in it: take that one out there, and keep the one here.", await Written("OrderForm.cs", Empty, "OrderForm.Designer.cs", Real));

        [Fact]
        public async Task The_empty_one_that_was_just_written_goes()
        {
            var output = await Written("OrderForm.Designer.cs", Real, "OrderForm.cs", Empty);
            // The compiler puts CS0111 into the file it reads last, the designer file. Here only the call is an error: CS0121.
            Has("InitializeComponent is declared twice: in lines 10-13 of this file, and in OrderForm.Designer.cs, lines 7-10. Take the one in lines 10-13 of this file out: there is no code in it.", output);
        }

        [Theory]
        [InlineData("void Pay() { _paid = 1; } void Pay() { _paid = 2; }", "Pay is also declared in line 5 of this file: keep one of them, and take the other out.")]
        [InlineData("public Order(int id) { _paid = id; } public Order(int number) { _paid = number; }", "The constructor of Order is also declared in line 5 of this file: keep one")]
        [InlineData("int Total => 1; decimal Total { get; set; }", "Total is also declared in line 5 of this file")]
        [InlineData("string _paid;", "_paid is also declared in Part.cs, line 5: keep one of them")]
        public async Task Two_with_code_are_both_named(string code, string told) =>
            Has(told, await Written("Part.cs", "namespace Shop\n{\n    public partial class Order\n    {\n        int _paid;\n    }\n}\n", "Rest.cs", "namespace Shop\n{\n    public partial class Order\n    {\n        " + code + "\n    }\n}\n"));

        [Fact]
        public async Task A_call_that_fits_two_different_methods_is_not_a_member_twice()
        {
            var output = await Written("Part.cs", "namespace Shop { class A { } }\n", "Order.cs", "namespace Shop\n{\n    public class Order\n    {\n        void To(string text) { } void To(int[] all) { }\n        void Go() => To(null);\n    }\n}\n");
            Has("CS0121", output);
            Assert.DoesNotContain("declared twice", output);
        }
    }
}
