using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Code that was to be removed and is a comment now.</summary>
    public class LeftInCommentsTests
    {
        const string Before = "class A\n{\n    // old remark\n    int Twice(int n)\n    {\n        return n * 2;\n    }\n\n    int One() { return 1; }\n}\n";

        [Theory]
        [InlineData("class A\n{\n    // old remark\n    //int Twice(int n)\n    //{\n    //    return n * 2;\n    //}\n\n    int One() { return 1; }\n}\n", "4,6")]
        [InlineData("class A\n{\n    // old remark\n    int One() { return 1; }\n}\n", "")] // deleted
        [InlineData("class A\n{\n    // old remark\n    // int Twice(int n)\n    int Twice(int n)\n    {\n        // return n * 2;\n        return n * 2;\n    }\n\n    int One() { return 1; }\n}\n", "")] // still there as code
        [InlineData("class A\n{\n    // old remark\n    // doubles the number\n    int Twice(int n) => n * 2;\n\n    int One() { return 1; }\n}\n", "")]
        public void Finds_lines_that_were_code(string after, string expected) =>
            Assert.Equal(expected, string.Join(",", LeftInComments.Lines(Before, after)));

        [Theory]
        [InlineData("Twice는 이제 쓰지 않으니 없애 주세요.", true)]
        [InlineData("Twice를 주석 처리해 주세요.", false)]
        [InlineData("Comment out Twice.", false)]
        public async Task The_review_says_that_the_old_code_is_still_there_as_comments(string request, bool found)
        {
            using var repo = new TempRepo();
            repo.Write("A.cs", Before);
            var config = new NexaConfig();
            var llm = new ScriptedLlm().ThenCall("read", new { path = "A.cs" })
                .ThenCall("edit", new
                {
                    path = "A.cs",
                    old_string = "    int Twice(int n)\n    {\n        return n * 2;\n    }\n",
                    new_string = "    //int Twice(int n)\n    //{\n    //    return n * 2;\n    //}\n",
                })
                .ThenAnswer("Removed.").ThenAnswer("OK").ThenAnswer("OK").ThenAnswer("OK");
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            var review = llm.Requests.SelectMany(r => r.Messages).FirstOrDefault(m => m.Content?.StartsWith("[review]") == true)?.Content ?? "";
            Assert.Equal(found, review.Contains("A.cs still has 2 lines of the code it had before, as comments (lines 4-6)."));
            Assert.Equal(found ? 1 : 0, agent.Context.Stats[AgentStats.ReviewCommentedOut]);
        }
    }
}
