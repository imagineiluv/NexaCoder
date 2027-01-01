using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    public class BuildOutputParserTests
    {
        const string Work = @"C:\repo";

        [Fact]
        public void Reads_compiler_errors_with_location_and_project()
        {
            var d = BuildOutputParser.TryParse(
                @"C:\repo\src\Calc.cs(12,17): error CS0103: The name 'x' does not exist in the current context [C:\repo\src\Calc.csproj]", Work)!;

            Assert.Equal("error", d.Severity);
            Assert.Equal("CS0103", d.Code);
            Assert.Equal(@"C:\repo\src\Calc.cs", d.File);
            Assert.Equal(12, d.Line);
            Assert.Equal(17, d.Column);
            Assert.Equal("The name 'x' does not exist in the current context", d.Message);
            Assert.Equal(@"C:\repo\src\Calc.csproj", d.Project);
            Assert.False(d.IsSetupProblem);
        }

        [Fact]
        public void Resolves_relative_paths_against_the_project_folder()
        {
            var d = BuildOutputParser.TryParse(@"Models\Order.cs(3,5): warning CS0168: The variable 'e' is declared but never used [C:\repo\App\App.csproj]", Work)!;

            Assert.Equal(@"C:\repo\App\Models\Order.cs", d.File);
            Assert.Equal("warning", d.Severity);
        }

        [Fact]
        public void Removes_duplicates_from_multi_targeting_and_the_summary()
        {
            var lines = new[]
            {
                @"C:\repo\A.cs(1,1): error CS1002: ; expected [C:\repo\A.csproj::TargetFramework=net48]",
                @"C:\repo\A.cs(1,1): error CS1002: ; expected [C:\repo\A.csproj::TargetFramework=net8.0]",
                "Build FAILED.",
                @"C:\repo\A.cs(1,1): error CS1002: ; expected [C:\repo\A.csproj]",
                "    1 Error(s)",
            };

            var all = BuildOutputParser.Parse(lines, Work);

            var d = Assert.Single(all);
            Assert.Equal(@"C:\repo\A.csproj", d.Project);
        }

        [Fact]
        public void Recognizes_tool_and_setup_errors()
        {
            var msbuild = BuildOutputParser.TryParse("MSBUILD : error MSB1009: Project file does not exist.", Work)!;
            Assert.Null(msbuild.File);
            Assert.Equal("MSBUILD", msbuild.Origin);
            Assert.True(msbuild.IsSetupProblem);

            var nuget = BuildOutputParser.TryParse(@"C:\repo\App\App.csproj : error NU1101: Unable to find package Foo. No packages exist with this id in source(s): mirror [C:\repo\App.sln]", Work)!;
            Assert.Equal(@"C:\repo\App\App.csproj", nuget.File);
            Assert.Equal(0, nuget.Line);
            Assert.True(nuget.IsSetupProblem);

            var csc = BuildOutputParser.TryParse("CSC : error CS2001: Source file 'Missing.cs' could not be found.", Work)!;
            Assert.Null(csc.File);
            Assert.False(csc.IsSetupProblem);
        }

        [Fact]
        public void Reads_messages_from_localized_tools()
        {
            // The keywords stay English; the message is translated.
            var d = BuildOutputParser.TryParse(@"C:\repo\A.cs(4,9): error CS0103: 현재 컨텍스트에 'x' 이름이 없습니다. [C:\repo\A.csproj]", Work)!;

            Assert.Equal("CS0103", d.Code);
            Assert.Equal("현재 컨텍스트에 'x' 이름이 없습니다.", d.Message);
        }

        [Theory]
        [InlineData("Build succeeded.")]
        [InlineData("    0 Warning(s)")]
        [InlineData("  Restored C:\\repo\\App\\App.csproj (in 120 ms).")]
        [InlineData("Determining projects to restore...")]
        public void Ignores_other_lines(string line)
        {
            Assert.Null(BuildOutputParser.TryParse(line, Work));
        }
    }

    public class TrxReaderTests
    {
        internal const string SampleTrx = @"<?xml version=""1.0"" encoding=""utf-8""?>
<TestRun id=""1"" xmlns=""http://microsoft.com/schemas/VisualStudio/TeamTest/2010"">
  <Results>
    <UnitTestResult testName=""App.Tests.CalcTests.Add_works"" outcome=""Passed"" />
    <UnitTestResult testName=""App.Tests.CalcTests.Divide_by_zero_throws"" outcome=""Failed"">
      <Output>
        <ErrorInfo>
          <Message>Assert.Throws() Failure
Expected: typeof(System.DivideByZeroException)
Actual:   (No exception was thrown)</Message>
          <StackTrace>   at App.Tests.CalcTests.Divide_by_zero_throws() in C:\repo\tests\CalcTests.cs:line 21
   at System.RuntimeMethodHandle.InvokeMethod(Object target, Object[] arguments)</StackTrace>
        </ErrorInfo>
      </Output>
    </UnitTestResult>
    <UnitTestResult testName=""App.Tests.CalcTests.Slow"" outcome=""NotExecuted"" />
  </Results>
  <ResultSummary outcome=""Failed"">
    <Counters total=""3"" executed=""2"" passed=""1"" failed=""1"" />
  </ResultSummary>
</TestRun>";

        [Fact]
        public void Passing_rows_keep_full_identity_and_do_not_prove_sibling_cases()
        {
            var red = TrxReader.Parse(@"<TestRun><TestDefinitions><UnitTest id=""1"" storage=""A/net48/Tests.dll""><TestMethod className=""Shop.Ui.Checks"" name=""CheckIssue"" /></UnitTest></TestDefinitions>
                <Results><UnitTestResult testId=""1"" testName=""CheckIssue(1)"" outcome=""Failed"" /></Results></TestRun>");
            var expected = Assert.Single(red.Failures);
            Assert.Equal("Shop.Ui.Checks.CheckIssue", expected.MethodName);
            TestRunSummary Green(string name, string storage, string row, string outcome = "Passed") => TrxReader.Parse(
                $@"<TestRun><TestDefinitions><UnitTest id=""2"" storage=""{storage}""><TestMethod className=""{name}"" name=""CheckIssue"" /></UnitTest></TestDefinitions>
                <Results><UnitTestResult testId=""2"" testName=""CheckIssue({row})"" outcome=""{outcome}"" /></Results></TestRun>");
            Assert.True(Green("Shop.Ui.Checks", "A/net48/Tests.dll", "1").ProvesPassed(expected));
            Assert.False(Green("Shop.Core.Checks", "A/net48/Tests.dll", "1").ProvesPassed(expected));
            Assert.False(Green("Shop.Ui.Checks", "A/net8.0/Tests.dll", "1").ProvesPassed(expected));
            Assert.False(Green("Shop.Ui.Checks", "A/net48/Tests.dll", "2").ProvesPassed(expected));
            Assert.False(Green("Shop.Ui.Checks", "A/net48/Tests.dll", "1", "NotExecuted").ProvesPassed(expected));
            Assert.False(Green("Shop.Ui.Checks", "A/net48/Tests.dll", "1", "Failed").ProvesPassed(expected));
        }

        [Fact]
        public void Filtered_pass_is_not_default_suite_verification()
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            context.Backups.Save(repo.Path_("A.cs"));
            repo.Write("A.cs", "class A {}");
            context.Backups.Written(repo.Path_("A.cs"));
            var job = new CheckJob { IsTest = true, IsDefaultTarget = true, Filter = "FullyQualifiedName=A.Test" };
            var report = new CheckReport(CheckOutcome.Passed, "") { Tests = new TestRunSummary { Total = 1, Passed = 1 } };
            context.Verification.Record(job, report, context.Backups.Version);
            Assert.Null(context.Verification.Verified(context.Backups));
            Assert.True(context.Verification.NeedsCheck(true, context.Backups));
            job.Filter = null;
            context.Verification.Record(job, report, context.Backups.Version);
            Assert.Equal("test", context.Verification.Verified(context.Backups));
        }

        [Fact]
        public void Counts_results_and_keeps_failure_details()
        {
            var summary = TrxReader.Parse(SampleTrx);

            Assert.Equal(3, summary.Total);
            Assert.Equal(1, summary.Passed);
            Assert.Equal(1, summary.Failed);
            Assert.Equal(1, summary.Skipped);
            var failure = Assert.Single(summary.Failures);
            Assert.Equal("App.Tests.CalcTests.Divide_by_zero_throws", failure.Name);
            Assert.StartsWith("Assert.Throws() Failure", failure.Message);
            Assert.Contains(@"CalcTests.cs:line 21", failure.StackTrace);
            Assert.True(summary.RunFailed);
        }
    }

    public class BuildSetupTests
    {
        const string SdkProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>";

        const string LegacyTestProject = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Project ToolsVersion=""15.0"" xmlns=""http://schemas.microsoft.com/developer/msbuild/2003"">
  <PropertyGroup>
    <AssemblyName>Shop.Tests</AssemblyName>
    <TargetFrameworkVersion>v4.7.2</TargetFrameworkVersion>
  </PropertyGroup>
  <PropertyGroup Condition="" '$(Configuration)|$(Platform)' == 'Debug|AnyCPU' "">
    <OutputPath>bin\Debug\</OutputPath>
  </PropertyGroup>
  <PropertyGroup Condition="" '$(Configuration)|$(Platform)' == 'Release|AnyCPU' "">
    <OutputPath>..\out\Release\</OutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""nunit.framework, Version=3.13.3.0, Culture=neutral, PublicKeyToken=2638cd05610744eb"">
      <HintPath>..\packages\NUnit.3.13.3\lib\net45\nunit.framework.dll</HintPath>
    </Reference>
  </ItemGroup>
  <Import Project=""$(MSBuildToolsPath)\Microsoft.CSharp.targets"" />
</Project>";

        static string Solution(params (string Type, string Path)[] projects)
        {
            var sb = new StringBuilder("Microsoft Visual Studio Solution File, Format Version 12.00\n# Visual Studio Version 16\n");
            foreach (var (type, path) in projects)
            {
                sb.Append($"Project(\"{{{type}}}\") = \"{Path.GetFileNameWithoutExtension(path)}\", \"{path}\", \"{{{Guid.NewGuid().ToString().ToUpperInvariant()}}}\"\nEndProject\n");
            }

            return sb.ToString();
        }

        const string CSharpType = "9A19103F-16F7-4668-BE54-9A1E7A4F7556";
        const string FolderType = "2150E333-8FDC-42A3-9474-1A3956D46DE8";

        [Fact]
        public void Picks_the_only_solution_and_reads_its_projects()
        {
            using var repo = new TempRepo();
            repo.Write("Shop.sln", Solution((CSharpType, @"src\Shop\Shop.csproj"), (FolderType, "Solution Items"), (CSharpType, @"tests\Shop.Tests\Shop.Tests.csproj"), (CSharpType, @"gone\Gone.csproj")));
            repo.Write("src/Shop/Shop.csproj", SdkProject);
            repo.Write("tests/Shop.Tests/Shop.Tests.csproj", LegacyTestProject);

            var path = BuildTarget.Find(repo.Root, null, null, new FileWalker(repo.Root), out var problem);
            Assert.Null(problem);
            var target = BuildTarget.Load(path!);

            Assert.True(target.IsSolution);
            Assert.Equal(new[] { "src/Shop/Shop.csproj", "tests/Shop.Tests/Shop.Tests.csproj" }, target.Projects.Select(p => PathUtil.Relative(repo.Root, p.FullPath)));
            Assert.False(target.AllSdkStyle);
            var test = Assert.Single(target.TestProjects);
            Assert.False(test.IsSdkStyle);
            Assert.Equal("Shop.Tests", test.AssemblyName);
        }

        [Fact]
        public void Asks_which_solution_when_there_are_several()
        {
            using var repo = new TempRepo();
            repo.Write("A.sln", Solution());
            repo.Write("B.sln", Solution());

            var path = BuildTarget.Find(repo.Root, null, null, new FileWalker(repo.Root), out var problem);

            Assert.Null(path);
            Assert.Contains("A.sln, B.sln", problem);
            Assert.Equal(repo.Path_("B.sln"), BuildTarget.Find(repo.Root, null, "B.sln", new FileWalker(repo.Root), out _));
            Assert.Equal(repo.Path_("A.sln"), BuildTarget.Find(repo.Root, "A.sln", "B.sln", new FileWalker(repo.Root), out _));
        }

        [Fact]
        public void Finds_a_nested_project_or_reports_that_there_is_nothing_to_build()
        {
            using var repo = new TempRepo();
            repo.Write("src/Program.cs", "class P {}");
            Assert.Null(BuildTarget.Find(repo.Root, null, null, new FileWalker(repo.Root), out var problem));
            Assert.Contains("nothing to build", problem);

            repo.Write("src/App/App.csproj", SdkProject);
            Assert.Equal(repo.Path_("src/App/App.csproj"), BuildTarget.Find(repo.Root, null, null, new FileWalker(repo.Root), out _));
            Assert.Equal(repo.Path_("src/App/App.csproj"), BuildTarget.Find(repo.Root, "src/App", null, new FileWalker(repo.Root), out _));
            Assert.Null(BuildTarget.Find(repo.Root, "src/Missing.csproj", null, new FileWalker(repo.Root), out problem));
            Assert.Contains("not an existing", problem);
        }

        [Theory]
        [InlineData("Desk.Wpf", "src/Desk.Wpf/Desk.Wpf.csproj")]
        [InlineData("desk.wpf.csproj", "src/Desk.Wpf/Desk.Wpf.csproj")]
        [InlineData("Desk.Wpf/Desk.Wpf.csproj", "src/Desk.Wpf/Desk.Wpf.csproj")]
        [InlineData("Desk", "Desk.sln")] // and not src/Desk/Desk.csproj: the solution has it all
        [InlineData("Desk.csproj", "src/Desk/Desk.csproj")]
        [InlineData("Tool", null, "There are: a/Tool.csproj, b/Tool.csproj.")]
        [InlineData("Desk.Web", null, "There are: ")]
        [InlineData("../Desk.Wpf", null, "is not an existing .sln, .slnx or project file.")]
        public void Finds_a_project_by_its_name(string name, string? path, string? told = null)
        {
            using var repo = new TempRepo();
            repo.Write("Desk.sln", Solution());
            foreach (var project in new[] { "src/Desk/Desk", "src/Desk.Wpf/Desk.Wpf", "a/Tool", "b/Tool" }) repo.Write(project + ".csproj", SdkProject);

            var found = BuildTarget.Find(repo.Root, name, null, new FileWalker(repo.Root), out var problem);

            Assert.Equal(path, found is null ? null : PathUtil.Relative(repo.Root, found));
            if (told is null) Assert.Null(problem);
            else Assert.Contains(told, problem);
            Assert.Null(BuildTarget.Find(repo.Root, null, "Desk.Wpf", new FileWalker(repo.Root), out _)); // a setting of the user is taken as it is
        }

        [Fact]
        public void Detects_test_projects_and_their_output_assemblies()
        {
            using var repo = new TempRepo();
            var legacy = ProjectFile.Inspect(repo.Write("tests/Shop.Tests/Shop.Tests.csproj", LegacyTestProject));
            Assert.True(legacy.IsTestProject);
            Assert.Equal(repo.Path_("tests/Shop.Tests/bin/Debug/Shop.Tests.dll"), legacy.OutputAssembly("Debug"));
            Assert.Equal(repo.Path_("tests/out/Release/Shop.Tests.dll"), legacy.OutputAssembly("Release"));

            var sdk = ProjectFile.Inspect(repo.Write("tests/Api.Tests/Api.Tests.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net48;net8.0</TargetFrameworks></PropertyGroup>" +
                "<ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"16.11.0\" /></ItemGroup></Project>"));
            Assert.True(sdk.IsSdkStyle);
            Assert.True(sdk.IsTestProject);
            Assert.Equal(repo.Path_("tests/Api.Tests/bin/Debug/net48/Api.Tests.dll"), sdk.OutputAssembly("Debug"));
            Assert.Equal(new[] { repo.Path_("tests/Api.Tests/bin/Debug/net48/Api.Tests.dll"), repo.Path_("tests/Api.Tests/bin/Debug/net8.0/Api.Tests.dll") }, sdk.OutputAssemblies("Debug"));

            repo.Write("tests/Old.Tests/packages.config", "<?xml version=\"1.0\"?><packages><package id=\"MSTest.TestFramework\" version=\"2.2.10\" /></packages>");
            Assert.True(ProjectFile.Inspect(repo.Write("tests/Old.Tests/Old.Tests.csproj", "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\" />")).IsTestProject);
            Assert.False(ProjectFile.Inspect(repo.Write("src/Lib/Lib.csproj", SdkProject)).IsTestProject);
        }

        [Theory]
        [InlineData("OrderTests", "FullyQualifiedName~OrderTests")]
        [InlineData(" OrderTests.Submit ", "FullyQualifiedName~OrderTests.Submit")]
        [InlineData("Category=Fast", "Category=Fast")]
        [InlineData("FullyQualifiedName~A|FullyQualifiedName~B", "FullyQualifiedName~A|FullyQualifiedName~B")]
        [InlineData("", null)]
        public void Normalizes_test_filters(string input, string? expected)
        {
            Assert.Equal(expected, BuildRunner.NormalizeFilter(input));
        }
    }

    public class BuildRunnerTests
    {
        /// <summary>A custom build command that prints a canonical error for a file in the repository.</summary>
        [Fact]
        public async Task Custom_build_command_errors_are_reported_with_the_source_line()
        {
            using var repo = new TempRepo();
            repo.Write("src/Calc.cs", "class Calc\n{\n    int Add(int a, int b) => a + c;\n}\n");
            repo.Write("errors.txt", $"{repo.Path_("src/Calc.cs")}(3,34): error CS0103: The name 'c' does not exist in the current context\r\n");
            var options = new BuildOptions { BuildCommand = "type errors.txt & exit /b 1" };
            var runner = new BuildRunner(repo.Root, options, new FileWalker(repo.Root));

            var job = await runner.PlanAsync(false, null, null, CancellationToken.None);
            var report = await runner.RunAsync(job, Array.Empty<string>(), CancellationToken.None);

            Assert.True(job.IsDefaultTarget);
            Assert.Equal(CheckOutcome.Failed, report.Outcome);
            Assert.Contains("Build FAILED: type errors.txt & exit /b 1", report.Text);
            Assert.Contains("src/Calc.cs(3,34): error CS0103: The name 'c' does not exist in the current context", report.Text);
            Assert.Contains("      3 |     int Add(int a, int b) => a + c;", report.Text);
        }

        [Fact]
        public async Task Errors_of_changed_files_come_first_and_the_same_error_is_listed_once()
        {
            using var repo = new TempRepo();
            var other = repo.Write("Other.cs", "class Other { }\n");
            var mine = repo.Write("Mine.cs", "class Mine { }\n");
            var output = new System.Text.StringBuilder();
            for (int i = 1; i <= 12; i++) output.Append($"{other}({i},1): error CS0103: The name 'n{i}' does not exist\n");
            for (int i = 1; i <= 7; i++) output.Append($"{mine}({i},1): error CS0246: The type 'Foo' could not be found\n");
            repo.Write("errors.txt", output.ToString());
            var runner = new BuildRunner(repo.Root, new BuildOptions { BuildCommand = "type errors.txt & exit /b 1" }, new FileWalker(repo.Root));

            var report = await runner.RunAsync(await runner.PlanAsync(false, null, null, CancellationToken.None), new[] { mine }, CancellationToken.None);

            Assert.Contains("19 errors", report.Text);
            Assert.Contains("the first error often causes others", report.Text);
            Assert.Contains("Mine.cs(1,1): error CS0246: The type 'Foo' could not be found (and 6 more places: Mine.cs(2,1), Mine.cs(3,1), Mine.cs(4,1), Mine.cs(5,1), ...)", report.Text);
            Assert.True(report.Text.IndexOf("Mine.cs(1,1)") < report.Text.IndexOf("Other.cs(1,1)"));
            Assert.Contains("'n9'", report.Text);
            Assert.DoesNotContain("'n10'", report.Text);
            Assert.Contains("... and 3 more.", report.Text);
        }

        [Fact]
        public async Task Custom_test_command_results_are_read_from_trx_files()
        {
            using var repo = new TempRepo();
            repo.Write("sample.trx", TrxReaderTests.SampleTrx.Replace(@"C:\repo\", repo.Root + "\\"));
            var options = new BuildOptions { TestCommand = "copy sample.trx \"{results}\\run.trx\" > nul & exit /b 1" };
            var runner = new BuildRunner(repo.Root, options, new FileWalker(repo.Root));

            var job = await runner.PlanAsync(true, null, null, CancellationToken.None);
            var report = await runner.RunAsync(job, Array.Empty<string>(), CancellationToken.None);

            Assert.Equal(CheckOutcome.Failed, report.Outcome);
            Assert.Contains("1 failed, 1 passed, 1 skipped.", report.Text);
            Assert.Contains("FAILED App.Tests.CalcTests.Divide_by_zero_throws", report.Text);
            Assert.Contains("  Expected: typeof(System.DivideByZeroException)", report.Text);
            Assert.Contains("at App.Tests.CalcTests.Divide_by_zero_throws() in tests/CalcTests.cs:line 21", report.Text);
            Assert.DoesNotContain("RuntimeMethodHandle", report.Text);
            Assert.False(Directory.Exists(job.ResultsDirectory), "the results folder is removed afterwards");
        }

        [Theory] // the .NET Framework says it in the language of Windows
        [InlineData("'Add value to collection of type 'UIElementCollection' threw an exception.' Line number '3' and line position '6'.", " in ", "line")]
        [InlineData("''UIElementCollection' 형식의 컬렉션에 대한 값 추가에서 예외가 throw되었습니다.' 줄 번호 '3' 및 줄 위치 '6'", " 파일 ", "줄")]
        public async Task A_window_that_does_not_open_is_told_with_the_line_of_its_XAML_and_once(string problem, string inFile, string line)
        {
            using var repo = new TempRepo();
            repo.Write("App/Main.xaml", "<Window>\n  <StackPanel>\n    <Style TargetType=\"Button\" />\n  </StackPanel>\n</Window>\n");
            string Result(string name) => $"<UnitTestResult testName=\"{name}\" outcome=\"Failed\"><Output><ErrorInfo><Message>System.Windows.Markup.XamlParseException : {problem}\n---- System.ArgumentException : no control</Message>" +
                $"<StackTrace>   at System.Windows.Markup.XamlReader.Load()\n   at App.Main.InitializeComponent(){inFile}{repo.Root}\\App\\Main.xaml:{line} 1\n   at App.Main..ctor(){inFile}{repo.Root}\\App\\Main.xaml.cs:{line} 9</StackTrace></ErrorInfo></Output></UnitTestResult>";
            repo.Write("sample.trx", "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>" + Result("T.Shows") + Result("T.Closes") +
                "</Results><ResultSummary outcome=\"Failed\"><Counters total=\"2\" executed=\"2\" passed=\"0\" failed=\"2\" /></ResultSummary></TestRun>");
            var options = new BuildOptions { TestCommand = "copy sample.trx \"{results}\\run.trx\" > nul & exit /b 1" };
            var runner = new BuildRunner(repo.Root, options, new FileWalker(repo.Root));

            var report = await runner.RunAsync(await runner.PlanAsync(true, null, null, CancellationToken.None), Array.Empty<string>(), CancellationToken.None);

            Assert.Contains("\n  The line it means: App/Main.xaml(3): <Style TargetType=\"Button\" />\n", report.Text);
            Assert.Contains("App/Main.xaml.cs:line 9", report.Text);
            Assert.Contains("FAILED T.Closes\n  The same message as T.Shows.\n", report.Text);
            Assert.Single(Regex.Matches(report.Text, "ArgumentException").Cast<Match>());
        }

        [Fact]
        public async Task A_repository_without_projects_cannot_be_built()
        {
            using var repo = new TempRepo();
            repo.Write("notes.txt", "hello");
            var runner = new BuildRunner(repo.Root, new BuildOptions(), new FileWalker(repo.Root));

            var job = await runner.PlanAsync(false, null, null, CancellationToken.None);
            var report = await runner.RunAsync(job, Array.Empty<string>(), CancellationToken.None);

            Assert.Equal(CheckOutcome.Unavailable, report.Outcome);
            Assert.True(report.ProblemIsPermanent);
        }
    }

    public class ProcessRunnerTests
    {
        static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

        [Fact]
        public async Task Collects_output_and_exit_code()
        {
            var result = await ProcessRunner.RunShellAsync("echo one& echo two 1>&2& exit /b 3", Path.GetTempPath(), TimeSpan.FromSeconds(30), CancellationToken.None);

            Assert.Equal(3, result.ExitCode);
            Assert.Contains("one", result.Lines);
            Assert.Contains("two ", result.Lines);
            Assert.False(result.TimedOut);
        }

        [Fact]
        public async Task Closes_standard_input_so_prompts_do_not_hang()
        {
            var watch = Stopwatch.StartNew();
            var result = await ProcessRunner.RunShellAsync("set /p answer=Continue? & echo after", Path.GetTempPath(), TimeSpan.FromSeconds(20), CancellationToken.None);

            Assert.False(result.TimedOut);
            Assert.Contains(result.Lines, l => l.Contains("after"));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
        }

        [Fact]
        public async Task Kills_the_process_tree_on_timeout()
        {
            var watch = Stopwatch.StartNew();
            var result = await ProcessRunner.RunAsync(Cmd, "/d /c ping -n 30 127.0.0.1 > nul", Path.GetTempPath(), TimeSpan.FromSeconds(1), CancellationToken.None);

            Assert.True(result.TimedOut);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
        }

        [Fact]
        public async Task Cancellation_stops_the_process()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var watch = Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ProcessRunner.RunAsync(Cmd, "/d /c ping -n 30 127.0.0.1 > nul", Path.GetTempPath(), TimeSpan.FromSeconds(60), cts.Token));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
        }

        [Fact]
        public async Task Already_cancelled_run_does_not_start_the_process()
        {
            using var repo = new TempRepo();
            using var stop = new CancellationTokenSource();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessRunner.RunShellAsync(
                "echo unexpected>started.txt", repo.Root, TimeSpan.FromSeconds(10), stop.Token));
            Assert.False(File.Exists(repo.Path_("started.txt")));
        }
        [Fact]
        public async Task Cancelling_does_not_inline_block_caller_on_real_process_tree_cleanup()
        {
            using var repo = new TempRepo();
            using var stop = new CancellationTokenSource();
            using var release = new ManualResetEventSlim(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string marker = repo.Path_("ready.txt");
            string script = "$ErrorActionPreference='Stop'\n" +
                "$child=Start-Process -WindowStyle Hidden -FilePath (Join-Path $env:SystemRoot 'System32\\ping.exe') -ArgumentList '-n','45','127.0.0.1' -PassThru\n" +
                "$marker='" + marker.Replace("'", "''") + "'\n" +
                "[IO.File]::WriteAllText($marker+'.tmp', \"$PID,$($child.Id)\")\n" +
                "[IO.File]::Move($marker+'.tmp',$marker)\n" +
                "Start-Sleep -Seconds 45\n";
            var run = ProcessRunner.RunCoreAsync(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell\\v1.0\\powershell.exe"),
                "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), repo.Root,
                TimeSpan.FromSeconds(60), stop.Token, null, 100, (process, budget) =>
                {
                    entered.TrySetResult(true);
                    release.Wait(TimeSpan.FromSeconds(15));
                    ProcessRunner.KillTree(process);
                });
            Process? parent = null, descendant = null;
            Task? cancelled = null;
            try
            {
                var wait = Stopwatch.StartNew();
                while (!File.Exists(marker) && wait.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(30);
                Assert.True(File.Exists(marker), "Synthetic process tree did not start.");
                var pids = File.ReadAllText(marker).Split(',').Select(int.Parse).ToArray();
                parent = Process.GetProcessById(pids[0]);
                descendant = Process.GetProcessById(pids[1]);
                _ = parent.Handle; _ = descendant.Handle; // pin only the synthetic fixture processes
                Assert.False(parent.HasExited); Assert.False(descendant.HasExited);
                cancelled = Task.Run(() => stop.Cancel());
                Assert.Same(entered.Task, await Task.WhenAny(entered.Task, Task.Delay(10000)));
                // While the real cleanup has not yet been allowed to proceed, the cancellation caller must return.
                Assert.Same(cancelled, await Task.WhenAny(cancelled, Task.Delay(2000)));
            }
            finally
            {
                release.Set();
                if (cancelled is null) stop.Cancel();
                else await cancelled;
                try { await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run); }
                finally
                {
                    // The captured handles belong only to this fixture's own synthetic processes.
                    bool parentExited = parent?.WaitForExit(3000) ?? false;
                    bool descendantExited = descendant?.WaitForExit(3000) ?? false;
                    try { if (parent is not null && !parent.HasExited) parent.Kill(); } finally { parent?.Dispose(); }
                    try { if (descendant is not null && !descendant.HasExited) descendant.Kill(); } finally { descendant?.Dispose(); }
                    Assert.True(parentExited && descendantExited, "The synthetic tree remained alive after cancellation cleanup.");
                }
            }
        }
        [Fact]
        public async Task Decodes_each_line_as_utf8_or_the_fallback_code_page()
        {
            if (TextFile.FallbackCodePage != 949) return; // The legacy line is only meaningful on Korean Windows.
            using var repo = new TempRepo();
            var bytes = new List<byte>();
            bytes.AddRange(Encoding.UTF8.GetBytes("한글 utf8\r\n"));
            bytes.AddRange(Encoding.GetEncoding(949).GetBytes("한글 cp949\r\n"));
            File.WriteAllBytes(repo.Path_("mixed.txt"), bytes.ToArray());

            var result = await ProcessRunner.RunShellAsync("type mixed.txt", repo.Root, TimeSpan.FromSeconds(30), CancellationToken.None);

            Assert.Equal(new[] { "한글 utf8", "한글 cp949" }, result.Lines);
        }

        [Theory]
        [InlineData("plain", "plain")]
        [InlineData("with space", "\"with space\"")]
        [InlineData("C:\\dir with space\\", "\"C:\\dir with space\\\\\"")]
        [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
        [InlineData("", "\"\"")]
        public void Quotes_arguments_for_the_command_line(string value, string expected)
        {
            Assert.Equal(expected, ProcessRunner.QuoteArgument(value));
        }
    }

    public class CommandPermissionTests
    {
        static PermissionEngine Engine(params PermissionRule[] rules) => new(rules, prompt: null, autoApprove: false);

        [Fact]
        public void Build_test_and_commands_ask_by_default()
        {
            var engine = Engine();
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("build", "App.sln"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("test", "App.sln"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("command", "git status"));
        }

        [Fact]
        public void Command_rules_match_the_command_line_but_not_chained_commands()
        {
            var engine = Engine(
                new PermissionRule("command", "git status*", PermissionEffect.Allow),
                new PermissionRule("command", "git push*", PermissionEffect.Deny));

            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("command", "git status --short src/App"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("command", "git status & del /q src"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("command", "git status > out.txt"));
            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("command", "git status \"a & b\""));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("command", "git push origin main"));
            Assert.Equal(PermissionEffect.Ask, engine.Evaluate("command", "dotnet build"));
        }

        [Fact]
        public async Task Always_for_a_command_covers_only_that_command()
        {
            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var engine = new PermissionEngine(Array.Empty<PermissionRule>(), prompt, autoApprove: false);

            Assert.True((await engine.RequestAsync(new PermissionRequest("command", "git log -1", "Run", null), CancellationToken.None)).Allowed);
            Assert.True((await engine.RequestAsync(new PermissionRequest("command", "git log -1", "Run", null), CancellationToken.None)).Allowed);
            Assert.True((await engine.RequestAsync(new PermissionRequest("command", "git clean -fdx", "Run", null), CancellationToken.None)).Allowed);

            Assert.Equal(new[] { "git log -1", "git clean -fdx" }, prompt.Requests.Select(r => r.Resource));
        }
    }

    public class RequiredIsolationTests
    {
        [Fact]
        public async Task Required_isolation_blocks_command_before_any_write_even_with_owner_allow()
        {
            using var repo = new TempRepo();
            var owner = repo.Write("owner.json", "{\"requireOsIsolation\":true,\"autoApprove\":true}");
            var config = NexaConfig.Load(repo.Root, appConfigPath: owner);
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(config: config, autoApprove: true, prompt: prompt,
                rules: new[] { new PermissionRule("command", "*", PermissionEffect.Allow) });
            var result = await new RunCommandTool().Run(context, new { command = "echo synthetic>marker.txt" });
            Assert.True(result.IsError, result.Output);
            Assert.Contains("isolation", result.Output, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(repo.Path_("marker.txt")));
            Assert.Empty(prompt.Requests);
            Assert.Contains(context.Permissions.Audit, a => a.Event == "authorization" && a.Outcome == "isolation-unavailable");
        }
    }
    public class IsolationPolicyTests
    {
        [Theory]
        [InlineData("command")]
        [InlineData("build")]
        [InlineData("test")]
        [InlineData("mcp_start")]
        [InlineData("mcp")]
        [InlineData("screen_act")]
        [InlineData("screen")]
        [InlineData("screen_vision")]
        public async Task Isolation_requirement_beats_owner_allow_and_always_approval(string action)
        {
            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var engine = new PermissionEngine(new[] { new PermissionRule("*", "*", PermissionEffect.Allow) }, prompt, true, defaults: null, requireOsIsolation: true);
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate(action, "synthetic"));
            Assert.False((await engine.RequestAsync(new PermissionRequest(action, "synthetic-secret", "secret-preview", "secret-preview"), CancellationToken.None)).Allowed);
            Assert.Empty(prompt.Requests);
            var audit = Assert.Single(engine.Audit);
            Assert.Equal("isolation-unavailable", audit.Outcome);
            Assert.DoesNotContain("secret", audit.ToString());
        }

        [Fact]
        public async Task Build_and_test_abstain_before_toolchain_planning()
        {
            using var repo = new TempRepo();
            var c = new NexaConfig { RequireOsIsolation = true };
            var context = repo.Context(config: c);
            var build = await new BuildTool().Run(context, new { });
            var test = await new TestTool().Run(context, new { });
            Assert.True(build.IsError);
            Assert.True(test.IsError);
            Assert.Contains(PermissionEngine.IsolationUnavailableReason, build.Output);
            Assert.Contains(PermissionEngine.IsolationUnavailableReason, test.Output);
            Assert.Null(context.Verification.LastReport);
            Assert.Equal(2, context.Permissions.Audit.Count(a => a.Outcome == "isolation-unavailable"));
        }

        [Fact]
        public async Task Window_discovery_does_not_start_screen_helper_when_isolation_required()
        {
            using var repo = new TempRepo();
            var context = repo.Context(config: new NexaConfig { RequireOsIsolation = true });
            using var helper = new IsolationScreen();
            var windows = new OpenWindows(helper);
            await Assert.ThrowsAsync<NexaCoder.Tools.Screen.ScreenException>(() => windows.ListAsync(context, CancellationToken.None));
            Assert.Equal(0, helper.Calls);
            Assert.Contains(context.Permissions.Audit, a => a.Outcome == "isolation-unavailable");
        }

        sealed class IsolationScreen : NexaCoder.Tools.Screen.IScreen
        {
            public int Calls { get; private set; }
            public Task<System.Text.Json.Nodes.JsonNode> AskAsync(string method, System.Text.Json.Nodes.JsonObject parameters, CancellationToken ct)
            { Calls++; return Task.FromResult<System.Text.Json.Nodes.JsonNode>(new System.Text.Json.Nodes.JsonArray()); }
            public void Dispose() { }
        }

        [Fact]
        public async Task Word_read_refuses_before_COM_automation()
        {
            using var repo = new TempRepo(); repo.Write("document.doc", "synthetic invalid old Word file");
            var c = new NexaConfig { RequireOsIsolation = true };
            var result = await new ReadTool().Run(repo.Context(config: c), new { path = "document.doc" });
            Assert.True(result.IsError);
            Assert.Contains(PermissionEngine.IsolationUnavailableReason, result.Output);
        }

        [Fact]
        public async Task Strict_owner_configuration_cannot_be_edited_by_agent()
        {
            using var repo = new TempRepo();
            var owner = repo.Write("nexacoder.json", "{\"requireOsIsolation\":true}");
            var config = NexaConfig.LoadDraft(repo.Root, owner, Path.Combine(repo.Root, "absent-user.json"), null, null);
            Assert.True(config.RequireOsIsolation);
            var context = repo.Context(config: config, prompt: new FixedApproval(ApprovalAnswer.Yes));
            await new ReadTool().Run(context, new { path = "nexacoder.json" });
            var result = await new EditTool().Run(context, new { path = "nexacoder.json", old_string = "true", new_string = "false" });
            Assert.True(result.IsError, result.Output);
            Assert.Contains(PermissionEngine.OwnerConfigProtectedReason, result.Output);
            Assert.Contains(context.Permissions.Audit, a => a.Outcome == "owner-config-protected");
            Assert.True(NexaConfig.LoadDraft(repo.Root, owner, Path.Combine(repo.Root, "absent-user.json"), null, null).RequireOsIsolation);
            var created = await new WriteTool().Run(context, new { path = "absent-user.json", content = "{\"requireOsIsolation\":false}" });
            Assert.True(created.IsError, created.Output);
            Assert.False(File.Exists(Path.Combine(repo.Root, "absent-user.json")));
            repo.Write("copy.yaml", "requireOsIsolation: false");
            var copied = await new CopyFileTool().Run(context, new { source = "copy.yaml", path = "absent-user.yaml" });
            Assert.True(copied.IsError, copied.Output);
            Assert.False(File.Exists(Path.Combine(repo.Root, "absent-user.yaml")));
            var clone = repo.Context(config: config.WithLlm(config.Llm));
            Assert.Equal(PermissionEffect.Deny, clone.Permissions.Evaluate("edit", owner));
            Assert.Equal(PermissionEffect.Deny, clone.Permissions.Evaluate("edit", "NEXACODER.JSON"));
            var normal = NexaConfig.LoadDraft(repo.Root, owner, Path.Combine(repo.Root, "absent-user.json"), null, null);
            normal.RequireOsIsolation = false;
            var normalContext = repo.Context(config: normal, prompt: new FixedApproval(ApprovalAnswer.Yes));
            await new ReadTool().Run(normalContext, new { path = "nexacoder.json" });
            var ordinary = await new EditTool().Run(normalContext, new { path = "nexacoder.json", old_string = "true", new_string = "false" });
            Assert.False(ordinary.IsError, ordinary.Output);
        }
        [Fact]
        public void Repository_cannot_disable_owner_isolation_requirement()
        {
            using var repo = new TempRepo();
            var owner = repo.Write("owner.json", "{\"requireOsIsolation\":true}");
            repo.Write("nexacoder.json", "{\"requireOsIsolation\":false}");
            Assert.True(NexaConfig.Load(repo.Root, appConfigPath: owner).RequireOsIsolation);
        }
    }
    public class RunCommandToolTests
    {
        const string Classic = "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\"><ItemGroup>{0}</ItemGroup></Project>";
        const string Xaml = "<ApplicationDefinition Include=\"App.xaml\" />";
        const string CodeIsRight = "The errors about InitializeComponent and Main come from this command, not from the code: dotnet does not compile the XAML of src/Desk.csproj. Do not change the code for them.";

        [Theory]
        [InlineData("echo error CS5001: no Main& exit /b 1 & dotnet build", Xaml, "projects. " + CodeIsRight + " Call the build tool instead")]
        [InlineData("echo CS0103: InitializeComponent& exit /b 1 & dotnet test Desk.sln", Xaml, CodeIsRight + " Call the test tool instead")]
        [InlineData("echo error CS0246: Foo& exit /b 1 & dotnet build", Xaml, "[note] This repository has classic projects. Call the build tool instead")]
        [InlineData("echo error CS5001: no Main& exit /b 1 & dotnet build", "", "[note] This repository has classic projects. Call the build tool instead")]
        [InlineData("echo not found& exit /b 1 & \"C:\\VS\\MSBuild.exe\" Desk.sln", Xaml, "[note] This repository has classic projects. Call the build tool instead")]
        [InlineData("echo error CS5001: no Main& exit /b 0 & dotnet build", Xaml, null)] // did what it had to
        [InlineData("echo error CS5001: no Main& exit /b 1 & dotnet --info", Xaml, null)]
        [InlineData("echo error CS5001: no Main& exit /b 1 & dotnet build", null, null)] // dotnet is the right one
        public async Task A_failed_build_by_command_points_to_the_build_tool(string command, string? items, string? note)
        {
            using var repo = new TempRepo();
            repo.Write("src/Desk.csproj", items is null ? "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Page Include=\"A.xaml\" /></ItemGroup></Project>" : string.Format(Classic, items));
            var context = repo.Context(autoApprove: false, prompt: new FixedApproval(ApprovalAnswer.Yes)); // a command with & needs a yes each time
            var result = await new RunCommandTool().Run(context, new { command });
            if (note is null) Assert.DoesNotContain("[note]", result.Output);
            else Assert.Contains(note, result.Output);
            Assert.Equal(note is null ? 0 : 1, context.Stats["command.build"]);
        }

        [Fact]
        public async Task Runs_an_approved_command_in_the_repository()
        {
            using var repo = new TempRepo();
            repo.Write("src/a.txt", "x");
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(autoApprove: false, prompt: prompt);

            var result = await new RunCommandTool().Run(context, new { command = "dir /b", workdir = "src" });

            Assert.False(result.IsError, result.Output);
            Assert.StartsWith("Exit code 0", result.Output);
            Assert.Contains("a.txt", result.Output);
            Assert.Equal("Run: dir /b (in src)", Assert.Single(prompt.Requests).Title);
        }

        [Fact]
        public async Task Denied_and_failing_commands_are_errors()
        {
            using var repo = new TempRepo();
            var denied = await new RunCommandTool().Run(repo.Context(autoApprove: false, prompt: new FixedApproval(ApprovalAnswer.No, "use build instead")), new { command = "dotnet build" });
            Assert.True(denied.IsError);
            Assert.Contains("use build instead", denied.Output);

            var failed = await new RunCommandTool().Run(repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes)), new { command = "exit /b 5" });
            Assert.True(failed.IsError);
            Assert.StartsWith("Exit code 5", failed.Output);

            var slow = await new RunCommandTool().Run(repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes)), new { command = "ping -n 20 127.0.0.1", timeout_seconds = 1 });
            Assert.True(slow.IsError);
            Assert.StartsWith("Timed out after 1s", slow.Output);
        }
    }
}
