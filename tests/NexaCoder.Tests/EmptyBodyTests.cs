using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"() =&gt; { /* Save logic */ }": it compiles, and the button does nothing.</summary>
    public class EmptyBodyTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Command = "namespace Desk { public class Command { public Command(System.Action run) { } } }\n";
        const string Model = "namespace Desk { public class Orders { public Command Save { get; } public Orders() { Save = new Command(Store); } void Store() { System.Console.WriteLine(); } } }\n";

        static string File(string body, string members = "") =>
            "namespace Desk\n{\n    public class Buttons\n    {\n        public Command Save { get; set; }\n        public Buttons()\n        {\n            " + body + "\n        }\n        " + members + "\n    }\n}\n";

        static async Task<string?> In(string text, string before = "", bool withModel = false)
        {
            using var repo = new TempRepo();
            repo.Write("Desk.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Command.cs", Command);
            if (withModel) repo.Write("Orders.cs", Model);
            repo.Write("Buttons.cs", text);
            return await Check.EmptyBodyAsync(repo.Root, repo.Context().Walker, repo.Path_("Buttons.cs"), before, CancellationToken.None);
        }

        const string End = " Write the code that the comment stands for, or take the empty part out.";

        [Theory]
        [InlineData("Save = new Command(() => { /* Save logic */ });", "", "line 8: Save does nothing, there is only the comment \"Save logic\".")]
        [InlineData("Save = new Command(() =>\n            {\n                // 저장 처리\n            });", "", "line 9: Save does nothing, there is only the comment \"저장 처리\".")]
        [InlineData("Load();", "void Load()\n        {\n            // Load the orders\n        }", "line 11: this body does nothing, there is only the comment \"Load the orders\".")]
        public async Task A_body_with_only_a_comment_is_named(string body, string members, string told) => Assert.Equal("code that does nothing: " + told + End, await In(File(body, members)));

        [Fact]
        public async Task And_the_class_that_does_the_work_already() => Assert.Equal(
            "code that does nothing: line 8: Save does nothing, there is only the comment \"Save logic\". Orders.Save is there already and does the work: use that one, and take this out." + End,
            await In(File("Save = new Command(() => { /* Save logic */ });"), withModel: true));

        [Theory]
        [InlineData("Save = new Command(() => { });", "")] // no comment: the author knows
        [InlineData("Save = new Command(() => { /* nothing to do */ });", "")]
        [InlineData("Save = new Command(() => { /* 할 일이 없음 */ });", "")]
        [InlineData("try { System.Console.WriteLine(); } catch (System.Exception) { /* log it */ }", "")] // a catch, not a body of its own
        [InlineData("Save = new Command(() => { /* save */ System.Console.WriteLine(); });", "")]
        public async Task What_is_empty_on_purpose_is_not(string body, string members) => Assert.Null(await In(File(body, members)));

        [Fact]
        public async Task Nor_what_was_so_before()
        {
            var text = File("Save = new Command(() => { /* Save logic */ });");
            Assert.Null(await In(text, before: text.Replace("public Command Save", "public Command Save2")));
        }
    }
}
