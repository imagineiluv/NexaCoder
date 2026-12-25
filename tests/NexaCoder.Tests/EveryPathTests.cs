using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>"Not all code paths return a value" comes with the path, and an error that an edit did not solve is said again.</summary>
    public class EveryPathTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>";

        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        static string Class(string body) => "using System;\nclass A\n{\n    int Run(int n, Func<int> f)\n    {\n" + body + "\n    }\n}\n";

        [Theory]
        [InlineData("for (int i = 0; i < n; i++)\n{\n try { return f(); }\n catch (Exception)\n {\n if (i == n - 1) throw;\n }\n}",
            "Run can end without a value: after the for loop of lines 6 to 13 nothing is returned. Add one statement after line 13, behind the loop: when the loop always returns or throws before it ends, that line is never reached, but the compiler needs it: throw new InvalidOperationException();")]
        [InlineData("foreach (var c in \"abc\")\n{\n if (c == n) return 1;\n}", "after the foreach loop of lines 6 to 9 nothing is returned. Add one statement after line 9, behind the loop: return the value for the case that the loop ends without having returned one")]
        [InlineData("if (n > 0) return 1;", "when the condition of line 6 is false, nothing is returned. Add a return, or a throw, after line 6.")]
        [InlineData("if (n > 0) return 1;\nelse if (n < 0)\n{\n n++;\n}\nelse return 2;", "nothing is returned after line 9.")]
        [InlineData("switch (n)\n{\n case 1: return 1;\n case 2: return 2;\n}", "when no case of the switch of line 6 matches, nothing is returned. Add default:")]
        [InlineData("switch (n)\n{\n case 1: break;\n default: return 2;\n}", "a case of the switch of line 6 ends with break")]
        [InlineData("try\n{\n return f();\n}\ncatch (Exception)\n{\n n++;\n}", "the catch clause of line 10 neither returns nor throws.")]
        [InlineData("lock (this)\n{\n n++;\n}", "nothing is returned after line 8.")]
        [InlineData("", "nothing is returned in the block of line 5.")]
        [InlineData("Func<int, int> g = x => { if (x > 0) return 1; };\nreturn g(n);", "The lambda can end without a value: when the condition of line 6 is false")]
        public async Task The_open_path_is_named(string body, string hint)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            var output = (await new WriteTool(Check).Run(repo.Context(), new { path = "Shop/A.cs", content = Class(body) })).Output;
            Assert.Contains("ot all code paths return a value", output);
            Assert.Contains(hint, output);
        }

        [Fact]
        public async Task An_error_that_is_still_there_is_said_again()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            var context = repo.Context();
            await new WriteTool(Check).Run(context, new { path = "Shop/A.cs", content = Class("if (n < 1) throw new ArgumentException();") });

            var edited = await new EditTool(Check).Run(context, new { path = "Shop/A.cs", old_string = "if (n < 1) throw new ArgumentException();", new_string = "if (n < 1) throw new ArgumentException();\nif (n > 5) return f();" });
            Assert.Contains("\nWARNING: this file still does not compile:\n  line 4: CS0161", edited.Output);
            Assert.Contains("when the condition of line 7 is false, nothing is returned.", edited.Output);
            Assert.Equal(1, context.Stats[AgentStats.EditStillErrors]);

            var solved = await new EditTool(Check).Run(context, new { path = "Shop/A.cs", old_string = "if (n > 5) return f();", new_string = "return f();" });
            Assert.DoesNotContain("WARNING", solved.Output);
            var later = await new EditTool(Check).Run(context, new { path = "Shop/A.cs", old_string = "return f();", new_string = "return f() + 1;" });
            Assert.DoesNotContain("WARNING", later.Output);
            Assert.Equal(1, context.Stats[AgentStats.EditStillErrors]);
        }

        [Fact]
        public async Task Errors_of_a_build_get_the_hint_of_their_line()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            repo.Write("Shop/A.cs", Class("if (n > 0) return 1;"));
            var context = repo.Context();
            var file = System.IO.Path.Combine(repo.Root, "Shop", "A.cs");
            Task<string?> Hints(params (int, string)[] errors) => Check.HintsAsync(context.Root, context.Walker, file, errors, CancellationToken.None);
            Assert.Equal("line 4: Run can end without a value: when the condition of line 6 is false, nothing is returned. Add a return, or a throw, after line 6.", await Hints((4, "CS0161")));
            Assert.Null(await Hints((4, "CS0103"), (9, "CS0161")));

            repo.Write("build.cmd", "@echo Shop\\A.cs(4,9): error CS0161: 'A.Run(int, Func^<int^>)': not all code paths return a value\r\n@exit /b 1\r\n");
            context.Config.Build.BuildCommand = ".\\build.cmd";
            var failed = await new BuildTool(Check).Run(context, new { });
            Assert.True(failed.IsError);
            Assert.EndsWith("\n[hint] Shop/A.cs line 4: Run can end without a value: when the condition of line 6 is false, nothing is returned. Add a return, or a throw, after line 6.", failed.Output);
            Assert.Equal(1, context.Stats[AgentStats.BuildHint]);
            Assert.DoesNotContain("[hint]", (await new BuildTool().Run(context, new { })).Output);
        }
    }
}
