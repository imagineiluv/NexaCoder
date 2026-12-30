using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>$"{order.Customer}" gives "Shop.Customer" when Customer has no ToString().</summary>
    public class ObjectAsTextTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Types =
            "using System;\nusing System.Collections.Generic;\nusing System.IO;\nusing System.Text;\n\nnamespace Shop\n{\n    public class Customer { public string City { get; set; } public string Name { get; set; } }\n" +
            "    public class Money { public decimal Value; public override string ToString() => Value + \" EUR\"; }\n    public class Euro : Money { }\n    public struct Point { public int X; }\n" +
            "    public record Item(string Code);\n    public enum Grade { Basic }\n    public abstract class Shape { }\n" +
            "    public class Order { public Customer Customer; public Money Total; public Euro Tax; public Point At; public Item Item; public Grade Grade; public Shape Shape; public Grade? Old;\n" +
            "        public List<string> Lines; public string[] Tags; public int Count; public DateTime Day; public object Any; public Exception Error; }\n}\n";

        static string File(string code) => "using System;\nusing System.IO;\nusing System.Text;\n\nnamespace Shop\n{\n    class Export\n    {\n        void Write(Order o, StringBuilder sb, TextWriter to)\n        {\n            " + code + "\n        }\n    }\n}\n";

        static void Project(TempRepo repo)
        {
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Shop/Types.cs", Types);
        }

        static async Task<(string Output, ToolContext Context)> Edit(string before, string after)
        {
            using var repo = new TempRepo();
            Project(repo);
            repo.Write("Shop/Export.cs", File(before));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Shop/Export.cs" });
            return ((await new EditTool(Check).Run(context, new { path = "Shop/Export.cs", old_string = before, new_string = after })).Output, context);
        }

        [Theory]
        [InlineData("sb.AppendLine($\"{o.Customer},{o.Count}\");", "o.Customer is written as \"Shop.Customer\", the name of its type: Customer has no ToString(). Write what is meant, such as o.Customer.Name.")]
        [InlineData("var s = \"To \" + o.Customer;", "o.Customer is written as \"Shop.Customer\"")]
        [InlineData("var s = o.Customer.ToString();", "o.Customer is written as \"Shop.Customer\"")]
        [InlineData("sb.Append(o.Customer).Append(',');", "o.Customer is written as \"Shop.Customer\"")]
        [InlineData("to.WriteLine(\"{0};{1}\", o.Count, o.Customer);", "o.Customer is written as \"Shop.Customer\"")]
        [InlineData("var s = string.Join(\",\", o.Customer, o.Count);", "o.Customer is written as \"Shop.Customer\"")]
        [InlineData("var s = $\"{o.At}\";", "o.At is written as \"Shop.Point\", the name of its type: Point has no ToString(). Write the values of it that are meant.")]
        [InlineData("var s = $\"{o.Lines}\";", "o.Lines is written as \"System.Collections.Generic.List`1[...]\", the name of its type. Write its items: string.Join(\", \", o.Lines).")]
        [InlineData("var s = $\"{o.Tags}\";", "o.Tags is written as \"System.String[]\", the name of its type. Write its items")]
        public async Task It_is_named_right_after_the_edit(string code, string expected)
        {
            var (output, context) = await Edit("int x = 0;", code);
            Assert.Contains("WARNING: line 11: " + expected, output);
            Assert.Equal(1, context.Stats[AgentStats.EditObjectAsText]);
        }

        [Theory]
        [InlineData("var s = $\"{o.Total} {o.Tax} {o.Item} {o.Grade} {o.Old} {o.Count} {o.Day:d} {o.Customer.Name}\";")]
        [InlineData("var s = $\"{o.Any} {o.Shape} {o.Error}\";")] // only the real type can tell
        [InlineData("var s = string.Join(\",\", o.Lines) + string.Join(\",\", o.Tags) + string.Concat(o.Tags);")]
        [InlineData("sb.Append(o.Count).Append(o.Total); to.Write(\"a\".ToCharArray());")]
        [InlineData("var c = o.Customer; if (o.Lines.Contains(c.Name)) o.Lines.Add(c.Name);")]
        [InlineData("var s = $\"{(o.Count, o.Day)} {new { o.Count }}\";")]
        public async Task What_has_a_text_is_not(string code)
        {
            var (output, _) = await Edit("int x = 0;", code);
            Assert.DoesNotContain("is written as", output);
            Assert.DoesNotContain("compile errors", output);
        }

        [Fact]
        public async Task What_was_there_before_is_left_alone() =>
            Assert.DoesNotContain("is written as", (await Edit("var s = $\"{o.Customer}\";", "var s = $\"{o.Customer}\"; int n = 1;")).Output);

        [Fact]
        public async Task The_review_names_what_is_left()
        {
            using var repo = new TempRepo();
            Project(repo);
            repo.Write("Shop/Export.cs", File("sb.Append($\"{o.Customer}\");"));
            repo.Write("Shop/Old.cs", File("sb.Append($\"{o.Customer}\");").Replace("class Export", "class Old"));
            repo.Write("before.txt", File("sb.Append($\"{o.Customer}\");"));
            var context = repo.Context();
            var files = new[] { new ChangedFile(repo.Path_("Shop/Export.cs"), null, new[] { 1 }), new ChangedFile(repo.Path_("Shop/Old.cs"), repo.Path_("before.txt"), new[] { 1 }) };

            Assert.Equal("Shop/Export.cs, line 11: o.Customer is written as \"Shop.Customer\", the name of its type: Customer has no ToString(). Write what is meant, such as o.Customer.Name.",
                await Check.ObjectsAsTextAsync(context, files, CancellationToken.None));
        }
    }
}
