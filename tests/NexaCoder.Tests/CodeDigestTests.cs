using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What stays of a file in the conversation when its text has to go.</summary>
    public class CodeDigestTests
    {
        const string Refunds = "namespace Shop\n{\n    public sealed class Refunds\n    {\n        readonly Invoices _invoices;\n        int _count;\n\n        public Refunds(Invoices invoices) { _invoices = invoices; }\n\n        public decimal Refunded { get; private set; }\n\n" +
            "        public void Cancel(Order order)\n        {\n            var invoice = _invoices.ForOrder(order.Id);\n            invoice.Active = false;\n            _count++;\n            var total = invoice.Lines.Sum(l => l.Price);\n            total = total * 2;\n" +
            "            Refunded += total;\n            order.Customer.Outstanding -= new Money { Amount = total }.Amount;\n            this.Tell(order.Customer.ToString());\n            _invoices.Save(invoice);\n        }\n\n        void Tell(string text) => Log.Write(text);\n    }\n\n    enum Kind { Cash, Card }\n}\n";

        [Fact]
        public void A_class_is_told_with_the_lines_of_its_members_and_what_they_set_and_call()
        {
            Assert.Equal("class Refunds: fields _invoices, _count; properties Refunded; constructor(Invoices invoices) 8; " +
                "Cancel(Order order) 12-23 sets invoice.Active, _count, Refunded, Customer.Outstanding, calls _invoices.ForOrder, Tell, _invoices.Save; Tell(string text) 25 calls Log.Write. enum Kind: Cash, Card.", CodeDigest.OfCode(Refunds));
            Assert.Equal("class Refunds: Tell(string text) 25 calls Log.Write.", CodeDigest.OfCode(Refunds, 24, 26)); // only the lines that were read
            Assert.Null(CodeDigest.OfCode("using System;\n"));
        }

        [Fact]
        public void A_long_class_loses_the_calls_first_then_what_it_sets_and_its_end_at_last()
        {
            string Class(int methods) => "class Big\n{\n" + string.Concat(Enumerable.Range(1, methods).Select(i => $"    void Method{i}()\n    {{\n        _value{i} = 1;\n        _other.Call{i}();\n    }}\n")) + "}\n";
            Assert.Contains("Method5() 23-27 sets _value5, calls _other.Call5.", CodeDigest.OfCode(Class(5)));
            Assert.EndsWith("Method9() 43-47 sets _value9.", CodeDigest.OfCode(Class(9)));
            Assert.EndsWith("Method20 98-102.", CodeDigest.OfCode(Class(20)));
            var cut = CodeDigest.OfCode(Class(80))!;
            Assert.EndsWith(" ...", cut);
            Assert.InRange(cut.Length, 380, 424);
        }

        [Fact]
        public void A_window_is_told_with_its_names_bindings_and_resources() =>
            Assert.Equal("Window: OrderList (ListView, line 5), Quantity (TextBox, line 6); binds Orders, Selected.Quantity, SaveCommand; resources Title.",
                CodeDigest.OfXaml("<Window xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">\n  <Window.Resources><Style x:Key=\"Title\" /></Window.Resources>\n  <StackPanel>\n" +
                    "    <TextBlock Text=\"Orders\" />\n    <ListView x:Name=\"OrderList\" ItemsSource=\"{Binding Orders}\" />\n    <TextBox x:Name=\"Quantity\" Text=\"{Binding Selected.Quantity, UpdateSourceTrigger=PropertyChanged}\" />\n    <Button Command=\"{Binding Path=SaveCommand}\" />\n  </StackPanel>\n</Window>\n"));

        [Fact]
        public void Files_that_are_no_code_or_not_there_have_nothing()
        {
            using var repo = new TempRepo();
            repo.Write("a.txt", "class A { }");
            repo.Write("Bad.xaml", "<Window");
            Assert.Null(CodeDigest.Of(repo.Path_("a.txt"), 1, 9));
            Assert.Null(CodeDigest.Of(repo.Path_("Bad.xaml"), 1, 9));
            Assert.Null(CodeDigest.Of(repo.Path_("Gone.cs"), 1, 9));
        }

        static NexaConfig Small()
        {
            var config = new NexaConfig();
            config.Llm.Model = "qwen3-8b";
            config.Llm.ContextWindow = 5_500;
            config.Llm.MaxOutputTokens = 1_500; // 4,000 tokens for the conversation
            return config;
        }

        static void Read(AgentSession session, string path, int tokens, int from = 1, int to = 90, int all = 90)
        {
            var id = "c" + session.History.Count;
            session.History.Add(ChatMessage.Assistant("", new[] { new ToolCall(id, "read", "{\"path\":\"" + path + "\"}") }));
            session.History.Add(ChatMessage.Tool(id, "read", $"{path} (lines {from}-{to} of {all})\n" + string.Concat(Enumerable.Repeat("word ", tokens))));
        }

        static string? Has(string path, int from, int to) => path.EndsWith(".cs") ? $"class {path[4]} from {from} to {(to == int.MaxValue ? "end" : to.ToString())}." : null;

        [Fact]
        public void The_text_of_a_read_goes_and_what_the_file_has_stays_once()
        {
            var session = new AgentSession();
            session.History.Add(ChatMessage.User("go"));
            foreach (var path in new[] { "src/A.cs", "src/B.txt", "src/C.cs", "src/D.cs" }) Read(session, path, 900, to: path == "src/C.cs" ? 40 : 90);

            Assert.True(ContextPruner.Prune(session, Small(), 0, NullAgentObserver.Instance, digest: Has).Freed > 0);
            Assert.Equal(ContextPruner.DigestMarker + "\nsrc/A.cs has: class A from 1 to end.", session.History[2].Content);
            Assert.Equal(ContextPruner.PrunedMarker, session.History[4].Content);
            Assert.StartsWith("src/D.cs (lines", session.History[8].Content);

            // Read again: the place of the last read counts, and a part of a file is named with its lines.
            Read(session, "src/A.cs", 900);
            Read(session, "src/E.cs", 900);
            Assert.True(ContextPruner.Prune(session, Small(), 0, NullAgentObserver.Instance, digest: Has).Freed > 0);
            Assert.Equal(ContextPruner.PrunedMarker, session.History[2].Content);
            Assert.Equal(ContextPruner.DigestMarker + "\nsrc/C.cs (lines 1-40) has: class C from 1 to 40.", session.History[6].Content);
        }

        [Fact]
        public void Everything_before_the_newest_step_goes_before_a_summary_is_written()
        {
            static AgentSession Start()
            {
                var start = new AgentSession();
                start.History.Add(ChatMessage.User(string.Concat(Enumerable.Repeat("note ", 1200)), MessageKind.Summary));
                Read(start, "src/A.cs", 1100);
                Read(start, "src/B.cs", 1500);
                return start;
            }

            var before = ContextPruner.Prune(Start(), Small(), 0, NullAgentObserver.Instance);
            Assert.True(before.OverLimit); // the last four messages stayed, so a summary followed
            var session = Start();
            var now = ContextPruner.Prune(session, Small(), 0, NullAgentObserver.Instance, digest: Has);
            Assert.False(now.OverLimit);
            Assert.True(now.UptoNewest);
            Assert.EndsWith("src/A.cs has: class A from 1 to end.", session.History[2].Content);
            Assert.StartsWith("src/B.cs (lines", session.History[4].Content);
        }

        /// <summary>The mark before a result of which only the beginning is left was read as a part of the path.</summary>
        [Fact]
        public void A_read_of_which_only_the_beginning_is_left_is_still_known_by_its_file()
        {
            var session = new AgentSession();
            Read(session, "src/A.cs", 300);
            session.History[1].Content = ContextPruner.CutMarker + session.History[1].Content;
            Assert.Equal("- src/A.cs has: class A from 1 to end.", ContextPruner.FilesRead(session.History, 2, Has));
            Assert.DoesNotContain("src/A.cs", ContextPruner.FilesShown(session.History)); // it has to be read again before an edit

            session.History.Add(ChatMessage.Tool("e", "edit", "Edited src/A.cs (1 replacement)"));
            Assert.Equal(new[] { (1, "src/A.cs") }, ContextPruner.OutdatedReads(session.History, 2));
        }

        [Fact]
        public void A_summary_is_told_what_the_files_read_before_have()
        {
            var session = new AgentSession();
            session.History.Add(ChatMessage.User("[Summary]\n- src/Z.cs has: class Z old.\n- src/A.cs has: class A old.", MessageKind.Summary));
            Read(session, "src/A.cs", 5);
            Read(session, "src/B.cs", 5, 11, 40);
            Read(session, "src/C.cs", 5);
            Assert.Equal("- src/B.cs (lines 11-40) has: class B from 11 to 40.\n- src/A.cs has: class A from 1 to end.\n- src/Z.cs has: class Z from 1 to end.", ContextPruner.FilesRead(session.History, 5, Has));
            Assert.Null(ContextPruner.FilesRead(session.History, 0, Has));

            session.History[2].Content = ContextPruner.DigestMarker + "\nsrc/A.cs has: class A.";
            session.History[2].Pruned = true;
            Assert.Contains("RESULT OF read: (removed earlier to save context; src/A.cs has: class A.)", Compactor.RenderTranscript(session.History, 10_000));
        }

        [Theory]
        [InlineData("auto", null, 16_000, true)]
        [InlineData("off", null, 16_000, false)]
        [InlineData("auto", "some-model-30b", 20_000, false)]
        [InlineData("auto", "some-model-30b", 9_000, true)]
        [InlineData("off", "some-model-30b", 9_000, false)]
        public async Task The_agent_keeps_it_for_a_small_model_and_in_a_small_window(string setting, string? model, int window, bool kept)
        {
            using var repo = new TempRepo();
            var config = Small();
            config.Llm.Model = model ?? config.Llm.Model;
            config.Llm.ContextWindow = window;
            config.Llm.MaxOutputTokens = 2_000;
            config.Agent.ReadDigest = setting;
            var filler = string.Concat(Enumerable.Repeat("    // a line of text that only takes room in the conversation\n", 220));
            foreach (var name in new[] { "A", "B", "C", "D", "E" }) repo.Write($"src/{name}.cs", $"class {name}\n{{\n    int _n;\n    void Go() => _n = 1;\n{filler}}}\n");
            var llm = new ScriptedLlm();
            foreach (var name in new[] { "A", "B", "C", "D", "E" }) llm.ThenCall("read", new { path = $"src/{name}.cs" });
            llm.ThenAnswer("They all have Go.");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, new ToolRegistry().Add(new NexaCoder.Tools.ReadTool()), context, new SystemPromptBuilder(repo.Root, config, "")) { DescribeCode = CodeDigest.Of };

            await agent.RunAsync("What do the classes have?", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(kept, llm.Requests.Last().Messages.Any(m => m.Content?.Contains(" has: class A: fields _n; Go() 4 sets _n.") == true));
            Assert.Equal(kept, context.Stats[AgentStats.ContextDigest] > 0);
        }
    }
}
