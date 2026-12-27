using System;
using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>An edit that changes nothing is answered with the line of the file where the last check failed.</summary>
    public class FailingLineTests
    {
        const string Tests = "class T\n{\n    void M()\n    {\n        Buy(999);\n        Equal(Gold, grade);\n\n        Buy(300);\n        Equal(Silver, grade);\n    }\n}\n";

        static async Task<(TempRepo Repo, ToolContext Context)> Failed(bool test = true, int line = 9)
        {
            var repo = new TempRepo();
            var path = repo.Write("tests/T.cs", Tests);
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "tests/T.cs" });
            var report = new CheckReport(CheckOutcome.Failed, "failed");
            if (test)
            {
                report.Tests = new TestRunSummary { Failed = 1 };
                report.Tests.Failures.Add(new TestCaseResult("T.M", "Failed", "Assert.Equal() Failure\r\nExpected: Silver\r\nActual:   Gold", $"   at Xunit.Assert.Equal() in /_/src/Asserts.cs:line 9\r\n   at T.M() in {repo.Path_("tests/T.cs")}:line {line}", null));
            }
            else
            {
                report.Diagnostics = new[] { new BuildDiagnostic("error", "CS0103", "The name 'Silver' does not exist", repo.Path_("tests/T.cs"), line, 15, null, null) };
            }

            context.Verification.Record(new CheckJob { IsTest = test }, report, context.Backups.Version);
            return (repo, context);
        }

        static Task<ToolResult> Same(ToolContext context, string text) => new EditTool().Run(context, new { path = "tests/T.cs", old_string = text, new_string = text });

        [Fact]
        public async Task The_line_that_failed_is_shown_when_the_edit_is_for_others()
        {
            var (repo, context) = await Failed();
            using (repo)
            {
                var result = await Same(context, "        Buy(999);\n        Equal(Gold, grade);\n");

                Assert.True(result.IsError);
                Assert.Contains("identical. Nothing was changed. The last test run failed at line 9, not at the lines of this edit (5-6). Assert.Equal() Failure Expected: Silver Actual: Gold", result.Output);
                Assert.Contains("\n    8|         Buy(300);\n    9|         Equal(Silver, grade);\n   10|     }\n", result.Output);
                Assert.DoesNotContain("find_references", result.Output);
            }
        }

        [Fact]
        public async Task An_edit_of_the_very_line_is_told_to_make_a_difference()
        {
            var (repo, context) = await Failed();
            using (repo) Assert.Contains("failed at line 9, which is one of these lines: new_string has to be different there", (await Same(context, "        Buy(300);\n        Equal(Silver, grade);")).Output);
        }

        [Fact]
        public async Task A_build_error_is_shown_too()
        {
            var (repo, context) = await Failed(test: false);
            using (repo) Assert.Contains("The last build failed at line 9, not at the lines of this edit (5-5). CS0103: The name 'Silver' does not exist", (await Same(context, "Buy(999);")).Output);
        }

        [Fact]
        public async Task Without_a_failure_in_this_file_the_other_code_is_named()
        {
            // The file is shorter now, or it changed after the test run, or the test is in another file.
            var (repo, context) = await Failed(line: 40);
            using (repo) Assert.Contains("its cause is in other code", (await Same(context, "Buy(999);")).Output);

            (repo, context) = await Failed();
            using (repo)
            {
                Assert.False((await new EditTool().Run(context, new { path = "tests/T.cs", old_string = "Buy(300);", new_string = "Buy(200);" })).IsError);
                Assert.Contains("Nothing was built since you changed tests/T.cs, so what is left to do is a guess: call test now", (await Same(context, "Buy(999);")).Output);
            }

            (repo, context) = await Failed();
            using (repo)
            {
                repo.Write("src/A.cs", "class A { int x; }\n");
                await new ReadTool().Run(context, new { path = "src/A.cs" });
                Assert.Contains("its cause is in other code", (await new EditTool().Run(context, new { path = "src/A.cs", old_string = "int x;", new_string = "int x;" })).Output);
            }
        }
    }
}
