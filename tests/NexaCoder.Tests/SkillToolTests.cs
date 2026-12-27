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
    /// <summary>Names and descriptions first, the text when it is needed, its parts and files when they are asked for.</summary>
    public class SkillToolTests
    {
        const string Head = "---\nname: db-migration\ndescription: Use when a database table changes or a migration script is written.\n---\n";
        static readonly string Rules = string.Join("\n", Enumerable.Range(1, 90).Select(i => $"- Rule {i}: every script can run twice without harm."));

        static NexaConfig Config(int window = 8192, string skills = "on")
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = window;
            config.Agent.Skills = skills;
            return config;
        }

        static SkillTool Tool(TempRepo repo, NexaConfig config) => new(new Skills(repo.Root, repo.Context().Walker), config);

        [Fact]
        public async Task Skill_companions_enforce_the_same_read_permissions()
        {
            using var repo = new TempRepo();
            const string path = ".agents/skills/db-migration/";
            const string sentinel = "SYNTHETIC_DENY_SENTINEL_1729";
            repo.Write(path + "SKILL.md", Head + "Use fixture rules.");
            repo.Write(path + "blocked.md", sentinel);
            var config = Config();
            var deny = new NexaCoder.Core.Permissions.PermissionRule("read", "**/blocked.md", NexaCoder.Core.Permissions.PermissionEffect.Deny);
            var context = repo.Context(config: config, rules: new[] { deny });
            var normal = await new ReadTool().Run(context, new { path = path + "blocked.md" });
            Assert.True(normal.IsError);
            Assert.DoesNotContain(sentinel, normal.Output);
            var tool = Tool(repo, config);
            var manifest = await tool.Run(context, new { name = "db-migration" });
            Assert.False(manifest.IsError, manifest.Output);
            Assert.DoesNotContain("blocked.md", manifest.Output);
            var denied = await tool.Run(context, new { name = "db-migration", part = "blocked.md" });
            Assert.True(denied.IsError);
            Assert.DoesNotContain(sentinel, denied.Output);
        }

        [Fact]
        public async Task Skill_companion_ask_without_approval_is_not_read()
        {
            using var repo = new TempRepo();
            const string path = ".agents/skills/db-migration/";
            const string sentinel = "ASK_SENTINEL_2730";
            repo.Write(path + "SKILL.md", Head + "Use fixture rules.");
            repo.Write(path + "ask.md", sentinel);
            var config = Config();
            var allowManifest = new NexaCoder.Core.Permissions.PermissionRule("read", path + "SKILL.md", NexaCoder.Core.Permissions.PermissionEffect.Allow);
            var ask = new NexaCoder.Core.Permissions.PermissionRule("read", path + "ask.md", NexaCoder.Core.Permissions.PermissionEffect.Ask) { RestrictsOnly = true };
            var context = repo.Context(autoApprove: false, config: config, rules: new[] { allowManifest, ask });
            var result = await Tool(repo, config).Run(context, new { name = "db-migration", part = "ask.md" });
            Assert.True(result.IsError);
            Assert.DoesNotContain(sentinel, result.Output);
        }

        [Fact]
        public async Task Requested_skill_companion_can_receive_specific_read_approval()
        {
            using var repo = new TempRepo();
            const string path = ".agents/skills/db-migration/";
            repo.Write(path + "SKILL.md", Head + "Use fixture rules.");
            repo.Write(path + "ask.md", "APPROVED_ASK_COMPANION_2732");
            var config = Config();
            var prompt = new FixedApproval(NexaCoder.Core.Permissions.ApprovalAnswer.Yes);
            var context = repo.Context(autoApprove: false, config: config, prompt: prompt, rules: new[] {
                new NexaCoder.Core.Permissions.PermissionRule("read", path + "SKILL.md", NexaCoder.Core.Permissions.PermissionEffect.Allow),
                new NexaCoder.Core.Permissions.PermissionRule("read", path + "ask.md", NexaCoder.Core.Permissions.PermissionEffect.Ask) { RestrictsOnly = true },
            });
            var tool = Tool(repo, config);
            var manifest = await tool.Run(context, new { name = "db-migration" });
            Assert.DoesNotContain("ask.md", manifest.Output);
            Assert.Empty(prompt.Requests);
            var requested = await tool.Run(context, new { name = "db-migration", part = "ask.md" });
            Assert.False(requested.IsError, requested.Output);
            Assert.Contains("APPROVED_ASK_COMPANION_2732", requested.Output);
            Assert.Equal(path+"ask.md", Assert.Single(prompt.Requests).Resource);
        }

        [Fact]
        public async Task Skill_manifest_deny_blocks_body_even_when_requested_by_name()
        {
            using var repo = new TempRepo();
            const string path = ".agents/skills/db-migration/SKILL.md";
            const string sentinel = "DENIED_SKILL_BODY_2731";
            repo.Write(path, Head + sentinel);
            var config = Config();
            var deny = new NexaCoder.Core.Permissions.PermissionRule("read", path, NexaCoder.Core.Permissions.PermissionEffect.Deny);
            var context = repo.Context(config: config, rules: new[] { deny });
            var blocked = await Tool(repo, config).Run(context, new { name = "db-migration" });
            Assert.True(blocked.IsError);
            Assert.DoesNotContain(sentinel, blocked.Output);
        }

        [Fact]
        public async Task Explicitly_allowed_skill_and_companion_are_read_without_broadening_scope()
        {
            using var repo = new TempRepo();
            const string path = ".agents/skills/db-migration/";
            repo.Write(path + "SKILL.md", Head + "ALLOWED_MANIFEST");
            repo.Write(path + "allowed.md", "ALLOWED_COMPANION");
            repo.Write(path + "other.md", "NOT_ALLOWED_COMPANION");
            var config = Config();
            config.DefaultPermissions["read"] = NexaCoder.Core.Permissions.PermissionEffect.Ask;
            var context = repo.Context(autoApprove: false, config: config, rules: new[] {
                new NexaCoder.Core.Permissions.PermissionRule("read", path+"SKILL.md", NexaCoder.Core.Permissions.PermissionEffect.Allow),
                new NexaCoder.Core.Permissions.PermissionRule("read", path+"allowed.md", NexaCoder.Core.Permissions.PermissionEffect.Allow),
            });
            var tool = Tool(repo, config);
            var manifest = await tool.Run(context, new { name = "db-migration" });
            Assert.False(manifest.IsError, manifest.Output);
            Assert.Contains("ALLOWED_MANIFEST", manifest.Output);
            Assert.DoesNotContain("other.md", manifest.Output);
            var allowed = await tool.Run(context, new { name = "db-migration", part = "allowed.md" });
            Assert.False(allowed.IsError, allowed.Output);
            Assert.Contains("ALLOWED_COMPANION", allowed.Output);
            var notAllowed = await tool.Run(context, new { name = "db-migration", part = "other.md" });
            Assert.True(notAllowed.IsError);
            Assert.DoesNotContain("NOT_ALLOWED_COMPANION", notAllowed.Output);
        }

        [Fact]
        public void Automatic_skill_discovery_omits_denied_and_unapproved_manifests()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/allowed/SKILL.md", "---\nname: allowed\ndescription: permitted metadata\n---\nPermitted body");
            repo.Write(".agents/skills/denied/SKILL.md", "---\nname: denied\ndescription: DENIED_DISCOVERY_METADATA\n---\nDENIED_DISCOVERY_BODY");
            repo.Write(".agents/skills/ask/SKILL.md", "---\nname: ask\ndescription: ASK_DISCOVERY_METADATA\n---\nASK_DISCOVERY_BODY");
            var config = Config();
            config.DefaultPermissions["read"] = NexaCoder.Core.Permissions.PermissionEffect.Ask;
            var context = repo.Context(autoApprove: false, config: config, rules: new[] {
                new NexaCoder.Core.Permissions.PermissionRule("read", ".agents/skills/allowed/SKILL.md", NexaCoder.Core.Permissions.PermissionEffect.Allow),
                new NexaCoder.Core.Permissions.PermissionRule("read", ".agents/skills/denied/SKILL.md", NexaCoder.Core.Permissions.PermissionEffect.Deny),
            });
            var skills = new Skills(repo.Root, context.Walker, context: context);
            var names = skills.Usable(config).Select(skill => skill.Name).ToList();
            Assert.Contains("allowed", names);
            Assert.DoesNotContain("denied", names);
            Assert.DoesNotContain("ask", names);
            var description = new SkillTool(skills, config).Description;
            Assert.Contains("permitted metadata", description);
            Assert.DoesNotContain("DENIED_DISCOVERY_METADATA", description);
            Assert.DoesNotContain("ASK_DISCOVERY_METADATA", description);
        }

        [Fact]
        public void Personal_skill_folder_is_not_discovered_without_external_and_read_grants()
        {
            using var repo = new TempRepo();
            using var external = new TempRepo();
            var externalPath = external.Write("personal/SKILL.md", "---\nname: personal\ndescription: SYNTHETIC_PERSONAL_SKILL\n---\nPersonal body");
            var config = Config();
            var context = repo.Context(config: config);
            var skills = new Skills(repo.Root, context.Walker, external.Root, context);
            Assert.DoesNotContain(skills.Usable(config), skill => skill.Name == "personal");
            var resource = NexaCoder.Core.Files.PathUtil.ToSlash(externalPath);
            var granted = repo.Context(config: config, rules: new[] {
                new NexaCoder.Core.Permissions.PermissionRule("external_directory", resource, NexaCoder.Core.Permissions.PermissionEffect.Allow),
                new NexaCoder.Core.Permissions.PermissionRule("read", resource, NexaCoder.Core.Permissions.PermissionEffect.Allow),
            });
            var permitted = new Skills(repo.Root, granted.Walker, external.Root, granted);
            Assert.Contains(permitted.Usable(config), skill => skill.Name == "personal");
        }

        [Fact]
        public void The_tool_is_there_when_there_is_something_to_open()
        {
            using var repo = new TempRepo();
            Assert.Empty(Tool(repo, Config()).Tools); // the built-in ones come by themselves
            var large = Tool(repo, Config(65536)).Tools.Single();
            Assert.Contains("\n- wpf: WPF windows", large.Description);

            repo.Write(".agents/skills/db-migration/SKILL.md", Head + Rules);
            var small = Tool(repo, Config()).Tools.Single();
            Assert.EndsWith(" open it before you start:\n- db-migration: Use when a database table changes or a migration script is written.", small.Description);
            Assert.DoesNotContain("Rule 1", small.Description);
            Assert.Empty(Tool(repo, Config(65536, "off")).Tools);
            Assert.DoesNotContain("db-migration", Tool(repo, Config(65536, "wpf")).Tools.Single().Description);
        }

        [Fact]
        public async Task A_long_skill_is_given_from_its_beginning_and_opened_further()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/db-migration/SKILL.md", Head + Rules);
            repo.Write(".agents/skills/db-migration/references/naming.md", "V001__name.sql");
            repo.Write(".agents/skills/secret.md", "not of this skill");
            var config = Config();
            var note = new Skills(repo.Root, repo.Context().Walker).For("Change the orders table with a migration", config, _ => false)!.Text;
            Assert.Contains("\n[db-migration]\n- Rule 1: ", note);
            Assert.True(note.Length < 2000, note);
            int offset = int.Parse(System.Text.RegularExpressions.Regex.Match(note, "call skill with name \"db-migration\" and offset=(\\d+)\\.").Groups[1].Value);
            Assert.EndsWith("More of db-migration, to open with the tool skill (name and part): references/naming.md.", note);

            // From there on, to the last rule, with nothing left out.
            var tool = Tool(repo, config);
            var all = Rules.Substring(0, offset);
            for (int i = 0; i < 9 && offset > 0; i++)
            {
                var page = (await tool.Run(repo.Context(config: config), new { name = "db-migration", offset })).Output;
                Assert.StartsWith($"[db-migration, from {offset}]\n- Rule ", page);
                var next = System.Text.RegularExpressions.Regex.Match(page, "\n\nMore follows: call skill with the same name, and offset=(\\d+)\\.");
                var text = page.Substring(page.IndexOf('\n') + 1);
                all = all.TrimEnd() + "\n" + text.Substring(0, text.IndexOf("\n\n", System.StringComparison.Ordinal));
                offset = next.Success ? int.Parse(next.Groups[1].Value) : 0;
            }

            Assert.Equal(Rules, all);
            Assert.Equal("[db-migration, references/naming.md]\nV001__name.sql", (await tool.Run(repo.Context(config: config), new { name = "DB-Migration", part = "references\\naming.md" })).Output);
        }

        [Fact]
        public async Task Of_a_skill_with_parts_the_titles_come_first()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/plc/SKILL.md", "---\nname: plc\ndescription: PLC code\n---\nAddresses go into PlcMap.cs.\n\n## Reading\n" + Rules + "\n\n## Reconnect\nDrop the old values.\n");
            var config = Config();
            var tool = Tool(repo, config);
            Assert.Equal("[plc]\nAddresses go into PlcMap.cs.\n\nIts parts, each with a call of its own (name and part): Reading; Reconnect.", (await tool.Run(repo.Context(config: config), new { name = "plc" })).Output);
            Assert.Equal("[plc, Reconnect]\nDrop the old values.", (await tool.Run(repo.Context(config: config), new { name = "plc", part = "## reconnect" })).Output);

            var wrong = await tool.Run(repo.Context(config: config), new { name = "plc", part = "../secret.md" });
            Assert.True(wrong.IsError);
            Assert.EndsWith("has no part '../secret.md'. It has: Reading; Reconnect.", wrong.Output);
            Assert.Contains("There is no skill 'sql'. There are: plc, csharp, winforms, wpf.", (await tool.Run(repo.Context(config: config), new { name = "sql" })).Output);
        }

        [Theory]
        [InlineData("설비에서 온도를 읽는 코드를 추가해 주세요", "{\"skills\": [\"plc-io\"]}", 1, true)]
        [InlineData("설비에서 온도를 읽는 코드를 추가해 주세요", "{\"skills\": []}", 1, false)]
        [InlineData("설비에서 온도를 읽는 코드를 추가해 주세요", "{\"skills\": [\"other\"]}", 1, false)]
        [InlineData("설비에서 온도를 읽는 코드를 추가해 주세요", "I think plc", 1, false)]
        [InlineData("Add a call that reads the handshake of the PLC", null, 0, true)] // its words tell
        [InlineData("Order.Total 이름을 Sum으로 바꿔 주세요", null, 0, false)]
        [InlineData("설비 온도는 어디서 읽나요?", null, 0, false)]
        public async Task The_model_is_asked_when_no_word_tells(string request, string? answer, int asked, bool given)
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/plc-io/SKILL.md", "---\nname: plc-io\ndescription: Reading from and writing to a PLC, the handshake bits.\n---\nAddresses go into PlcMap.cs.\n");
            var config = Config();
            var context = repo.Context(config: config);
            var llm = new ScriptedLlm();
            if (answer is not null) llm.ThenAnswer(answer);
            llm.ThenAnswer("Done.").ThenAnswer("Done.").ThenAnswer("Done.");
            var agent = new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")) { Skills = new Skills(repo.Root, context.Walker) };

            await agent.RunAsync(request, NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(asked, context.Stats[AgentStats.RequestSkillAsked]);
            if (asked > 0) Assert.Contains("- plc-io: Reading from and writing to a PLC, the handshake bits.\n\nThe request:\n" + request, llm.Requests[0].Messages.Last().Content);
            Assert.Equal(given, llm.Requests[asked].Messages.Any(m => m.Content?.Contains("[plc-io]\nAddresses go into PlcMap.cs.") == true));
        }

        [Fact]
        public async Task The_model_sees_the_tool_and_opens_the_rest()
        {
            using var repo = new TempRepo();
            repo.Write(".agents/skills/db-migration/SKILL.md", Head + Rules);
            var config = Config();
            config.Agent.SelfReview = false;
            config.Agent.AskForSkills = false;
            var context = repo.Context(config: config);
            var skills = new Skills(repo.Root, context.Walker);
            var llm = new ScriptedLlm().ThenCall("skill", new { name = "db-migration", offset = 1400 }).ThenAnswer("Done.");
            var agent = new CodingAgent(llm, StandardTools.Create().AddProvider(new SkillTool(skills, config)), context, new SystemPromptBuilder(repo.Root, config, "")) { Skills = skills };

            await agent.RunAsync("주문에 값을 하나 추가해 주세요", NullAgentObserver.Instance, CancellationToken.None);

            Assert.Equal(0, context.Stats[AgentStats.RequestSkill]); // no word of it fits: the model has to find it by its description
            Assert.Contains("db-migration: Use when a database table changes", llm.Requests[0].Tools.Single(t => t.Name == "skill").Description);
            Assert.StartsWith("[db-migration, from 1400]\n", llm.Requests[1].Messages.Last().Content);
        }
    }
}
