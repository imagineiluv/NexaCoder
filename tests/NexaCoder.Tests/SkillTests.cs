using System;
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
    public class SkillTests
    {
        const string Wpf = "<Project><ItemGroup><Reference Include=\"PresentationFramework\" /></ItemGroup></Project>";
        const string Forms = "<Project><ItemGroup><Reference Include=\"System.Windows.Forms\" /></ItemGroup></Project>";

        static NexaConfig Config(int window = 8192, string skills = "on")
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            config.Agent.Skills = skills;
            return config;
        }

        static SkillNote? For(TempRepo repo, string request, NexaConfig? config = null) =>
            new Skills(repo.Root, repo.Context().Walker).For(request, config ?? Config(), _ => false);

        [Fact]
        public void The_built_in_skills_can_be_read()
        {
            Assert.Equal(new[] { "csharp", "winforms", "wpf" }, Skills.BuiltIn.Select(s => s.Name));
            foreach (var skill in Skills.BuiltIn)
            {
                Assert.NotEmpty(skill.Description);
                Assert.True(skill.Intro.Length <= 700, $"{skill.Name}: {skill.Intro.Length}");
                Assert.All(skill.Sections, s =>
                {
                    // With the lines that always go with the skill, a part has to fit into what a small window gets.
                    Assert.True(skill.Intro.Length + s.Text.Length <= 1500, $"{skill.Name}, {s.Title}: {skill.Intro.Length} + {s.Text.Length}");
                    Assert.True(s.Words.Count >= 3, $"{skill.Name}, {s.Title} has too few words");
                    Assert.All(s.Text.Split('\n'), line => Assert.StartsWith("- ", line));
                });
                Assert.True(skill.Intro.Length + skill.Sections.Sum(s => s.Text.Length) <= 6000, skill.Name);
            }
        }

        [Theory]
        [InlineData("WPF 창의 목록 높이를 고쳐 주세요", "wpf (Layout)")]
        [InlineData("MainWindow.xaml에 검색 칸을 추가해 주세요", "wpf (Search and filter)")]
        [InlineData("윈폼의 버튼을 오른쪽 아래에 붙여 주세요. 크기도 바꿔 주세요", "winforms (Layout)")]
        [InlineData("WPF 창에서 바뀐 주문의 줄을 굵은 글씨로 보여 주세요", "wpf (Triggers and visibility, Change notification)")]
        [InlineData("Make Inventory thread-safe", "csharp (Threads)")]
        [InlineData("가격표를 CSV로 내보내는 메서드를 추가해 주세요", "csharp (Files and CSV, Numbers, dates and culture)")]
        [InlineData("WPF 창에 찾는 칸을 추가하고 합계도 갱신해 주세요. 버튼도 필요합니다", "wpf (Change notification, Search and filter)")]
        [InlineData("WPF 창의 목표를 바꿔 주세요. 검색은 그대로 두세요", "wpf (Search and filter)")] // not "표를" and "색"
        [InlineData("Add the threading note to latest", null)] // not "thread" and "test"
        [InlineData("Rename Total to Sum", null)]
        [InlineData("WPF 창의 높이는 어디서 정해지나요?", null)] // no change is asked for
        [InlineData("스레드 문제가 있나요? 코드는 고치지 마세요", null)]
        public void The_parts_that_fit_the_request_are_given(string request, string? from)
        {
            using var repo = new TempRepo();
            repo.Write("Wpf/Wpf.csproj", Wpf);
            repo.Write("Forms/Forms.csproj", Forms);
            Assert.Equal(from, For(repo, request)?.From.Aggregate((a, b) => a + "; " + b));
        }

        [Fact]
        public void Without_the_name_the_kind_of_window_in_the_repository_tells()
        {
            const string Request = "창을 줄이면 목록이 밀려나지 않게 배치를 고쳐 주세요";
            using var repo = new TempRepo();
            Assert.Null(For(repo, Request));
            repo.Write("Wpf/Wpf.csproj", Wpf);
            Assert.Equal(new[] { "wpf (Layout)" }, For(repo, Request)!.From);
            repo.Write("Forms/Forms.csproj", Forms);
            Assert.Null(For(repo, Request)); // could be either: the first file tells
        }

        [Fact]
        public void A_large_window_gets_the_whole_skill()
        {
            using var repo = new TempRepo();
            var small = For(repo, "WPF 창의 높이를 고쳐 주세요")!;
            var large = For(repo, "WPF 창의 높이를 고쳐 주세요", Config(65536))!;
            Assert.InRange(small.Text.Length, 500, 1700);
            Assert.DoesNotContain("InitializeComponent", small.Text);
            Assert.Contains("InitializeComponent", large.Text);
            Assert.StartsWith("What to watch for in this kind of code.", small.Text);
            Assert.True(large.Text.IndexOf("[wpf, Layout]", StringComparison.Ordinal) < large.Text.IndexOf("[wpf, Search and filter]", StringComparison.Ordinal)); // what fits best first
        }

        [Fact]
        public void Skills_can_be_turned_off_or_named()
        {
            using var repo = new TempRepo();
            const string Request = "WPF 창에서 스레드 문제를 고쳐 주세요";
            Assert.Equal(2, For(repo, Request, Config(65536))!.From.Count);
            Assert.Equal(new[] { "csharp (Threads)" }, For(repo, Request, Config(65536, "csharp"))!.From);
            Assert.Null(For(repo, Request, Config(skills: "off")));
        }

        [Fact]
        public void Own_skills_are_added_and_replace_built_in_ones()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/plc/SKILL.md", "---\nname: plc\nwords: [PLC, 설비 통신]\n---\n- Addresses go into PlcMap.cs.\n\n## Reconnect (재연결, timeout)\n- Drop the old values.\n");
            repo.Write(".agents/skills/wpf/SKILL.md", "---\nname: wpf\ndescription: ours\n---\nUse OurButton.\n");
            repo.Write(".agents/skills/empty/SKILL.md", "---\nname: empty\n---\n");
            Assert.Equal("What to watch for in this kind of code. Leave out what does not apply; the request itself comes first:\n[plc]\n- Addresses go into PlcMap.cs.", For(repo, "PLC 주소를 추가해줘")!.Text);
            Assert.Equal(new[] { "plc (Reconnect)" }, For(repo, "PLC 재연결을 고쳐줘")!.From);
            Assert.EndsWith("[wpf]\nUse OurButton.", For(repo, "WPF 버튼을 추가해줘")!.Text);
            Assert.Equal(new[] { "plc", "wpf", "csharp", "winforms" }, new Skills(repo.Root, repo.Context().Walker).Read().Select(s => s.Name));
        }

        [Fact]
        public void The_list_says_where_each_skill_is_from()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/plc/SKILL.md", "---\ndescription: PLC code\nwords: PLC\n---\n- Addresses go into PlcMap.cs.\n");
            var skills = new Skills(repo.Root, repo.Context().Walker);
            var text = skills.Describe(Config(skills: "plc, wpf"));
            Assert.Contains("(agent.skills: plc, wpf):\n  plc: PLC code\n      " + repo.Path_(".agents/skills/plc/SKILL.md"), text);
            Assert.Contains("\n  csharp (not used): ", text);
            Assert.Contains("\n  wpf: WPF windows: XAML with the C# behind it\n      Search and filter, ", text);
            Assert.Contains("\n      comes with NexaCoder", text);
            Assert.StartsWith("Skills are off (agent.skills):\n  plc: PLC code", skills.Describe(Config(skills: "off")));
        }

        [Fact]
        public async Task A_skill_goes_with_the_request_or_under_the_first_file_and_only_once()
        {
            using var repo = new TempRepo();
            repo.Write("Wpf/Wpf.csproj", Wpf);
            repo.Write("Wpf/A.xaml", "<Window />\n");
            repo.Write("Wpf/B.xaml", "<Window />\n");
            var config = Config();
            var llm = new ScriptedLlm()
                .ThenCall("read", new { path = "Wpf/A.xaml" }).ThenCall("read", new { path = "Wpf/B.xaml" }).ThenAnswer("Done.")
                .ThenAnswer("Done.").ThenAnswer("Done.");
            var context = repo.Context(config: config);
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")) { Skills = new Skills(repo.Root, context.Walker) };

            await agent.RunAsync("Change the title", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(0, context.Stats[AgentStats.RequestSkill]);
            Assert.Equal(1, context.Stats[AgentStats.FileSkill]);
            Assert.Contains("[note] What to watch for in this kind of code", llm.Requests[1].Messages.Last().Content);
            Assert.DoesNotContain("What to watch for", llm.Requests[2].Messages.Last().Content);

            // The lines about WPF in general are in the conversation already.
            await agent.RunAsync("Fix the WPF layout", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Equal(1, context.Stats[AgentStats.RequestSkill]);
            var note = Assert.Single(agent.Session.History, m => m.Content?.Contains("[wpf, Layout]") == true);
            Assert.DoesNotContain("[wpf]", note.Content);
        }
    }
}
