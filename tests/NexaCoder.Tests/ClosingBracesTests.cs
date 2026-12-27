using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    public class ClosingBracesTests
    {
        const string Good = "using System;\n\nnamespace Shop\n{\n    public sealed class Policy\n    {\n        public int Fee(bool far)\n        {\n            if (far)\n            {\n                return 5;\n            }\n\n            return 0;\n        }\n    }\n}\n";

        [Theory]
        [InlineData("}\n", "", "the last } was missing and is added")]
        [InlineData("    }\n}\n", "", "the last 2 } were missing and are added")]
        [InlineData("    }\n}\n", "    }\n}\n}\n", "it had one } too many at its end, which is taken away")]
        [InlineData("    }\n}\n", "    }\n}\n    }\n}", "it had 2 } too many at its end, which are taken away")]
        public void The_end_of_a_file_is_put_right(string end, string instead, string what)
        {
            Assert.EndsWith(end, Good);
            Assert.Equal((Good, what), ClosingBraces.Repair(Good.Substring(0, Good.Length - end.Length) + instead));
            var windows = Good.Replace("\n", "\r\n");
            Assert.Equal((windows, what), ClosingBraces.Repair((Good.Substring(0, Good.Length - end.Length) + instead).Replace("\n", "\r\n")));
        }

        [Fact]
        public void Nothing_is_done_when_something_else_can_be_meant()
        {
            Assert.Null(ClosingBraces.Repair(Good));
            Assert.Null(ClosingBraces.Repair(Good.Replace("return 0;", "return 0").Replace("    }\n}\n", "    }\n"))); // another error too
            Assert.Null(ClosingBraces.Repair("class A\n{\n    void B()\n    {\n        C(\n"));
            Assert.Null(ClosingBraces.Repair(Good.Replace("        }\n    }\n}\n", ""))); // cut off after a statement: the rest of the method may be missing

            // The brace of the if is missing: one more at the end would compile, with the last return inside the if.
            var inside = Good.Replace("                return 5;\n            }\n", "                return 5;\n");
            Assert.Null(ClosingBraces.Repair(inside));
            Assert.Equal("The block that begins at line 9, `if (far)`, is not closed: the } at line 14 stands further left.", ClosingBraces.Where(inside));

            // A class that is not closed before the next one.
            var two = Good.Replace("    }\n}\n", "\n    public sealed class Other\n    {\n    }\n}\n");
            Assert.Null(ClosingBraces.Repair(two));
            Assert.Equal("The block that begins at line 5, `public sealed class Policy`, is not closed: the } at line 20 stands further left.", ClosingBraces.Where(two));

            var spare = Good.Replace("                return 5;\n            }\n", "                return 5;\n            }\n            }\n");
            Assert.Null(ClosingBraces.Repair(spare));
            Assert.Equal("The } at line 13 closes the block of line 7, `public int Fee(bool far)`, too early: there is one } too many before it or here.", ClosingBraces.Where(spare));
        }

        [Fact]
        public async Task A_new_file_and_a_changed_one_are_written_with_the_right_end()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            var short1 = Good.Substring(0, Good.Length - 2);
            var created = await new WriteTool().Run(context, new { path = "Policy.cs", content = short1 });
            Assert.False(created.IsError, created.Output);
            Assert.Contains("NexaCoder also put the end of the file right: the last } was missing and is added.", created.Output);
            Assert.Equal(Good, repo.Read("Policy.cs").Replace("\r\n", "\n"));

            await new ReadTool().Run(context, new { path = "Policy.cs" });
            var edited = await new EditTool().Run(context, new { path = "Policy.cs", old_string = "            return 0;\n        }\n    }\n}\n", new_string = "            return 1;\n        }\n    }\n" });
            Assert.False(edited.IsError, edited.Output);
            Assert.Contains("the last } was missing and is added", edited.Output);
            Assert.Equal(Good.Replace("return 0;", "return 1;"), repo.Read("Policy.cs").Replace("\r\n", "\n"));
            Assert.Equal(2, context.Stats[AgentStats.EditBraces]);

            await new ReadTool().Run(context, new { path = "Policy.cs" });
            var nothing = await new EditTool().Run(context, new { path = "Policy.cs", old_string = "    }\n}\n", new_string = "    }\n" });
            Assert.True(nothing.IsError);
            Assert.Contains("Apart from the braces at its end, which are right in the file, the change would leave Policy.cs as it is", nothing.Output);
        }

        [Fact]
        public async Task The_refusal_says_which_block_is_open()
        {
            using var repo = new TempRepo();
            var result = await new WriteTool().Run(repo.Context(), new { path = "Policy.cs", content = Good.Replace("                return 5;\n            }\n", "                return 5;\n") });
            Assert.True(result.IsError);
            Assert.Contains("The block that begins at line 9, `if (far)`, is not closed: the } at line 14 stands further left.\nLook for a brace", result.Output);
        }
    }
}
