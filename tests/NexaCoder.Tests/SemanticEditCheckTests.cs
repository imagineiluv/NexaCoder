using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Text;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Errors that only a compiler sees are reported with the edit that caused them.</summary>
    public class SemanticEditCheckTests
    {
        const string Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>";
        const string Order = "namespace Shop\n{\n    public class Order\n    {\n        public int TotalPrice { get; set; }\n        public void Submit() { }\n        public static Order Create() => new Order();\n    }\n}\n";
        const string User = "namespace Shop\n{\n    class User\n    {\n        int Get(Order order)\n        {\n            return 0;\n        }\n    }\n}\n";

        static async Task<(TempRepo Repo, ToolContext Context)> OpenAsync(string user = User, string project = Project, NexaConfig? config = null)
        {
            var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", project);
            repo.Write("Shop/Order.cs", Order);
            repo.Write("Shop/User.cs", user);
            var context = repo.Context(config: config);
            await new ReadTool().Run(context, new { path = "Shop/User.cs" });
            return (repo, context);
        }

        static Task<ToolResult> EditAsync(ToolContext context, string oldText, string newText, SemanticEditCheck? check = null) =>
            new EditTool(check ?? new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "Shop/User.cs", old_string = oldText, new_string = newText });

        /// <summary>
        /// Remove had become TryRemove, and the build named the first of two places in a file. An 8B model corrected that one, was not told of the other,
        /// and sent the same edit six times until it was stopped.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task What_the_last_build_named_in_a_file_is_said_until_it_is_gone(bool built)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", Project);
            repo.Write("Shop/Stock.cs", "class Stock\n{\n    public bool TryRemove(string name) => name.Length > 0;\n}\n");
            var file = repo.Write("Shop/A.cs", "class A\n{\n    void One(Stock stock) => stock.Remove(\"Pen\");\n    void Two(Stock stock) => stock.Remove(\"Ink\");\n}\n");
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Shop/A.cs" });
            if (built)
            {
                var report = new CheckReport(CheckOutcome.Failed, "Build FAILED") { Diagnostics = new[] { new BuildDiagnostic("error", "CS1061", "no Remove", file, 3, 36, null, null) } };
                context.Verification.Record(new CheckJob { Display = "fake", IsDefaultTarget = true }, report, context.Backups.Version);
            }

            object one = new { path = "Shop/A.cs", old_string = "stock.Remove(\"Pen\")", new_string = "stock.TryRemove(\"Pen\")" };
            var edited = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, one);
            Assert.False(edited.IsError);
            Assert.Equal(built, edited.Output.Contains("\nWARNING: this file still does not compile:\n  line 4: CS1061"));

            var again = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, one);
            Assert.True(again.IsError);
            Assert.Contains("This edit is made already", again.Output);
            Assert.Contains("Shop/A.cs does not compile yet:\n  line 4: CS1061", again.Output);

            var other = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "Shop/A.cs", old_string = "stock.Remove(\"Ink\")", new_string = "stock.TryRemove(\"Ink\")" });
            Assert.DoesNotContain("WARNING", other.Output);
        }

        [Fact]
        public async Task A_member_that_does_not_exist_is_reported_with_the_real_name()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var result = await EditAsync(context, "return 0;", "order.Send();\n            Order.Creat();\n            return order.Totalprice;");

                Assert.False(result.IsError);
                Assert.Contains("adds compile errors", result.Output);
                Assert.Contains("line 9: CS1061", result.Output);
                Assert.Contains("> return order.Totalprice;", result.Output);
                Assert.Contains("Did you mean TotalPrice?", result.Output);
                Assert.Contains("line 8: CS0117", result.Output);
                Assert.Contains("Did you mean Create?", result.Output);
                Assert.Contains("Order (Order.cs) has: int TotalPrice; void Submit(); Order Create().", result.Output);
                Assert.Contains("Submit", result.Output);
                Assert.Equal(1, context.Stats[AgentStats.EditCompileErrors]);
            }
        }

        [Theory]
        [InlineData("stock.Select(pair => pair.Key).OrderBy(pair => pair.Key)", "pair is a string here: .Select(pair => pair.Key) before it gives that. It is the Key already: write pair instead of pair.Key.")]
        [InlineData("stock.Select(p => p.Key).Where(k => k != \"\").OrderBy(p => p.Value)", "p is a string here: .Select(p => p.Key) before it gives that. Put .OrderBy(...) before the .Select, or use p as it is now.")]
        [InlineData("stock.OrderBy(pair => pair.Keys).Select(pair => pair.Key)", "Did you mean Key?")]
        [InlineData("stock.Select(pair => pair.Key).GroupBy(k => k).Select(g => g.Value)", null)]
        public async Task What_a_select_gives_is_said(string code, string? hint)
        {
            var (repo, context) = await OpenAsync("using System.Collections.Generic;\nusing System.Linq;\n" + User.Replace("Order order", "Dictionary<string, int> stock"));
            using (repo)
            {
                var result = await EditAsync(context, "return 0;", $"return {code}.Count();");

                Assert.Contains("CS1061", result.Output);
                if (hint is not null) Assert.Contains(hint, result.Output);
                Assert.Equal(hint?.Contains(" here: ") == true, result.Output.Contains(" here: "));
            }
        }

        const string Service = "namespace Shop\n{\n    public class Service\n    {\n        int _paid;\n\n        public void Pay(int amount)\n        {\n            if (amount < 0) return;\n            _paid += amount;\n        }\n\n        public int Left() => 0;\n    }\n}\n";
        const string Pay = "        public void Pay(int amount)\n        {\n            if (amount < 0) return;\n            _paid += amount;\n        }\n";
        const string Cancel = "        public void Cancel(int amount)\n        {\n            if (amount < 0) return;\n            _paid -= amount;\n        }\n";

        static async Task<ToolContext> WithServiceAsync(TempRepo repo, ToolContext context)
        {
            repo.Write("Shop/Service.cs", Service);
            await new ReadTool().Run(context, new { path = "Shop/Service.cs" });
            return context;
        }

        /// <summary>Asked for an interface, an 8B model wrote the class again with fewer parameters. The file compiled, and the calls in other files failed.</summary>
        [Theory]
        [InlineData("public void Pay()", true)] // fewer
        [InlineData("public void Pay(int amount, string currency)", true)] // more
        [InlineData("public void Pay(int amount, string currency = \"\")", false)] // the calls still fit
        [InlineData("public void Pay(long amount)", false)] // as many: the compiler has to say
        [InlineData("public void Pay(params int[] amounts)", false)]
        [InlineData("public void Pay(int sum)", false)] // only the name
        [InlineData("public void Pay() { Pay(1); }\n        public void Pay(int amount)", false)] // an overload more
        public async Task Parameters_that_other_files_give_stay_unless_sent_again(string head, bool refuses)
        {
            var (repo, context) = await OpenAsync(User.Replace("return 0;", "new Service().Pay(1); return 0;"));
            using (repo)
            {
                await WithServiceAsync(repo, context);
                var check = new SemanticEditCheck(new SemanticWorkspace());
                context.Request = "Service를 정리해 주세요.";
                var code = Service.Replace("public void Pay(int amount)", head).Replace("if (amount < 0) return;", "").Replace("_paid += amount;", "_paid++;");
                foreach (bool whole in new[] { true, false })
                {
                    Task<ToolResult> Send() => whole
                        ? new WriteTool(check).Run(context, new { path = "Shop/Service.cs", content = code })
                        : new ReplaceSymbolTool(check).Run(context, new { path = "Shop/Service.cs", symbol = "Service", new_code = code });
                    var result = await Send();
                    Assert.Equal(refuses, result.IsError);
                    if (!refuses) return;
                    Assert.Contains("This would change what Pay in Shop/Service.cs takes, and the request does not ask for that:\n  Pay(int amount) would become " + head.Substring(12) + ", but Shop/User.cs (line 7) calls it as it is now.\nNothing was written.", result.Output);
                    Assert.Equal(Service, repo.Read("Shop/Service.cs"));
                    if (!whole) Assert.False((await Send()).IsError);
                }

                Assert.Equal(2, context.Stats[AgentStats.EditOtherParameters]);
            }
        }

        [Fact]
        public async Task A_request_that_speaks_of_parameters_may_change_them()
        {
            var (repo, context) = await OpenAsync(User.Replace("return 0;", "new Service().Pay(1); return 0;"));
            using (repo)
            {
                await WithServiceAsync(repo, context);
                context.Request = "Service.Pay에 통화 매개변수를 추가해 주세요.";
                var result = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "Shop/Service.cs", old_string = "Pay(int amount)", new_string = "Pay(int amount, string currency)" });
                Assert.False(result.IsError, result.Output);
            }
        }

        /// <summary>Asked to add Cancel, an 8B model wrote it over Pay. The file compiled, and it took the error in the tests for a missing Pay it could not find.</summary>
        [Theory]
        [InlineData("edit")]
        [InlineData("replace_symbol")]
        public async Task A_member_that_another_file_uses_is_not_overwritten_unless_sent_again(string tool)
        {
            var (repo, context) = await OpenAsync(User.Replace("return 0;", "new Service().Pay(1); return 0;"));
            using (repo)
            {
                await WithServiceAsync(repo, context);
                var check = new SemanticEditCheck(new SemanticWorkspace());
                Task<ToolResult> Send(string code) => tool == "edit"
                    ? new EditTool(check).Run(context, new { path = "Shop/Service.cs", old_string = Pay, new_string = code })
                    : new ReplaceSymbolTool(check).Run(context, new { path = "Shop/Service.cs", symbol = "Service.Pay", new_code = code });

                var refused = await Send(Cancel);
                Assert.True(refused.IsError);
                Assert.Contains("This would take method Pay out of Shop/Service.cs, but Shop/User.cs (line 7) still uses it. Nothing was written. To add Cancel, keep Pay:", refused.Output);
                Assert.Contains("rename_symbol", refused.Output);
                Assert.Equal(Service, repo.Read("Shop/Service.cs"));
                Assert.Equal(1, context.Stats[AgentStats.EditStillUsed]);

                Assert.False((await Send(Cancel)).IsError);
                Assert.DoesNotContain("Pay", repo.Read("Shop/Service.cs"));
                Assert.Equal(1, context.Stats[AgentStats.EditStillUsed]);
            }
        }

        [Theory]
        [InlineData("both")] // Pay stays
        [InlineData("unused")]
        [InlineData("moved")] // another file has it already
        [InlineData("signature")]
        public async Task Other_changes_of_members_are_made_at_once(string change)
        {
            var (repo, context) = await OpenAsync(change == "unused" ? User : User.Replace("return 0;", "new Service().Pay(1); return 0;"));
            using (repo)
            {
                await WithServiceAsync(repo, context);
                if (change == "moved") repo.Write("Shop/Payments.cs", "namespace Shop\n{\n    public class Payments\n    {\n        public void Pay(int amount) { }\n    }\n}\n");
                var code = change switch { "both" => Pay + "\n" + Cancel, "signature" => Pay.Replace("int amount", "long amount"), _ => Cancel };
                var result = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context, new { path = "Shop/Service.cs", old_string = Pay, new_string = code });
                Assert.False(result.IsError, result.Output);
                Assert.Equal(0, context.Stats[AgentStats.EditStillUsed]);
            }
        }

        /// <summary>Asked to add Temperature, an 8B model wrote it over Pressure, which nothing in the repository used.</summary>
        [Theory]
        [InlineData("주문 취소 기능을 추가해 주세요", "", true)]
        [InlineData("Add a way to cancel a payment.", "", true)]
        [InlineData("Pay 대신 쓸 Cancel을 만들어 주세요", "", false)] // named
        [InlineData("결제 메서드를 없애고 취소를 추가해 주세요", "", false)]
        [InlineData("주문 취소 기능을 추가해 주세요", "both", false)]
        [InlineData("주문 취소 기능을 추가해 주세요", "rename", false)]
        [InlineData("주문 취소 기능을 추가해 주세요", "private", false)]
        [InlineData("주문 취소 기능을 추가해 주세요", "own", false)] // this request has added it
        [InlineData("", "", false)]
        public async Task A_member_is_not_overwritten_by_another_one_unless_sent_again(string request, string how, bool refused)
        {
            var (repo, context) = await OpenAsync(User);
            using (repo)
            {
                await WithServiceAsync(repo, context);
                var tool = new EditTool(new SemanticEditCheck(new SemanticWorkspace()));
                var pay = Pay;
                if (how == "private")
                {
                    pay = Pay.Replace("public void", "void");
                    repo.Write("Shop/Service.cs", Service.Replace(Pay, pay));
                    await new ReadTool().Run(context, new { path = "Shop/Service.cs" });
                }

                if (how == "own")
                {
                    pay = Pay.Replace("Pay(", "Refund(").Replace("+=", "*=");
                    Assert.False((await tool.Run(context, new { path = "Shop/Service.cs", old_string = Pay, new_string = Pay + "\n" + pay })).IsError);
                }

                context.Request = request;
                var code = how switch { "both" => Pay + "\n" + Cancel, "rename" => Pay.Replace("Pay(", "Settle("), _ => Cancel.Replace("if (amount < 0) return;", "_paid = 0;") };
                var call = new { path = "Shop/Service.cs", old_string = pay, new_string = code };
                var result = await tool.Run(context, call);

                Assert.Equal(refused, result.IsError);
                Assert.Equal(refused ? 1 : 0, context.Stats[AgentStats.EditOverwritten]);
                if (!refused) return;
                Assert.Contains("This would write Cancel over method Pay in Shop/Service.cs, and the request does not say that Pay goes. Nothing was written. To add Cancel, keep Pay:", result.Output);
                Assert.Equal(Service, repo.Read("Shop/Service.cs"));
                Assert.False((await tool.Run(context, call)).IsError);
            }
        }

        [Fact]
        public async Task A_preview_of_such_an_edit_is_no_candidate_and_does_not_count_as_refused()
        {
            var (repo, context) = await OpenAsync(User.Replace("return 0;", "new Service().Pay(1); return 0;"));
            using (repo)
            {
                await WithServiceAsync(repo, context);
                var tool = new EditTool(new SemanticEditCheck(new SemanticWorkspace()));
                var call = new { path = "Shop/Service.cs", old_string = Pay, new_string = Cancel };
                var previews = new List<ChangePreview>();
                Assert.True((await tool.Run(context.ForPreview(previews), call)).IsError);
                Assert.Empty(previews);
                Assert.True((await tool.Run(context, call)).IsError);
                Assert.Equal(1, context.Stats[AgentStats.EditStillUsed]);
            }
        }

        [Fact]
        public async Task An_edit_that_changes_nothing_shows_why_the_file_does_not_compile()
        {
            var (repo, context) = await OpenAsync(User.Replace("return 0;", "return order.Totalprice;"));
            using (repo)
            {
                var edit = await EditAsync(context, "int Get(Order order)", "int Get(Order order)");
                Assert.True(edit.IsError);
                Assert.Contains("identical. Nothing was changed, and Shop/User.cs does not compile as it is:\n  line 7: CS1061", edit.Output);
                Assert.Contains("Did you mean TotalPrice?", edit.Output);
                Assert.DoesNotContain("other code", edit.Output);

                var symbol = await new ReplaceSymbolTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context,
                    new { path = "Shop/User.cs", symbol = "Get", new_code = "        int Get(Order order)\n        {\n            return order.Totalprice;\n        }" });
                Assert.Contains("has exactly this code already. Nothing was changed, and Shop/User.cs does not compile as it is", symbol.Output);

                Assert.False((await EditAsync(context, "order.Totalprice", "order.TotalPrice")).IsError);
                Assert.Contains("Nothing was built since you changed Shop/User.cs", (await EditAsync(context, "int Get(Order order)", "int Get(Order order)")).Output);
            }
        }

        [Fact]
        public async Task The_members_are_listed_also_when_a_name_is_similar()
        {
            const string stores = "using System.Collections.Generic;\nnamespace Shop\n{\n    public class Store<T>\n    {\n        public T Get(string id) => default(T);\n        public IEnumerable<T> All() => null;\n        protected void Load() { }\n    }\n" +
                "    public class OrderStore : Store<Order>\n    {\n        public OrderStore(int size) { }\n        public IEnumerable<Order> Open(string customerId) => All();\n    }\n}\n";
            var (repo, context) = await OpenAsync(User.Replace("int Get(Order order)", "int Get(Order order, OrderStore store)"));
            using (repo)
            {
                repo.Write("Shop/Stores.cs", stores);
                var result = await EditAsync(context, "return 0;", "store.GetByCustomer(\"a\");\n            store.GetOpen(\"b\");\n            return 0;");

                Assert.Contains("Did you mean Get?", result.Output);
                Assert.Contains("OrderStore (Stores.cs) has: IEnumerable<Order> Open(string customerId); Order Get(string id); IEnumerable<Order> All().", result.Output);
                Assert.Equal(result.Output.IndexOf("OrderStore (Stores.cs)"), result.Output.LastIndexOf("OrderStore (Stores.cs)"));
                Assert.DoesNotContain("Load", result.Output);
            }
        }

        [Theory]
        [InlineData("tests/*.cs", null, "tests/A.cs", "tests/deep/B.cs")]
        [InlineData("tests/**/*.cs", null, "tests/A.cs", "tests/deep/B.cs")]
        [InlineData("tests\\deep\\*.cs", null, "tests/deep/B.cs")]
        [InlineData("tests/deep/**", null, "tests/deep/B.cs", "tests/deep/c.txt")]
        [InlineData("tests/*", "*.txt", "tests/deep/c.txt")]
        [InlineData("*.txt", null, "tests/deep/c.txt")]
        public async Task A_wildcard_in_the_path_of_a_search_filters_the_files(string path, string? include, params string[] found)
        {
            using var repo = new TempRepo();
            foreach (var file in new[] { "src/S.cs", "tests/A.cs", "tests/deep/B.cs", "tests/deep/c.txt" }) repo.Write(file, "Credit\n");
            var result = await new GrepTool().Run(repo.Context(), new { pattern = "Credit", path, include, files_only = true });

            Assert.False(result.IsError);
            foreach (var file in new[] { "src/S.cs", "tests/A.cs", "tests/deep/B.cs", "tests/deep/c.txt" }) Assert.Equal(found.Contains(file), result.Output.Contains(file));
        }

        [Fact]
        public async Task A_file_named_after_a_type_in_another_file_leads_to_that_file()
        {
            using var repo = new TempRepo();
            repo.Write("Data/Stores.cs", "// class OrderStore is below\nclass Store { }\n\npublic sealed class OrderStore : Store { }\n");
            var context = repo.Context();

            Assert.Contains("The type OrderStore is in Data/Stores.cs, line 4", (await new ReadTool().Run(context, new { path = "Data/OrderStore.cs" })).Output);
            Assert.Contains("The type OrderStore is in Data/Stores.cs, line 4", (await new GlobTool().Run(context, new { pattern = "**/OrderStore.cs" })).Output);
            Assert.DoesNotContain("The type", (await new ReadTool().Run(context, new { path = "Data/Nothing.cs" })).Output);
            Assert.DoesNotContain("The type", (await new GlobTool().Run(context, new { pattern = "**/*Nothing.cs" })).Output);
        }

        [Fact]
        public async Task A_preview_says_whether_the_change_compiles_and_writes_nothing()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var previews = new List<ChangePreview>();
                await EditAsync(context.ForPreview(previews), "return 0;", "return order.Nope;");
                await EditAsync(context.ForPreview(previews), "return 0;", "return order.TotalPrice;");
                await EditAsync(context.ForPreview(previews), "return 0;", "return new StringBuilder().Length;"); // the edit adds the using directive

                Assert.Equal(new[] { true, false, false }, previews.Select(p => p.Breaks));
                Assert.Contains("return order.TotalPrice;", previews[1].After);
                Assert.Equal(User, repo.Read("Shop/User.cs"));
                Assert.Equal(0, context.Backups.Count);
                Assert.Equal(0, context.Stats[AgentStats.EditCompileErrors]);
            }
        }

        [Fact]
        public async Task A_missing_using_is_added_when_only_one_namespace_has_the_type()
        {
            var (repo, context) = await OpenAsync("// header\n" + User);
            using (repo)
            {
                repo.Write("Shop/Own.cs", "namespace Shop.Parts { public class Wheel { } }\n");
                var check = new SemanticEditCheck(new SemanticWorkspace());
                var result = await EditAsync(context, "return 0;", "var all = new List<Wheel>();\n            return Path.Combine(\"a\", \"b\").Length + all.Count;", check);
                Assert.Contains("using System.Collections.Generic; using Shop.Parts; using System.IO;", result.Output);
                Assert.DoesNotContain("WARNING", result.Output);
                Assert.StartsWith("// header\nusing System.Collections.Generic;\nusing System.IO;\nusing Shop.Parts;\n\nnamespace Shop\n", repo.Read("Shop/User.cs"));
                Assert.Matches(@"\n +12\| +var all = new List<Wheel>\(\);", result.Output);
                Assert.Equal(3, context.Stats[AgentStats.EditUsingAdded]);

                // Two namespaces have a Timer: the model has to say which.
                result = await EditAsync(context, "return Path", "Timer t = null;\n            return Path", check);
                Assert.Contains("A type of that name is in System.Threading, System.Timers", result.Output);

                var created = await new WriteTool(check).Run(context, new { path = "Shop/New.cs", content = "namespace Shop\n{\n    /// <summary>x</summary>\n    class New { StringBuilder b; [Obsolete] void M() { Nope.X(); } }\n}\n" });
                Assert.StartsWith("using System;\nusing System.Text;\n\nnamespace Shop\n", repo.Read("Shop/New.cs"));
                Assert.Contains("Nope", created.Output);

                context.Config.Agent.AutoUsing = false;
                result = await EditAsync(context, "Timer t = null;", "Regex r = null;", check);
                Assert.Contains("A type of that name is in System.Text.RegularExpressions", result.Output);
            }
        }

        [Theory]
        [InlineData("return new List<int> { 1 }.Where(n => n > 0).ToList().Count;", "System.Collections.Generic; using System.Linq;")]
        [InlineData("return (from n in new[] { 1 } where n > 0 select n).Count();", "System.Linq;")]
        [InlineData("return order.Twice() + (order?.Twice() ?? 0);", "Shop.Parts;")]
        public async Task The_using_of_an_extension_method_is_added(string code, string added)
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                repo.Write("Shop/Own.cs", "namespace Shop.Parts { public static class More { public static int Twice(this Order order) => 2 * order.TotalPrice; public static int Submits(this string s) => 1; } }\n");
                var result = await EditAsync(context, "return 0;", code);
                Assert.Contains("added what was missing at the top: using " + added, result.Output);
                Assert.DoesNotContain("WARNING", result.Output);

                // An extension of another type does not help.
                result = await EditAsync(context, code, "return order.Submits();");
                Assert.DoesNotContain("added what was missing", result.Output);
                Assert.Contains("does not contain a definition for 'Submits'", result.Output);
            }
        }

        [Fact]
        public async Task Only_errors_the_edit_added_are_reported_and_the_next_edit_starts_from_them()
        {
            var (repo, context) = await OpenAsync(User.Replace("return 0;", "Missing();\n            return 0;"));
            using (repo)
            {
                var check = new SemanticEditCheck(new SemanticWorkspace());
                var fine = await EditAsync(context, "return 0;", "return order.TotalPrice;", check);
                Assert.DoesNotContain("compile errors", fine.Output);

                var wrong = await EditAsync(context, "return order.TotalPrice;", "return \"x\";", check);
                Assert.Contains("CS0029", wrong.Output);
                Assert.DoesNotContain("CS0103", wrong.Output);

                var other = await EditAsync(context, "int Get(", "public int Get(", check);
                Assert.DoesNotContain("compile errors", other.Output);
            }
        }

        [Fact]
        public async Task A_change_in_another_file_is_seen()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var check = new SemanticEditCheck(new SemanticWorkspace());
                await new WriteTool(check).Run(context, new { path = "Shop/Extra.cs", content = "namespace Shop { static class Extra { public static int One(this Order o) => 1; } }\n" });
                var result = await EditAsync(context, "return 0;", "return order.One();", check);
                Assert.DoesNotContain("compile errors", result.Output);

                var created = await new WriteTool(check).Run(context, new { path = "Shop/Bad.cs", content = "namespace Shop { class Bad { Ordr x; } }\n" });
                Assert.Contains("CS0246", created.Output);
            }
        }

        [Fact]
        public async Task Language_features_newer_than_the_project_are_reported()
        {
            var (repo, context) = await OpenAsync();
            using (repo)
            {
                var result = await EditAsync(context, "namespace Shop\n{\n    class User", "namespace Shop\n{\n    record struct P(int X);\n    class User");
                Assert.Contains("CS8773", result.Output);
            }
        }

        [Fact]
        public async Task It_is_silent_when_it_cannot_tell()
        {
            // The other part of a partial class may be generated from XAML.
            var (repo, context) = await OpenAsync(User.Replace("class User", "partial class User"));
            using (repo) Assert.DoesNotContain("compile errors", (await EditAsync(context, "return 0;", "InitializeComponent();\n            return this.Button;")).Output);

            var off = new NexaConfig();
            off.Agent.SemanticCheck = "off";
            (repo, context) = await OpenAsync(config: off);
            using (repo) Assert.DoesNotContain("compile errors", (await EditAsync(context, "return 0;", "return order.Nope;")).Output);

            // Too slow.
            (repo, context) = await OpenAsync();
            using (repo)
            {
                var slow = new SemanticEditCheck(new SemanticWorkspace()) { TimeLimit = TimeSpan.Zero };
                Assert.DoesNotContain("compile errors", (await EditAsync(context, "return 0;", "return order.Nope;", slow)).Output);
            }
        }

        const string PortableProject = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>";

        [Fact]
        public async Task Linked_source_is_checked_in_every_project()
        {
            using var repo = new TempRepo();
            const string shared = "class Shared { int Read(Item item) => 0; }";
            repo.Write("Shared/Shared.cs", shared);
            repo.Write("A/A.csproj", PortableProject.Replace("</Project>", "<ItemGroup><Compile Include=\"../Shared/Shared.cs\" /></ItemGroup></Project>"));
            repo.Write("B/B.csproj", PortableProject.Replace("</Project>", "<ItemGroup><Compile Include=\"../Shared/Shared.cs\" /></ItemGroup></Project>"));
            repo.Write("A/Item.cs", "class Item { public int Count { get; } }");
            repo.Write("B/Item.cs", "class Item { public int Size { get; } }");
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "Shared/Shared.cs" });
            var result = await new EditTool(new SemanticEditCheck(new SemanticWorkspace())).Run(context,
                new { path = "Shared/Shared.cs", old_string = "=> 0", new_string = "=> item.Count" });
            Assert.Contains("B/B.csproj", result.Output.Replace('\\', '/'));
            Assert.Contains("CS1061", result.Output);
            Assert.Contains("Size", result.Output);
        }

        [Fact]
        public async Task Unavailable_linked_project_does_not_hide_confirmed_errors_or_make_valid_edit_fail()
        {
            using var repo = new TempRepo();
            repo.Write("Shared/Shared.cs", "class Shared { int Read(Item item) => 0; }");
            const string link = "<ItemGroup><Compile Include=\"../Shared/Shared.cs\" /></ItemGroup>";
            repo.Write("A/A.csproj", PortableProject.Replace("</Project>", link + "</Project>"));
            repo.Write("B/B.csproj", PortableProject.Replace("</Project>", link +
                "<ItemGroup><Reference Include=\"Gone\"><HintPath>lib/Gone.dll</HintPath></Reference></ItemGroup></Project>"));
            repo.Write("A/Item.cs", "class Item { public int Count { get; } }");
            repo.Write("B/Item.cs", "class Item { public int Size { get; } }");
            var context = repo.Context();
            context.Config.Agent.SemanticCheck = "reject";
            await new ReadTool().Run(context, new { path = "Shared/Shared.cs" });
            var tool = new EditTool(new SemanticEditCheck(new SemanticWorkspace()));
            var broken = await tool.Run(context, new { path = "Shared/Shared.cs", old_string = "=> 0", new_string = "=> item.Nope" });
            Assert.True(broken.IsError);
            Assert.Contains("CS1061", broken.Output);
            Assert.Contains("B/B.csproj", broken.Output.Replace('\\', '/'));
            Assert.Contains("Semantic check incomplete", broken.Output);
            var valid = await tool.Run(context, new { path = "Shared/Shared.cs", old_string = "=> 0", new_string = "=> item.Count" });
            Assert.False(valid.IsError);
            Assert.Contains("B/B.csproj", valid.Output.Replace('\\', '/'));
            Assert.Contains("Semantic check incomplete", valid.Output);
        }

        [Fact]
        public async Task Missing_reference_requires_a_build_but_does_not_refuse_the_edit()
        {
            var broken = PortableProject.Replace("</Project>", "<ItemGroup><Reference Include=\"Gone\"><HintPath>lib/Gone.dll</HintPath></Reference></ItemGroup></Project>");
            var (repo, context) = await OpenAsync(project: broken);
            using (repo)
            {
                context.Config.Agent.SemanticCheck = "reject";
                var edit = await EditAsync(context, "return 0;", "return order.TotalPrice;");
                Assert.False(edit.IsError);
                Assert.Contains("Semantic check incomplete", edit.Output);
                Assert.Contains("build", edit.Output);
                Assert.Null(new NextStep(context).After("edit", "Shop/User.cs", edit));
                Assert.Contains("return order.TotalPrice;", repo.Read("Shop/User.cs"));
            }
        }

        [Theory]
        [InlineData("public int TotalPrice { get; }", "CS0200")]
        [InlineData("public int TotalPrice { get; private set; }", "CS0272")]
        public async Task Invalid_property_assignment_points_to_real_member_and_does_not_suggest_changing_the_setter(string property, string diagnostic)
        {
            var (repo, context) = await OpenAsync(project: PortableProject);
            using (repo)
            {
                repo.Write("Shop/Order.cs", Order.Replace("public int TotalPrice { get; set; }", property));
                var edit = await EditAsync(context, "return 0;", "order.TotalPrice = 1; return 0;");
                Assert.Contains(diagnostic, edit.Output);
                Assert.Contains("Order.cs", edit.Output);
                Assert.Contains("existing constructor or domain method", edit.Output);
                Assert.Contains("Do not make the setter public", edit.Output);
            }
        }

        [Fact]
        public async Task Reject_mode_refuses_a_known_invented_member_without_writing()
        {
            var (repo, context) = await OpenAsync(project: PortableProject);
            using (repo)
            {
                context.Config.Agent.SemanticCheck = "reject";
                var edit = await EditAsync(context, "return 0;", "return order.Invented;");
                Assert.True(edit.IsError);
                Assert.Contains("CS1061", edit.Output);
                Assert.Contains("TotalPrice", edit.Output);
                Assert.Equal(User, repo.Read("Shop/User.cs"));
                Assert.Equal(0, context.Backups.Count);
            }
        }

        /// <summary>
        /// Before the first build of a new checkout no package is there, and a closed network may lack a library for good. The check said nothing then,
        /// so a model wrote a test with an error in it and heard of it from the build.
        /// </summary>
        [Theory]
        [InlineData("return order.Nope;", "CS1061")]
        [InlineData("return new Order { Nope = 1 }.TotalPrice;", "CS0117")]
        [InlineData("return Order.Nope();", "CS0117")]
        [InlineData("return new Order(5).TotalPrice;", "CS1729")]
        [InlineData("order.Submit(1); return 0;", "CS1501")]
        [InlineData("order.Fixed = 1; return 0;", "CS0200")]
        [InlineData("return order.Nope();", null)] // may be an extension method of what is missing
        [InlineData("return Gone.Count(order);", null)]
        [InlineData("return new Late().Nope;", null)] // its base type is missing
        [InlineData("return \"\";", null)]
        public async Task With_a_reference_missing_only_what_is_certain_is_said(string code, string? error)
        {
            var broken = Project.Replace("</PropertyGroup>", "</PropertyGroup><ItemGroup><Reference Include=\"Gone\"><HintPath>lib\\Gone.dll</HintPath></Reference></ItemGroup>");
            var (repo, context) = await OpenAsync(project: broken);
            using (repo)
            {
                repo.Write("Shop/Order.cs", Order.Replace("public void Submit() { }", "public void Submit() { }\n        public int Fixed { get; }"));
                repo.Write("Shop/Late.cs", "namespace Shop\n{\n    class Late : Gone.Base { }\n}\n");
                var output = (await EditAsync(context, "return 0;", code)).Output;
                if (error is null) Assert.DoesNotContain("compile errors", output);
                else Assert.Contains("line 7: " + error, output);
            }
        }

        [Fact]
        public void The_closest_names_come_first()
        {
            Assert.Equal(new[] { "SubmitAsync" }, NameSimilarity.Closest("Submit", new[] { "Cancel", "SubmitAsync", "Total" }));
            Assert.Equal("file_path", NameSimilarity.Closest("filePath", new[] { "path", "file_path" })[0]);
            Assert.Empty(NameSimilarity.Closest("Zebra", new[] { "Cancel", "Total" }));
        }

        [Fact]
        public async Task Incomplete_preview_does_not_trigger_repeated_model_votes_or_claim_it_compiles()
        {
            var project = PortableProject.Replace("</Project>", "<ItemGroup><Reference Include=\"Gone\"><HintPath>lib/Gone.dll</HintPath></Reference></ItemGroup></Project>");
            var (repo, context) = await OpenAsync(project: project);
            using (repo)
            {
                context.Config.Agent.EditVotes = 3;
                context.Config.Agent.AutoUsing = false;
                var tools = new ToolRegistry().Add(new EditTool(new SemanticEditCheck(new SemanticWorkspace())));
                var vote = EditVote.For("Fix the bug in total price", context.Config, tools, context);
                Assert.NotNull(vote);
                var first = new NexaCoder.Core.Llm.ChatResponse { ToolCalls = new[] { new NexaCoder.Core.Llm.ToolCall("id", "edit",
                    "{\"path\":\"Shop/User.cs\",\"old_string\":\"return 0;\",\"new_string\":\"return order.TotalPrice;\"}") } };
                int extra = 0;
                var result = await vote!.ChooseAsync(first, () => { extra++; return Task.FromResult(first); }, false,
                    NullAgentObserver.Instance, System.Threading.CancellationToken.None);
                Assert.Same(first, result);
                Assert.Equal(0, extra);
                Assert.Null(vote.Undecided);
                Assert.Equal(User, repo.Read("Shop/User.cs"));
                Assert.Equal(0, context.Backups.Count);
            }
        }

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 0)]
        public async Task Explicit_file_vote_bypass_distinguishes_complete_and_incomplete_semantic_previews(bool incomplete, int explicitVotes)
        {
            var project = incomplete ? PortableProject.Replace("</Project>", "<ItemGroup><Reference Include=\"Gone\"><HintPath>lib/Gone.dll</HintPath></Reference></ItemGroup></Project>") : PortableProject;
            var (repo, context) = await OpenAsync(project: project);
            using (repo)
            {
                context.Config.Agent.Profile = "small";
                context.Config.Agent.EditVotes = null;
                context.Config.Agent.AutoUsing = false;
                context.Config.Build.Verify = "test";
                var tools = new ToolRegistry().Add(new EditTool(new SemanticEditCheck(new SemanticWorkspace()))).Add(new TestTool());
                var vote = EditVote.For("Fix the bug in User.cs only.", context.Config, tools, context);
                Assert.NotNull(vote);
                var first = new NexaCoder.Core.Llm.ChatResponse { ToolCalls = new[] { new NexaCoder.Core.Llm.ToolCall("id", "edit",
                    "{\"path\":\"Shop/User.cs\",\"old_string\":\"return 0;\",\"new_string\":\"return order.TotalPrice;\"}") } };
                int extra = 0;
                var result = await vote!.ChooseAsync(first, () => { extra++; return Task.FromResult(first); }, false,
                    NullAgentObserver.Instance, System.Threading.CancellationToken.None);
                Assert.Same(first, result);
                Assert.Equal(0, extra);
                Assert.Equal(explicitVotes, context.Stats["edit.voteExplicitFile"]);
                Assert.Equal(User, repo.Read("Shop/User.cs"));
                Assert.Equal(0, context.Backups.Count);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Loose_source_location_votes_preserve_incomplete_compile_evidence(bool explicitlyNamed)
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Order.cs", Order);
            repo.Write("Shop/User.cs", User);
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Agent.EditVotes = explicitlyNamed ? (int?)null : 3;
            config.Build.Verify = "test";
            config.Agent.Profile = "small";
            var context = repo.Context(config: config);
            await new ReadTool().Run(context, new { path = "Shop/User.cs" });
            var tools = new ToolRegistry().Add(new EditTool(new SemanticEditCheck(new SemanticWorkspace()))).Add(new TestTool());
            var vote = EditVote.For(explicitlyNamed ? "Fix the bug in User.cs only." : "Fix the bug in total price", config, tools, context);
            Assert.NotNull(vote);
            var first = new NexaCoder.Core.Llm.ChatResponse { ToolCalls = new[] { new NexaCoder.Core.Llm.ToolCall("id", "edit",
                "{\"path\":\"Shop/User.cs\",\"old_string\":\"return 0;\",\"new_string\":\"return order.TotalPrice;\"}") } };
            int extra = 0;
            await vote!.ChooseAsync(first, () => { extra++; return Task.FromResult(first); }, false,
                NullAgentObserver.Instance, System.Threading.CancellationToken.None);
            Assert.True(extra > 0);
            Assert.Equal(0, context.Stats["edit.voteExplicitFile"]);
            Assert.Equal(User, repo.Read("Shop/User.cs"));
            var actual = await EditAsync(context, "return 0;", "return order.TotalPrice;");
            Assert.False(actual.IsError);
            Assert.Contains("Semantic check incomplete", actual.Output);
            Assert.Contains("Run the real project build", actual.Output);
        }

        [Fact]
        public async Task Multi_target_project_is_explicitly_incomplete_when_only_one_target_is_evaluated()
        {
            var project = PortableProject.Replace("<TargetFramework>net8.0</TargetFramework>", "<TargetFrameworks>net8.0;net7.0</TargetFrameworks>");
            var (repo, context) = await OpenAsync(project: project);
            using (repo)
            {
                context.Config.Agent.SemanticCheck = "reject";
                var result = await EditAsync(context, "return 0;", "return order.TotalPrice;");
                Assert.False(result.IsError);
                Assert.Contains("Semantic check incomplete", result.Output);
                Assert.Contains("target", result.Output);
            }
        }
    }
}
