using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    public class SemanticReferenceTests
    {
        const string SdkNet48 = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>";

        const string Calc = @"namespace Shop
{
    public class Calc
    {
        public int Add(int a, int b) => a + b;

        public double Add(double a, double b) => a + b;
    }

    public class Other
    {
        public int Add(int a, int b) => a - b;
    }
}
";

        const string Program = @"namespace Shop
{
    public static class Program
    {
        // Add is mentioned in a comment, and below in a string.
        public static void Main()
        {
            var calc = new Calc();
            System.Console.WriteLine(calc.Add(1, 2));
            System.Console.WriteLine(calc.Add(1.5, 2.5));
            System.Console.WriteLine(new Other().Add(1, 2));
            System.Console.WriteLine(""Add"");
        }
    }
}
";

        static TempRepo RenameRepo()
        {
            var repo = new TempRepo();
            repo.Write("App/App.csproj", SdkNet48);
            repo.Write("App/Shapes.cs", @"using System;
namespace App
{
    public interface IShape { double Area(); }
    public abstract class Shape : IShape
    {
        /// <summary>See <see cref=""Area""/> and Area.</summary>
        public abstract double Area();
        public override string ToString() => nameof(Area) + Area();
    }
    public class Box : Shape
    {
        readonly double _side;
        public Box(double side) { _side = side; }
        public override double Area() => _side * _side;
        public double Volume(int height = 1) { int Size = height; return Area() * Size; }
    }
    public class MarkAttribute : Attribute { }
    [Mark] public class Field { public string Area() => ""Area""; }
}
");
            repo.Write("Tests/Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"../App/App.csproj\" /></ItemGroup></Project>");
            repo.Write("Tests/Use.cs", "using App;\nclass Use\n{\n    double A(IShape s) { return s.Area() + new Box(2).Area() + new Box(side: 3).Volume(height: 2); }\n    string B(Field f) { return f.Area(); }\n}\n");
            return repo;
        }

        static Task<ToolResult> Rename(ToolContext context, object args) => new RenameSymbolTool(new SemanticWorkspace()).Run(context, args);

        [Fact]
        public async Task Renames_a_member_with_its_overrides_and_every_use()
        {
            using var repo = RenameRepo();
            var context = repo.Context();
            var result = await Rename(context, new { name = "Box.Area", new_name = "Surface" });
            Assert.False(result.IsError, result.Output);
            var app = repo.Read("App/Shapes.cs");
            Assert.Contains("interface IShape { double Surface(); }", app);
            Assert.Contains("cref=\"Surface\"/> and Area.", app);
            Assert.Contains("public abstract double Surface();", app);
            Assert.Contains("nameof(Surface) + Surface()", app);
            Assert.Contains("override double Surface()", app);
            Assert.Contains("return Surface() * Size", app);
            Assert.Contains("class Field { public string Area() => \"Area\"; }", app);
            Assert.Contains("s.Surface() + new Box(2).Surface()", repo.Read("Tests/Use.cs"));
            Assert.Contains("f.Area()", repo.Read("Tests/Use.cs"));
            Assert.Contains("compile in memory without new errors", result.Output);
            Assert.Contains("App/Shapes.cs:7: /// <summary>", result.Output); // the comment
            Assert.Equal(2, context.Backups.Count);
        }

        [Fact]
        public async Task Renames_types_with_constructors_attributes_and_parameters()
        {
            using var repo = RenameRepo();
            var context = repo.Context();
            Assert.False((await Rename(context, new { name = "Box", new_name = "Cube" })).IsError);
            Assert.False((await Rename(context, new { name = "MarkAttribute", new_name = "TagAttribute" })).IsError);
            Assert.False((await Rename(context, new { path = "App/Shapes.cs", line = 16, name = "height", new_name = "tall" })).IsError);
            var app = repo.Read("App/Shapes.cs");
            Assert.Contains("class Cube : Shape", app);
            Assert.Contains("public Cube(double side)", app);
            Assert.Contains("class TagAttribute : Attribute", app);
            Assert.Contains("[Tag] public class Field", app);
            Assert.Contains("Volume(int tall = 1) { int Size = tall;", app);
            Assert.Contains("new Cube(side: 3).Volume(tall: 2)", repo.Read("Tests/Use.cs"));
        }

        [Theory]
        [InlineData("Shape.ToString", "Text", "declared in a library")]
        [InlineData("Box.Area", "Volume", "already a method")]
        [InlineData("Box._side", "Size", null)] // the local Size is in another method
        [InlineData("Box.Area", "Size", "already means the local")]
        [InlineData("Box", "class", "not a valid C# name")]
        [InlineData("Nothing", "X", "Nothing")]
        public async Task A_rename_that_would_change_what_the_code_does_changes_nothing(string name, string newName, string? problem)
        {
            using var repo = RenameRepo();
            var before = repo.Read("App/Shapes.cs");
            var result = await Rename(repo.Context(), new { name, new_name = newName });
            Assert.Equal(problem is not null, result.IsError);
            if (problem is null) return;
            Assert.Contains(problem, result.Output);
            Assert.Equal(before, repo.Read("App/Shapes.cs"));
        }

        [Fact]
        public async Task A_rename_asks_once_and_a_protected_file_stops_it()
        {
            using var repo = RenameRepo();
            var no = new FixedApproval(ApprovalAnswer.No);
            Assert.True((await Rename(repo.Context(false, no), new { name = "Box", new_name = "Cube" })).IsError);
            Assert.Single(no.Requests);
            Assert.Contains("+", no.Requests[0].Preview);

            var config = new NexaConfig();
            config.Permissions.Add(new PermissionRule("edit", "Tests/**", PermissionEffect.Deny));
            var result = await Rename(repo.Context(true, null, config), new { name = "Box", new_name = "Cube" });
            Assert.Contains("blocked by a permission rule", result.Output);
            Assert.Contains("class Box", repo.Read("App/Shapes.cs"));
        }

        [Fact]
        public async Task Finds_the_test_classes_of_changed_code()
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>");
            repo.Write("App/Price.cs", "namespace App { public class Price { public int Of() { return 1; } } public class Other { } }");
            repo.Write("App/Cart.cs", "namespace App { public class Cart { public int Sum() { return new Price().Of(); } } }");
            repo.Write("App/Alone.cs", "namespace App { public class Alone { } }");
            repo.Write("Tests/Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include=\"../App/App.csproj\" /></ItemGroup></Project>");
            repo.Write("Tests/T.cs", "namespace T { class FactAttribute : System.Attribute { } public class CartTests { [Fact] public void Sums() { new App.Cart().Sum(); } } }");
            repo.Write("Tests/U.cs", "namespace T { public class UnitTests { [Fact] public void Other() { object o = 1; } } }");

            Task<IReadOnlyList<string>> Find(params string[] files) =>
                RelatedTests.FindAsync(new SemanticWorkspace(), repo.Root, repo.Context().Walker, files.Select(f => PathUtil.Normalize(repo.Path_(f))).ToList(), CancellationToken.None);

            Assert.Equal(new[] { "T.CartTests" }, await Find("App/Cart.cs"));
            Assert.Equal(new[] { "T.CartTests" }, await Find("App/Price.cs")); // through Cart
            Assert.Equal(new[] { "T.CartTests", "T.UnitTests" }, await Find("App/Cart.cs", "Tests/U.cs"));
            Assert.Empty(await Find("App/Alone.cs"));
        }

        static async Task<(string Output, bool IsError)> Refs(TempRepo repo, object args, FindReferencesTool? tool = null)
        {
            var result = await (tool ?? new FindReferencesTool(new SemanticWorkspace())).Run(repo.Context(), args);
            return (result.Output, result.IsError);
        }

        static string Emit(string path, string assemblyName, string source)
        {
            var compilation = CSharpCompilation.Create(
                assemblyName,
                new[] { CSharpSyntaxTree.ParseText(source) },
                new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var result = compilation.Emit(path);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            return path;
        }

        [Fact]
        public async Task A_declaration_line_finds_only_that_overload()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", SdkNet48);
            repo.Write("Shop/Calc.cs", Calc);
            repo.Write("Shop/Program.cs", Program);

            var (output, isError) = await Refs(repo, new { path = "Shop/Calc.cs", line = 5 });

            Assert.False(isError, output);
            Assert.Contains("method int Shop.Calc.Add(int, int)", output);
            Assert.Contains("References: 1 in 1 file", output);
            Assert.Contains("calc.Add(1, 2)", output);
            Assert.DoesNotContain("calc.Add(1.5", output);
            Assert.DoesNotContain("new Other()", output);
            Assert.Contains("[call]", output);
        }

        [Fact]
        public async Task References_in_files_that_may_not_be_read_are_only_counted()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", SdkNet48);
            repo.Write("Shop/Calc.cs", Calc);
            repo.Write("Shop/Program.cs", Program);
            repo.Write("Shop/Secret.cs", "namespace Shop { class ForbiddenSentinel { int Run()=>new Calc().Add(1,2); public void Hide() { } } }");
            var context = repo.Context(rules: new[] { new PermissionRule("read", "Shop/Secret.cs", PermissionEffect.Deny) });
            var tool = new FindReferencesTool(new SemanticWorkspace());

            var result = await tool.Run(context, new { path = "Shop/Calc.cs", line = 5 });
            Assert.False(result.IsError, result.Output);
            Assert.Contains("calc.Add(1, 2)", result.Output);
            Assert.Contains("1 more place in files that may not be read", result.Output);
            Assert.DoesNotContain("ForbiddenSentinel", result.Output);
            Assert.DoesNotContain("Secret.cs", result.Output);

            var hidden = await tool.Run(context, new { name = "ForbiddenSentinel.Hide" });
            Assert.True(hidden.IsError);
            Assert.DoesNotContain("Secret.cs", hidden.Output);
            Assert.True((await tool.Run(context, new { path = "Shop/Secret.cs", line = 1, name = "Hide" })).IsError);

            // Files that are asked about like the folder itself are shown once the search is allowed.
            var asked = new NexaConfig { DefaultPermissions = { ["read"] = PermissionEffect.Ask } };
            var all = await tool.Run(repo.Context(config: asked, prompt: new FixedApproval(ApprovalAnswer.Yes)), new { path = "Shop/Calc.cs", line = 5 });
            Assert.Contains("Secret.cs", all.Output);
        }

        [Fact]
        public async Task Semantic_reference_output_maps_each_confirmed_call_to_its_actual_overload_and_enclosing_member()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", SdkNet48);
            repo.Write("Shop/Calc.cs", Calc);
            repo.Write("Shop/Program.cs", Program);
            var (output, isError) = await Refs(repo, new { name = "Calc.Add" });
            Assert.False(isError, output);
            Assert.Contains("Compiler-bound call edges", output);
            Assert.Contains("Shop.Program.Main()", output);
            Assert.Contains("Shop.Calc.Add(int, int)", output);
            Assert.Contains("Shop.Calc.Add(double, double)", output);
            Assert.DoesNotContain("new Other()", output);
        }
        [Fact]
        public async Task A_type_qualified_name_takes_all_overloads_and_a_bare_name_is_ambiguous()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", SdkNet48);
            repo.Write("Shop/Calc.cs", Calc);
            repo.Write("Shop/Program.cs", Program);

            var (both, bothError) = await Refs(repo, new { name = "Calc.Add" });
            Assert.False(bothError, both);
            Assert.Contains("References: 2 in 1 file", both);
            Assert.Contains("calc.Add(1.5, 2.5)", both);

            var (ambiguous, isError) = await Refs(repo, new { name = "Add" });
            Assert.True(isError);
            Assert.Contains("'Add' is ambiguous: 3 symbols", ambiguous);
            Assert.Contains("Shop.Other.Add(int, int)", ambiguous);
            Assert.Contains("Shop/Calc.cs:12", ambiguous);
        }

        [Fact]
        public async Task Uses_in_projects_that_reference_the_defining_project_are_found()
        {
            using var repo = new TempRepo();
            repo.Write("Lib/Lib.csproj", SdkNet48);
            const string greeter = "namespace Lib { public class Greeter { public Greeter() { } public string Hello(string name) => \"Hi \" + name; } }";
            repo.Write("Lib/Greeter.cs", greeter);
            repo.Write("App/App.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup>" +
                "<ItemGroup><ProjectReference Include=\"..\\Lib\\Lib.csproj\" /></ItemGroup></Project>");
            repo.Write("App/Main.cs", "using Lib;\nclass Main\n{\n    string Run()\n    {\n        Greeter g = new Greeter();\n        return g.Hello(\"x\");\n    }\n}\n");
            repo.Write("Other/Other.csproj", SdkNet48);
            repo.Write("Other/Hello.cs", "class Unrelated { string Hello(string name) => name; void Run() { Hello(\"y\"); } }");

            var (hello, error) = await Refs(repo, new { name = "Greeter.Hello" });
            Assert.False(error, hello);
            Assert.Contains("References: 1 in 1 file", hello);
            Assert.Contains("App/Main.cs", hello);
            Assert.Contains("return g.Hello(\"x\");", hello);
            Assert.Contains("Searched: Lib, App", hello);
            Assert.DoesNotContain("Other", hello);

            // The constructor: only the object creation, not the type name in the declaration.
            var (ctor, ctorError) = await Refs(repo, new { path = "Lib/Greeter.cs", line = 1, name = "Greeter", column = greeter.IndexOf("Greeter()", StringComparison.Ordinal) + 1 });
            Assert.False(ctorError, ctor);
            Assert.Contains("constructor Lib.Greeter.Greeter()", ctor);
            Assert.Contains("References: 1 in 1 file", ctor);
            Assert.Contains("[new]", ctor);

            var (type, typeError) = await Refs(repo, new { name = "Lib.Greeter" });
            Assert.False(typeError, type);
            Assert.Contains("class Lib.Greeter", type);
            Assert.Contains("References: 2 in 1 file", type);
        }

        [Fact]
        public async Task Classic_projects_resolve_hint_path_references_and_library_symbols()
        {
            using var repo = new TempRepo();
            Emit(repo.Path_("lib/Vendor.dll"), "Vendor", "namespace Vendor { public static class Util { public static int Twice(int x) => x * 2; } }");
            repo.Write("Legacy/Legacy.csproj", @"<?xml version=""1.0"" encoding=""utf-8""?>
<Project ToolsVersion=""15.0"" xmlns=""http://schemas.microsoft.com/developer/msbuild/2003"">
  <PropertyGroup>
    <TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion>
    <AssemblyName>Legacy</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""System"" />
    <Reference Include=""Vendor"">
      <HintPath>..\lib\Vendor.dll</HintPath>
    </Reference>
  </ItemGroup>
  <ItemGroup>
    <Compile Include=""Program.cs"" />
  </ItemGroup>
</Project>");
            repo.Write("Legacy/Program.cs", "using Vendor;\nclass Program\n{\n    static int Main() => Util.Twice(2) + Vendor.Util.Twice(3);\n}\n");
            repo.Write("Legacy/NotCompiled.cs", "class NotCompiled { int X() => Vendor.Util.Twice(4); }");

            var (byName, error) = await Refs(repo, new { name = "Util.Twice" });
            Assert.False(error, byName);
            Assert.Contains("method int Vendor.Util.Twice(int)", byName);
            Assert.Contains("(library)", byName);
            Assert.Contains("References: 2 in 1 file", byName);
            Assert.DoesNotContain("NotCompiled", byName);

            var (byPlace, placeError) = await Refs(repo, new { path = "Legacy/Program.cs", line = 4, name = "Twice" });
            Assert.False(placeError, byPlace);
            Assert.Contains("References: 2 in 1 file", byPlace);

            var (notInProject, notError) = await Refs(repo, new { path = "Legacy/NotCompiled.cs", line = 1 });
            Assert.True(notError);
            Assert.Contains("is not compiled by any project", notInProject);
        }

        [Fact]
        public async Task Package_references_resolve_through_the_restored_assets_file()
        {
            using var repo = new TempRepo();
            Emit(repo.Path_("packages/fake.pkg/1.0.0/lib/net48/Fake.Pkg.dll"), "Fake.Pkg", "namespace Fake { public class Thing { public int Value { get; set; } } }");
            var packages = repo.Path_("packages").Replace("\\", "\\\\") + "\\\\";
            repo.Write("App/App.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup>" +
                "<ItemGroup><PackageReference Include=\"Fake.Pkg\" Version=\"1.0.0\" /></ItemGroup></Project>");
            repo.Write("App/obj/project.assets.json", @"{
  ""version"": 3,
  ""targets"": {
    "".NETFramework,Version=v4.8"": {
      ""Fake.Pkg/1.0.0"": { ""type"": ""package"", ""compile"": { ""lib/net48/Fake.Pkg.dll"": {} } }
    },
    "".NETFramework,Version=v4.8/win-x64"": {
      ""Fake.Pkg/1.0.0"": { ""type"": ""package"", ""compile"": { ""lib/net48/Missing.dll"": {} } }
    }
  },
  ""libraries"": { ""Fake.Pkg/1.0.0"": { ""type"": ""package"", ""path"": ""fake.pkg/1.0.0"" } },
  ""packageFolders"": { """ + packages + @""": {} },
  ""project"": { ""frameworks"": { ""net48"": {} } }
}");
            repo.Write("App/Use.cs", "using Fake;\nclass Use\n{\n    int Get(Thing t)\n    {\n        t.Value = 3;\n        t.Value++;\n        return t.Value;\n    }\n}\n");

            var (output, error) = await Refs(repo, new { name = "Thing.Value" });

            Assert.False(error, output);
            Assert.Contains("property int Fake.Thing.Value", output);
            Assert.Contains("References: 3 in 1 file", output);
            Assert.Contains("t.Value = 3;   [write]", output);
            Assert.Contains("t.Value++;   [read/write]", output);
            Assert.DoesNotContain("Incomplete", output);
        }

        [Fact]
        public async Task Interface_and_virtual_members_list_implementations_and_calls_through_overrides()
        {
            using var repo = new TempRepo();
            repo.Write("Shapes/Shapes.csproj", SdkNet48);
            repo.Write("Shapes/Shapes.cs", @"namespace Shapes
{
    public interface IShape { double Area(); }

    public class Square : IShape { public double Area() => 4; }

    public class Circle : IShape { double IShape.Area() => 3.14; }

    public abstract class Job { public abstract void Run(); }

    public class Build : Job { public override void Run() { } }

    public class Unrelated { public double Area() => 0; public void Run() { } }

    public static class Use
    {
        public static double All(IShape shape, Square square, Job job, Build build, Unrelated other)
        {
            job.Run();
            build.Run();
            other.Run();
            return shape.Area() + square.Area() + other.Area();
        }
    }
}
");

            var (area, error) = await Refs(repo, new { name = "IShape.Area" });
            Assert.False(error, area);
            Assert.Contains("Overrides / implementations (2):", area);
            Assert.Contains("Shapes/Shapes.cs:5  [implements]", area);
            Assert.Contains("Shapes/Shapes.cs:7  [implements]", area);
            Assert.Contains("References: 2 in 1 file", area);
            Assert.Contains("[call (through an implementation)]", area);

            var (run, runError) = await Refs(repo, new { name = "Job.Run" });
            Assert.False(runError, run);
            Assert.Contains("Shapes/Shapes.cs:11  [override]", run);
            Assert.Contains("References: 2 in 1 file", run);
            Assert.Contains("build.Run();   [call (through an override)]", run);
            Assert.DoesNotContain("other.Run", run);

            var (type, typeError) = await Refs(repo, new { name = "IShape" });
            Assert.False(typeError, type);
            Assert.Contains("[implements]", type);
            Assert.Contains("[base type]", type);
        }

        [Fact]
        public async Task Locals_and_parameters_are_found_by_place()
        {
            using var repo = new TempRepo();
            repo.Write("A/A.csproj", SdkNet48);
            repo.Write("A/A.cs", "class A\n{\n    int Sum(int count)\n    {\n        int total = 0;\n        for (int i = 0; i < count; i++) total += i;\n        return total + count;\n    }\n\n    int count;\n}\n");

            var (output, error) = await Refs(repo, new { path = "A/A.cs", line = 3, name = "count" });

            Assert.False(error, output);
            Assert.Contains("parameter int count", output);
            Assert.Contains("References: 2 in 1 file", output);
            Assert.DoesNotContain("    10:", output);

            var (missing, missingError) = await Refs(repo, new { path = "A/A.cs", line = 3, name = "nothing" });
            Assert.True(missingError);
            Assert.Contains("'nothing' does not appear on line 3", missing);
        }

        [Fact]
        public async Task Edited_files_are_picked_up_by_the_same_tool()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", SdkNet48);
            repo.Write("Shop/Calc.cs", Calc);
            repo.Write("Shop/Program.cs", Program);
            var tool = new FindReferencesTool(new SemanticWorkspace());

            var (before, _) = await Refs(repo, new { name = "Other.Add" }, tool);
            Assert.Contains("References: 1 in 1 file", before);

            repo.Write("Shop/More.cs", "namespace Shop { class More { int X() => new Other().Add(3, 4) + new Other().Add(5, 6); } }");
            var (after, _) = await Refs(repo, new { name = "Other.Add" }, tool);
            Assert.Contains("References: 3 in 2 files", after);

            repo.Write("Shop/Program.cs", Program.Replace("new Other().Add(1, 2)", "0"));
            var (edited, _) = await Refs(repo, new { name = "Other.Add" }, tool);
            Assert.Contains("References: 2 in 1 file", edited);
        }

        [Fact]
        public async Task Without_a_project_loose_files_are_compiled_together()
        {
            using var repo = new TempRepo();
            repo.Write("a.cs", "class A { public void Go() { } }");
            repo.Write("b.cs", "class B { void Run(A a) { a.Go(); a.Go(); } }");

            var (output, error) = await Refs(repo, new { name = "A.Go" });

            Assert.False(error, output);
            Assert.Contains("References: 2 in 1 file", output);
        }

        [Fact]
        public async Task Unknown_names_and_missing_arguments_are_explained()
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", SdkNet48);
            repo.Write("Shop/Calc.cs", Calc);

            var (none, noneError) = await Refs(repo, new { name = "Subtract" });
            Assert.False(noneError);
            Assert.Contains("No C# file in 1 project(s) mentions 'Subtract'", none);

            var (args, argsError) = await Refs(repo, new { path = "Shop/Calc.cs" });
            Assert.True(argsError);
            Assert.Contains("Give name, or path and line", args);
        }
    }

    public class ProjectReaderTests
    {
        [Fact]
        public void Sdk_projects_glob_sources_and_honor_props_conditions_and_removes()
        {
            using var repo = new TempRepo();
            repo.Write("Directory.Build.props",
                "<Project><PropertyGroup><LangVersion>8.0</LangVersion><DefineConstants>$(DefineConstants);FROM_PROPS</DefineConstants></PropertyGroup></Project>");
            repo.Write("src/App/App.csproj", @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFrameworks>net48;net8.0</TargetFrameworks>
    <Nullable>enable</Nullable>
    <AssemblyName>My.App</AssemblyName>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <PropertyGroup Condition=""'$(TargetFramework)' == 'net48'"">
    <DefineConstants>$(DefineConstants);LEGACY</DefineConstants>
  </PropertyGroup>
  <PropertyGroup Condition=""'$(TargetFramework)' == 'net8.0'"">
    <DefineConstants>$(DefineConstants);MODERN</DefineConstants>
  </PropertyGroup>
  <ItemGroup>
    <Compile Remove=""Old/**"" />
    <Compile Include=""..\Shared\*.cs"" />
  </ItemGroup>
</Project>");
            repo.Write("src/App/Main.cs", "class Main { }");
            repo.Write("src/App/Deep/Inner/Code.cs", "class Code { }");
            repo.Write("src/App/Old/Legacy.cs", "class Legacy { }");
            repo.Write("src/App/bin/Debug/Generated.cs", "class Generated { }");
            repo.Write("src/App/obj/Debug/net48/App.AssemblyInfo.cs", "class Info { }");
            repo.Write("src/Shared/Common.cs", "class Common { }");

            var project = ProjectReader.Read(repo.Path_("src/App/App.csproj"), repo.Root);

            Assert.True(project.SdkStyle);
            Assert.Equal("net48", project.TargetFramework);
            Assert.Equal("My.App", project.AssemblyName);
            Assert.Equal("8.0", project.LangVersion);
            Assert.Equal("Exe", project.OutputType);
            Assert.True(project.NullableEnabled);
            var files = project.SourceFiles.Select(f => PathUtil.Relative(repo.Root, f)).OrderBy(f => f).ToList();
            Assert.Equal(new[] { "src/App/Deep/Inner/Code.cs", "src/App/Main.cs", "src/Shared/Common.cs" }, files);
            Assert.Contains("FROM_PROPS", project.PreprocessorSymbols);
            Assert.Contains("LEGACY", project.PreprocessorSymbols);
            Assert.DoesNotContain("MODERN", project.PreprocessorSymbols);
            Assert.Contains("NET48_OR_GREATER", project.PreprocessorSymbols);
            Assert.Contains("DEBUG", project.PreprocessorSymbols);
            Assert.Contains(project.References, r => Path.GetFileName(r).Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(project.InputFiles, f => f.EndsWith("Directory.Build.props", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(LanguageVersion.CSharp8, SemanticWorkspace.LanguageVersionOf(project));
        }

        [Fact]
        public void Implicit_usings_and_using_items_become_global_usings()
        {
            using var repo = new TempRepo();
            repo.Write("App/App.csproj", @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup>
    <Using Include=""System.Text"" />
    <Using Include=""System.Console"" Static=""true"" />
    <Using Include=""System.Text.StringBuilder"" Alias=""SB"" />
    <Using Remove=""System.Net.Http"" />
  </ItemGroup>
</Project>");

            var project = ProjectReader.Read(repo.Path_("App/App.csproj"), repo.Root);

            Assert.Contains("global using global::System.Linq;", project.GlobalUsings);
            Assert.Contains("global using global::System.Text;", project.GlobalUsings);
            Assert.Contains("global using static global::System.Console;", project.GlobalUsings);
            Assert.Contains("global using SB = global::System.Text.StringBuilder;", project.GlobalUsings);
            Assert.DoesNotContain("global using global::System.Net.Http;", project.GlobalUsings);
            Assert.Equal(LanguageVersion.CSharp12, SemanticWorkspace.LanguageVersionOf(project));
        }

        [Theory]
        [InlineData("'Debug|AnyCPU' == 'Debug|AnyCPU'", true)]
        [InlineData("'Release' == 'Debug'", false)]
        [InlineData("'net48' != 'net48'", false)]
        [InlineData("'NET48' == 'net48'", true)]
        [InlineData("'a' == 'a' and ('b' == 'c' or !('d' == 'e'))", true)]
        [InlineData("'4.8' >= '4.7.2'", true)]
        [InlineData("'4.6.1' > '4.7'", false)]
        [InlineData("'' == ''", true)]
        [InlineData("Exists('nothing-here.props')", false)]
        [InlineData("$([MSBuild]::IsOSPlatform('Windows'))", true)]
        public void Conditions_are_evaluated_like_msbuild(string condition, bool expected) =>
            Assert.Equal(expected, ProjectReader.Condition.Evaluate(condition, Path.GetTempPath()));

        [Theory]
        [InlineData("src/**/*.cs", "src/a/b/c.cs", true)]
        [InlineData("src/**/*.cs", "src/c.cs", true)]
        [InlineData("src/**/*.cs", "test/c.cs", false)]
        [InlineData("src/*.cs", "src/a/c.cs", false)]
        [InlineData("src/?.cs", "src/a.cs", true)]
        [InlineData("**/*.g.cs", "obj/x/Form.g.cs", true)]
        public void Globs_match_paths_under_the_project(string pattern, string path, bool expected)
        {
            var root = Path.Combine(Path.GetTempPath(), "glob-root");
            var regex = ProjectReader.GlobRegex(Path.Combine(root, pattern.Replace('/', '\\')));
            var full = PathUtil.Normalize(Path.Combine(root, path.Replace('/', '\\'))).Replace('\\', '/');
            Assert.Equal(expected, regex.IsMatch(full));
        }

        [Theory]
        [InlineData(".NETFramework,Version=v4.8", "net48")]
        [InlineData(".NETFramework,Version=v4.7.2", "net472")]
        [InlineData(".NETCoreApp,Version=v8.0", "net8.0")]
        [InlineData(".NETCoreApp,Version=v3.1", "netcoreapp3.1")]
        [InlineData(".NETStandard,Version=v2.0", "netstandard2.0")]
        public void Framework_names_convert_both_ways(string longName, string shortName)
        {
            Assert.Equal(shortName, ProjectReader.ShortName(longName));
            Assert.Equal(longName, ProjectReader.LongName(shortName));
        }

        [Fact]
        public void Framework_symbols_include_the_or_greater_family()
        {
            var net48 = ProjectReader.FrameworkSymbols("net48").ToList();
            Assert.Contains("NETFRAMEWORK", net48);
            Assert.Contains("NET48", net48);
            Assert.Contains("NET472_OR_GREATER", net48);
            Assert.Contains("NET20_OR_GREATER", net48);
            Assert.DoesNotContain("NET481_OR_GREATER", net48);

            var net8 = ProjectReader.FrameworkSymbols("net8.0").ToList();
            Assert.Contains("NET", net8);
            Assert.Contains("NET8_0", net8);
            Assert.Contains("NET5_0_OR_GREATER", net8);
            Assert.Contains("NETCOREAPP", net8);
            Assert.DoesNotContain("NETFRAMEWORK", net8);
        }

        [Fact]
        public void Net_core_reference_packs_come_from_the_highest_version_that_has_the_target()
        {
            using var repo = new TempRepo();
            repo.Write("dotnet/packs/Microsoft.NETCore.App.Ref/6.0.0/ref/net6.0/System.Runtime.dll", "");
            repo.Write("dotnet/packs/Microsoft.NETCore.App.Ref/8.0.1/ref/net8.0/System.Runtime.dll", "");
            repo.Write("dotnet/packs/Microsoft.NETCore.App.Ref/8.0.11/ref/net8.0/System.Runtime.dll", "");
            repo.Write("dotnet/packs/Microsoft.NETCore.App.Ref/9.0.0/ref/net9.0/System.Runtime.dll", "");
            var saved = FrameworkReferences.DotnetRoot;
            try
            {
                FrameworkReferences.DotnetRoot = repo.Path_("dotnet");
                var problems = new List<string>();

                var net8 = FrameworkReferences.NetCore("net8.0", new[] { "Microsoft.NETCore.App" }, problems);
                var missing = FrameworkReferences.NetCore("net8.0", new[] { "Microsoft.AspNetCore.App" }, problems);

                Assert.Single(net8);
                Assert.Contains("8.0.11", net8[0]);
                Assert.Empty(missing);
                Assert.Contains(problems, p => p.Contains("Microsoft.AspNetCore.App reference pack for net8.0 not found"));
            }
            finally
            {
                FrameworkReferences.DotnetRoot = saved;
            }
        }

        [Fact]
        public void Net_framework_versions_come_from_the_moniker()
        {
            Assert.Equal("4.8", FrameworkReferences.NetFrameworkVersion("net48"));
            Assert.Equal("4.7.2", FrameworkReferences.NetFrameworkVersion("net472"));
            Assert.Equal("4.0", FrameworkReferences.NetFrameworkVersion("net40"));
            Assert.Equal("4.8.1", FrameworkReferences.NetFrameworkVersion("net481"));
        }
    }
}
