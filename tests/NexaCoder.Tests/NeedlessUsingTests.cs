using System.Threading.Tasks;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>A model that takes a using directive for missing adds the same one again and again.</summary>
    public class NeedlessUsingTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace());

        const string Oven = "using System;\n\nnamespace Plant.Heat\n{\n    class Oven\n    {\n        int Read() => 0;\n    }\n}\n";

        [Theory]
        [InlineData("using System;\nusing System;", "using System;")]
        [InlineData("using System;\n\n// for the exception\nusing System;", "using System;")]
        [InlineData("using System;\nusing Plant.Heat;", "using Plant.Heat;")]
        [InlineData("using System;\nusing Plant;\nusing  System ;", "using Plant;|using System;")]
        [InlineData("using System;\nusing System.Linq;", "")] // the code for it may come next
        [InlineData("using System;\nusing System;\nusing System.Linq;", "")]
        [InlineData("using System;\nusing static Plant.Heat.Oven;", "")]
        [InlineData("using Plant.Heat;\nusing Plant.Heat;", "")] // it takes one away
        [InlineData("// a note\nusing System;", "")]
        public void Using_directives_the_file_does_not_need(string head, string expected) =>
            Assert.Equal(expected, string.Join("|", MissingUsings.Needless(Oven, Oven.Replace("using System;", head))));

        [Fact]
        public void Not_when_the_edit_does_more() =>
            Assert.Empty(MissingUsings.Needless(Oven, Oven.Replace("using System;", "using System;\nusing System;").Replace("=> 0", "=> 1")));

        [Theory]
        [InlineData("class A { }\nnamespace Plant { class B { } }\n")] // A is outside of it
        [InlineData("namespace Plant { class A { } }\nnamespace Other { class B { } }\n")]
        [InlineData("class A { }\n")]
        public void The_namespace_is_that_of_all_the_code(string text) => Assert.Empty(MissingUsings.Needless(text, "using Plant;\n" + text));

        static ToolContext Open(TempRepo repo)
        {
            repo.Write("Plant/Plant.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            repo.Write("Plant/Oven.cs", Oven);
            return repo.Context();
        }

        static async Task<ToolResult> Edit(ToolContext context, string old, string now)
        {
            await new ReadTool().Run(context, new { path = "Plant/Oven.cs" });
            return await new EditTool(Check).Run(context, new { path = "Plant/Oven.cs", old_string = old, new_string = now });
        }

        [Fact]
        public async Task Such_an_edit_is_refused_and_the_file_said_to_compile()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            var result = await Edit(context, "using System;", "using System;\n\n// for the exception\nusing System;");
            Assert.True(result.IsError);
            Assert.Contains("Plant/Oven.cs was not changed: it needs no \"using System;\"", result.Output);
            Assert.Contains("Plant/Oven.cs compiles as it is, so no using directive is missing.", result.Output);
            Assert.Equal(1, context.Stats[AgentStats.EditNeedlessUsing]);
            Assert.Equal(Oven, repo.Read("Plant/Oven.cs"));
        }

        [Fact]
        public async Task A_class_written_after_its_use_solves_the_error_there()
        {
            using var repo = new TempRepo();
            var context = Open(repo);
            Assert.Contains("CS0246", (await Edit(context, "=> 0;", "=> throw new SilentException();")).Output);

            var other = (await new WriteTool(Check).Run(context, new { path = "Plant/Other.cs", content = "namespace Plant\n{\n    class Other { }\n}\n" })).Output;
            Assert.DoesNotContain("compiles now", other);

            object silent = new { path = "Plant/SilentException.cs", content = "using System;\n\nnamespace Plant\n{\n    class SilentException : Exception { }\n}\n" };
            Assert.Contains("[note] Plant/Oven.cs compiles now: the errors reported there are gone, and it needs no using directive.", (await new WriteTool(Check).Run(context, silent)).Output);
            Assert.DoesNotContain("compiles now", (await new WriteTool(Check).Run(context, new { path = "Plant/Last.cs", content = "class Last { }\n" })).Output); // told once
        }
    }
}
