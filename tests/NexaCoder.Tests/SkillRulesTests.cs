using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What the model read in the project's own skills comes back in the review, next to the code that it is about.</summary>
    public class SkillRulesTests
    {
        const string Skill = "- When the equipment does not answer, throw PlcTimeoutException. Never return 0.\n- The address of a value is a constant, named PressureAddress.\n- Do not guess an address.\n- Bit M101 is never written.\n- Bit M102 is never written.\n";
        const string Addresses = "Pressure: D200\nTemperature: D340 (tenths of a degree, so 253 is 25.3)\nDoor: M15";

        static SkillRules Read(params string[] texts)
        {
            var rules = new SkillRules();
            foreach (var text in texts) rules.Add(text, name => name == "plc");
            return rules;
        }

        [Fact]
        public void The_rules_about_the_new_code_and_the_first_ones()
        {
            var rules = Read("What to watch for in this kind of code:\n[csharp, Files and CSV]\n- Dispose every reader, such as D340.\n[plc]\n" + Skill + "More of plc, to open with the tool skill (name and part): references/addresses.md.", "[plc, references/addresses.md]\n" + Addresses);
            Assert.Equal("Rules of this project for such code, which you read before (plc). Compare the changes with each of them, and correct what does not follow it:\n" +
                         "- When the equipment does not answer, throw PlcTimeoutException. Never return 0.\n- The address of a value is a constant, named PressureAddress.\n- Do not guess an address.\n" +
                         "- (references/addresses.md) Temperature: D340 (tenths of a degree, so 253 is 25.3)",
                rules.For("+ public decimal Temperature() => _reader.Read(\"D340\") ?? throw new PlcTimeoutException();"));
        }

        [Fact]
        public void Nothing_when_no_rule_is_about_it()
        {
            Assert.Null(Read("[plc]\n" + Skill).For("+ public string Name { get; }"));
            Assert.Null(Read("[csharp]\n" + Skill).For("+ throw new PlcTimeoutException();"));
            Assert.Null(Read().For("+ throw new PlcTimeoutException();"));
        }

        [Fact]
        public void Not_more_than_the_review_has_room_for()
        {
            var many = string.Join("\n", Enumerable.Range(1, 60).Select(i => $"- Rule {i} about OrderBook: " + new string('x', 300)));
            var text = Read("[plc]\n" + many).For("+ new OrderBook();")!;
            Assert.InRange(text.Length, 500, 1100);
            Assert.Contains("- Rule 1 about", text);
            Assert.Contains("...", text);
        }

        [Theory]
        [InlineData("return _reader.Read(\"D340\") ?? 0;", true)]
        [InlineData("return 0; // later", false)]
        public async Task The_review_shows_them(string line, bool shown)
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/plc/SKILL.md", "---\nname: plc\ndescription: Rules for code that reads from a PLC.\n---\n- The units are in references/units.md.\n");
            repo.Write(".agents/skills/plc/references/units.md", "D340 is in tenths of a degree.\nD200 is in bar.");
            repo.Write("Oven.cs", "class Oven\n{\n    int Heat()\n    {\n        return 1;\n    }\n}\n");
            var config = new NexaConfig();
            var context = repo.Context(config: config);
            var skills = new Skills(repo.Root, context.Walker);
            var llm = new ScriptedLlm()
                .ThenCall("skill", new { name = "plc", part = "references/units.md" })
                .ThenCall("read", new { path = "Oven.cs" })
                .ThenCall("edit", new { path = "Oven.cs", old_string = "return 1;", new_string = line })
                .ThenAnswer("Done.").ThenAnswer("OK");
            var agent = new CodingAgent(llm, StandardTools.Create().Add(new SkillTool(skills, config)), context, new SystemPromptBuilder(repo.Root, config, "")) { Skills = skills };
            await agent.RunAsync("Change Heat in Oven.", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(shown ? 1 : 0, context.Stats[AgentStats.ReviewRules]);
            Assert.Equal(shown ? 5 : 4, llm.Requests.Count); // one changed line alone needs no review
            if (shown) Assert.Contains("- (references/units.md) D340 is in tenths of a degree.", llm.Requests[4].Messages.Last().Content);
        }
    }
}
