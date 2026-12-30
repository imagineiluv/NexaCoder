using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The MCP servers of the simulators, there without any settings, and servers that start when a request needs them.</summary>
    public class SimulatorServersTests
    {
        const string PlcSettings = "devices:\n  - name: PLC1\n    mapFile: maps/PLC1.csv\n";
        const string SecsSettings = "secs:\n  - name: EQP1\n    port: 5000\n";

        /// <summary>Folders as they are on a PC: apps/NexaCoder/dist, and the simulators beside it.</summary>
        static string Programs(TempRepo pc, string folder = "NexaEmulator/dist", bool plcHasMcp = true, bool secsHasMcp = true)
        {
            Program(pc, folder + "/NexaEmulator.Console.exe", plcHasMcp);
            Program(pc, folder + "/NexaSimulator.Console.exe", secsHasMcp);
            var app = pc.Path_("apps/NexaCoder/dist");
            Directory.CreateDirectory(app);
            return app;
        }

        static void Program(TempRepo pc, string path, bool hasMcp)
        {
            var full = pc.Path_("apps/" + path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, Encoding.Unicode.GetBytes("MZ --check " + (hasMcp ? "--mcp" : "")));
        }

        static NexaConfig Added(string root, string app, Action<NexaConfig>? change = null)
        {
            var config = new NexaConfig();
            config.Llm.ContextWindow = 32_768;
            change?.Invoke(config);
            SimulatorServers.AddTo(config, root, app);
            return config;
        }

        static bool IsWanted(NexaConfig config, string server, string request) => config.McpServers[server].BuiltIn!.IsWantedFor(request, inUse: false);

        [Fact]
        public void Built_in_registry_registers_svn_for_an_opened_working_copy()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            File.WriteAllBytes(Path.Combine(app, "nexacoder.exe"), new byte[] { 1 });
            repo.Write(".svn/wc.db", "fixture");
            var svnExe = pc.Path_("tools/svn.exe");
            pc.Write("tools/svn.exe", "fixture");
            var config = new NexaConfig();
            config.Svn.Executable = svnExe;
            BuiltInMcpRegistry.AddTo(config, repo.Root, app);
            Assert.Equal(new[] { "plc", "secs", "svn" }, config.McpServers.Keys.OrderBy(k => k));
            var server = config.McpServers["svn"];
            Assert.Null(server.BuiltIn!.Missing);
            Assert.Equal(new[] { "svn-mcp", "--root", repo.Root, "--svn-exe", svnExe }, server.Args);
            Assert.Equal("onRequest", server.Offer);
            Assert.True(server.BuiltIn.IsWantedFor("SVN 변경 파일 알려줘", false));
            Assert.False(server.BuiltIn.IsWantedFor("calculate 2+2", false));
        }
        [Fact]
        public void Built_in_registry_does_not_expand_a_nested_folder_or_replace_an_explicit_server()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            File.WriteAllText(Path.Combine(app, "nexacoder.exe"), "fixture");
            repo.Write(".svn/wc.db", "fixture");
            Directory.CreateDirectory(repo.Path_("nested"));
            var exe = pc.Write("tools/svn.exe", "fixture");
            var config = new NexaConfig { Svn = new SvnOptions { Executable = exe } };
            BuiltInMcpRegistry.AddTo(config, repo.Path_("nested"), app);
            Assert.False(config.McpServers.ContainsKey("svn"));
            var explicitServer = new McpServerOptions { Command = "own.exe", Args = new List<string> { "svn-mcp" } };
            config.McpServers.Add("versioncontrol", explicitServer);
            BuiltInMcpRegistry.AddTo(config, repo.Root, app);
            Assert.False(config.McpServers.ContainsKey("svn"));
            Assert.Same(explicitServer, config.McpServers["versioncontrol"]);
        }

        [Fact]
        public void Built_in_registry_rejects_a_missing_or_repository_supplied_svn_executable()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            File.WriteAllText(Path.Combine(app, "nexacoder.exe"), "fixture");
            repo.Write(".svn/wc.db", "fixture");
            var exe = repo.Write("svn.exe", "fixture");
            var config = new NexaConfig { Svn = new SvnOptions { Executable = exe } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, app);
            Assert.NotNull(config.McpServers["svn"].BuiltIn!.Missing);
            Assert.Null(config.McpServers["svn"].Command);
            using var manager = new McpManager(config, repo.Root, _ => throw new InvalidOperationException("must not start"));
            Assert.Equal(McpServerState.Missing, manager.Find("svn")!.State);

            repo.Write("nexacoder.json", "{\"svn\":{\"executable\":\"evil.exe\"}}");
            var loaded = NexaConfig.Load(repo.Root);
            Assert.Null(loaded.Svn.Executable);
            Assert.Contains(loaded.Notices, n => n.Contains("svn.executable is ignored"));
        }

        [Fact]
        public async Task Built_in_registry_obeys_start_deny_and_waits_for_a_relevant_request()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            File.WriteAllText(Path.Combine(app, "nexacoder.exe"), "fixture");
            repo.Write(".svn/wc.db", "fixture");
            var config = new NexaConfig { Svn = new SvnOptions { Executable = pc.Write("tools/svn.exe", "fixture") } };
            config.Permissions.Add(new PermissionRule("mcp_start", "svn", PermissionEffect.Deny));
            BuiltInMcpRegistry.AddTo(config, repo.Root, app);
            using var manager = new McpManager(config, repo.Root, _ => throw new InvalidOperationException("must not start"));
            await manager.StartAsync(null, CancellationToken.None);
            Assert.Equal(McpServerState.Idle, manager.Find("svn")!.State);
            await manager.PrepareAsync("calculate 2+2", _ => {}, CancellationToken.None);
            Assert.Equal(McpServerState.Idle, manager.Find("svn")!.State);
            await manager.PrepareAsync("SVN status", _ => {}, CancellationToken.None);
            Assert.Equal(McpServerState.NotApproved, manager.Find("svn")!.State);
        }

        [Fact]
        public void Built_in_registry_respects_the_disable_switch_and_reports_an_incomplete_distribution()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            repo.Write(".svn/wc.db", "fixture");
            var config = new NexaConfig { Svn = new SvnOptions { Enabled = false } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, app);
            Assert.False(config.McpServers.ContainsKey("svn"));
            config.Svn.Enabled = true;
            BuiltInMcpRegistry.AddTo(config, repo.Root, app);
            Assert.Contains("nexacoder.exe", config.McpServers["svn"].BuiltIn!.Missing);
        }
        [Fact]
        public void Built_in_registry_finds_a_standard_installation_without_any_mcp_configuration()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            File.WriteAllText(Path.Combine(app, "nexacoder.exe"), "fixture");
            repo.Write(".svn/wc.db", "fixture");
            var executable = pc.Write("Program Files/TortoiseSVN/bin/svn.exe", "fixture");
            var config = new NexaConfig();
            BuiltInMcpRegistry.AddTo(config, repo.Root, app, new[] { pc.Path_("Program Files") });
            Assert.Null(config.Svn.Executable);
            Assert.Null(config.McpServers["svn"].BuiltIn!.Missing);
            Assert.Contains(executable, config.McpServers["svn"].Args);
            Assert.Equal(4, config.McpServers["svn"].Tools.Count);
        }

        [Fact]
        public void A_repository_cannot_reenable_disabled_built_in_servers()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var appSettings = pc.Write("nexacoder.json", "{\"svn\":{\"enabled\":false},\"simulators\":{\"enabled\":false}}");
            repo.Write("nexacoder.json", "{\"svn\":{\"enabled\":true},\"simulators\":{\"enabled\":true}}");
            var config = NexaConfig.Load(repo.Root, appConfigPath: appSettings);
            Assert.False(config.Svn.Enabled);
            Assert.False(config.Simulators.Enabled);
        }
        [Theory]
        [InlineData("NexaEmulator/dist")]
        [InlineData("NexaSimulator")]
        [InlineData("NexaOps.Simulator/dist")]
        [InlineData("NexaEmulator-0.6.1")]
        public void The_programs_are_found_beside_nexacoder(string folder)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = Added(repo.Root, Programs(pc, folder));

            Assert.Equal(new[] { "plc", "secs" }, config.McpServers.Keys);
            Assert.All(config.McpServers.Values, s => Assert.Null(s.BuiltIn!.Missing));
            Assert.EndsWith("NexaEmulator.Console.exe", config.McpServers["plc"].Command);
            Assert.Equal(new[] { "simulator.yaml", "--mcp" }, config.McpServers["secs"].Args);
            Assert.Empty(config.McpServers["secs"].Tools);
        }

        [Fact]
        public void A_program_that_is_not_there_or_too_old_is_said()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = pc.Path_("apps/NexaCoder/dist");
            Directory.CreateDirectory(app);
            Assert.Contains("NexaEmulator was not found beside NexaCoder", Added(repo.Root, app).McpServers["plc"].BuiltIn!.Missing);
            Assert.Contains("simulators.folder", Added(repo.Root, app, c => c.Simulators.Folder = pc.Path_("nowhere")).McpServers["plc"].BuiltIn!.Missing);

            Programs(pc, secsHasMcp: false);
            var config = Added(repo.Root, app);
            Assert.Null(config.McpServers["plc"].BuiltIn!.Missing);
            Assert.Contains("has no MCP tools yet; a newer version does", config.McpServers["secs"].BuiltIn!.Missing);
            using var manager = new McpManager(config, repo.Root, _ => throw new InvalidOperationException("must not start"));
            Assert.Equal(McpServerState.Missing, manager.Find("secs")!.State);
            Assert.Equal("not available", manager.Find("SECS")!.StateText);
        }

        [Fact]
        public void The_settings_have_the_last_word()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            Assert.Empty(Added(repo.Root, app, c => c.Simulators.Enabled = false).McpServers);

            // Set up by the user already, under this name or another one.
            var own = Added(repo.Root, app, c =>
            {
                c.McpServers["PLC"] = new McpServerOptions { Command = "mine.exe" };
                c.McpServers["equipment"] = new McpServerOptions { Command = @"C:\Tools\NexaSimulator.Console.exe" };
            });
            Assert.Equal(new[] { "equipment", "PLC" }, own.McpServers.Keys.OrderBy(k => k));
            Assert.All(own.McpServers.Values, s => Assert.Null(s.BuiltIn));
            Assert.Equal("PLC", BuiltInMcpRegistry.FindConfiguredName(own, "plc"));
            Assert.Equal("equipment", BuiltInMcpRegistry.FindConfiguredName(own, "secs"));

            var folder = Added(repo.Root, app, c =>
            {
                c.Simulators.Folder = pc.Path_("apps/NexaEmulator");
                c.Simulators.PlcSettings = "line/a.yaml";
                c.Simulators.SecsSettings = pc.Path_("eqp.yaml");
            });
            Assert.Equal(new[] { "line/a.yaml", "--mcp" }, folder.McpServers["plc"].Args);
            Assert.Equal(new[] { pc.Path_("eqp.yaml"), "--mcp" }, folder.McpServers["secs"].Args);
            Assert.All(folder.McpServers.Values, s => Assert.Equal("explicit settings", s.BuiltIn!.SettingsSource));
        }

        [Fact]
        public void A_repository_does_not_say_where_programs_are()
        {
            using var repo = new TempRepo();
            repo.Write("nexacoder.json", "{ \"simulators\": { \"folder\": \"tools\", \"plcSettings\": \"line.yaml\" } }");
            var config = NexaConfig.Load(repo.Root);
            Assert.Null(config.Simulators.Folder);
            Assert.Equal("line.yaml", config.Simulators.PlcSettings);
            Assert.Contains(config.Notices, n => n.Contains("simulators.folder is ignored"));
        }

        [Fact]
        public void Reading_tools_run_without_asking_unless_a_rule_says_otherwise()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = Added(repo.Root, Programs(pc), c => c.Permissions.Add(new PermissionRule("mcp", "plc/emu_log", PermissionEffect.Deny)));
            var rules = new PermissionEngine(config.Permissions, null, false, config.DefaultPermissions);
            Assert.Equal(PermissionEffect.Allow, rules.Evaluate("mcp", "plc/emu_tags"));
            Assert.Equal(PermissionEffect.Allow, rules.Evaluate("mcp", "secs/sim_check"));
            Assert.Equal(PermissionEffect.Ask, rules.Evaluate("mcp", "plc/emu_write"));
            Assert.Equal(PermissionEffect.Ask, rules.Evaluate("mcp", "secs/sim_send"));
            Assert.Equal(PermissionEffect.Deny, rules.Evaluate("mcp", "plc/emu_log"));
        }

        [Fact]
        public async Task A_program_from_the_opened_folder_is_asked_about()
        {
            using var repo = new TempRepo();
            var config = Added(repo.Root, Programs(repo));
            Assert.Empty(config.Permissions);
            Assert.Contains("plc", config.RepositoryMcpServers);

            var refuse = new FixedApproval(ApprovalAnswer.No);
            using var manager = new McpManager(config, repo.Root, _ => throw new InvalidOperationException("must not start"));
            await manager.StartAsync(refuse, CancellationToken.None);
            Assert.False(await manager.StartServerAsync(manager.Find("plc")!, CancellationToken.None));
            Assert.Equal(McpServerState.NotApproved, manager.Find("plc")!.State);
        }

        [Fact]
        public void A_small_context_gets_the_tools_for_writing_only()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            var tools = Added(repo.Root, app, c => c.Llm.ContextWindow = 8_192).McpServers["plc"].Tools;
            Assert.Contains("emu_check", tools);
            Assert.DoesNotContain("emu_write", tools);
        }

        [Fact]
        public void The_settings_files_of_a_folder_are_found()
        {
            using var repo = new TempRepo();
            repo.Write("deep/a/b/emulator.yaml", PlcSettings);
            repo.Write("sim/other.yaml", PlcSettings);
            repo.Write("sim/emulator.yaml", PlcSettings);
            repo.Write("sim/secs/eqp.yml", SecsSettings);
            repo.Write("sim/lot.scenario.yaml", SecsSettings);
            repo.Write("bin/emulator.yaml", PlcSettings);
            repo.Write("docker-compose.yaml", "services:\n  web:\n    image: x\n");
            repo.Write("ansible.yaml", "devices:\n  - router\n");
            var found = SimulatorServers.FindSettings(repo.Root);
            Assert.Equal(repo.Path_("sim/emulator.yaml"), found["plc"]);
            Assert.Equal(repo.Path_("sim/secs/eqp.yml"), found["secs"]);
        }

        [Fact]
        public void In_a_folder_of_the_simulator_it_starts_with_the_session()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var app = Programs(pc);
            repo.Write("emulator.yaml", PlcSettings);
            repo.Write("eqp/simulator.yaml", SecsSettings);
            var config = Added(repo.Root, app);
            Assert.Equal(("auto", "onRequest"), (config.McpServers["plc"].Offer, config.McpServers["secs"].Offer));
            Assert.Equal(new[] { "eqp/simulator.yaml", "--mcp" }, config.McpServers["secs"].Args);
            Assert.All(config.McpServers.Values, s => Assert.Equal("current project", s.BuiltIn!.SettingsSource));
            using var manager = new McpManager(config, repo.Root, _ => new FakeMcpTransport());
            Assert.Equal((McpServerState.Starting, McpServerState.Idle), (manager.Find("plc")!.State, manager.Find("secs")!.State));
        }

        [Theory]
        // Nothing about a simulator in the folder: only words that mean one.
        [InlineData(false, "NexaEmulator로 확인해 줘", "plc")]
        [InlineData(false, "에뮬레이터에서 값을 바꿔 줘", "plc")]
        [InlineData(false, "emu_tags로 찾아 줘", "plc")]
        [InlineData(false, "lot.scenario.yaml 만들어 줘", "secs")]
        [InlineData(false, "시뮬레이터 켜 줘", "plc secs")]
        [InlineData(false, "PLC 시뮬레이터 켜 줘", "plc")]
        [InlineData(false, "S6F11 보내는 시뮬레이터 만들어 줘", "secs")]
        [InlineData(false, "PLC 통신 코드의 타임아웃을 고쳐 줘", "")]
        [InlineData(false, "S1F13 핸들러 테스트 추가", "")]
        [InlineData(false, "워크플로우 엔진 리팩터링", "")]
        [InlineData(false, "Fix the Map method and the emulators list", "")]
        [InlineData(false, "OrderService에 null 검사 추가", "")]
        // With the settings file of one, the words of its field are enough.
        [InlineData(true, "PLC 신호 하나 추가해 줘", "plc")]
        [InlineData(true, "docs/spec.md대로 load.workflow 만들어 줘", "plc")]
        [InlineData(true, "S6F11 보고를 추가해 줘", "secs")]
        [InlineData(true, "주문 화면 색을 바꿔 줘", "")]
        public void A_request_wakes_the_simulator_it_is_about(bool near, string request, string expected)
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            if (near)
            {
                repo.Write("sim/emulator.yaml", PlcSettings);
                repo.Write("sim/simulator.yaml", SecsSettings);
            }

            var config = Added(repo.Root, Programs(pc));
            Assert.Equal(expected, string.Join(" ", config.McpServers.Keys.Where(k => IsWanted(config, k, request))));
        }

        sealed class Notices : NullAgentObserver
        {
            public List<string> Texts { get; } = new();
            public override void OnNotice(string message) => Texts.Add(message);
        }

        [Fact]
        public async Task A_server_that_waits_costs_nothing_until_a_request_is_about_it()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var config = Added(repo.Root, Programs(pc));
            int started = 0;
            using var manager = new McpManager(config, repo.Root, _ =>
            {
                started++;
                return new FakeMcpTransport();
            });
            int changes = 0;
            manager.Changed += () => changes++;
            await manager.StartAsync(null, CancellationToken.None);
            Assert.Equal(0, started);
            Assert.All(manager.Servers, s => Assert.Equal("starts when needed", s.StateText));

            var llm = new ScriptedLlm().ThenAnswer("ok").ThenAnswer("ok").ThenAnswer("ok").ThenAnswer("ok");
            var agent = new CodingAgent(llm, StandardTools.Create().AddProvider(manager), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));
            var observer = new Notices();
            await agent.RunAsync("PLC 통신 코드의 타임아웃을 고쳐 줘", observer, CancellationToken.None);
            Assert.Equal(0, started);
            Assert.DoesNotContain(llm.Requests[0].Messages, m => m.Content.Contains("plc_"));

            await agent.RunAsync("에뮬레이터 태그를 봐 줘", observer, CancellationToken.None);
            Assert.Equal(1, started);
            Assert.True(changes >= 2, changes.ToString());
            Assert.Contains(observer.Texts, t => t.StartsWith("Starting NexaEmulator (MCP server plc)", StringComparison.Ordinal));
            Assert.Contains(llm.Requests[1].Tools, t => t.Name == "plc_echo");
            Assert.DoesNotContain(llm.Requests[1].Tools, t => t.Name.StartsWith("secs_", StringComparison.Ordinal));

            // It runs now: another subject does without its tools, one of its field gets them back.
            await agent.RunAsync("OrderService에 null 검사 추가", observer, CancellationToken.None);
            Assert.DoesNotContain(llm.Requests[2].Tools, t => t.Name == "plc_echo");
            await agent.RunAsync("PLC 신호도 확인해 줘", observer, CancellationToken.None);
            Assert.Contains(llm.Requests[3].Tools, t => t.Name == "plc_echo");
            Assert.Equal(1, started);
        }

        [Fact]
        public async Task A_server_is_stopped_and_started_by_the_user()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var transports = new List<FakeMcpTransport>();
            using var manager = new McpManager(Added(repo.Root, Programs(pc)), repo.Root, _ =>
            {
                transports.Add(new FakeMcpTransport());
                return transports.Last();
            });
            var plc = manager.Find("plc")!;
            Assert.True(await manager.StartServerAsync(plc, CancellationToken.None));
            Assert.Equal(("connected", 2), (plc.StateText, manager.Tools.Count()));

            // Again: the program is a new one.
            Assert.True(await manager.StartServerAsync(plc, CancellationToken.None));
            Assert.Equal(2, transports.Count);
            Assert.Equal((true, false), (transports[0].Disposed, transports[1].Disposed));

            var tool = manager.Tools.First();
            await manager.StopServerAsync(plc);
            Assert.Equal(("stopped", 0, true), (plc.StateText, manager.Tools.Count(), transports[1].Disposed));

            // The agent does not bring it back.
            var context = repo.Context(autoApprove: false, prompt: new FixedApproval(ApprovalAnswer.Yes));
            var result = await tool.Run(context, new { text = "hi" });
            Assert.True(result.IsError);
            Assert.Contains("the user stopped this server", result.Output);
            await manager.PrepareAsync("에뮬레이터 켜 줘", _ => { }, CancellationToken.None);
            Assert.Equal((McpServerState.Stopped, 2), (plc.State, transports.Count));
        }

        [Fact]
        public async Task A_start_that_is_cancelled_can_be_tried_again()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            bool answers = false;
            using var manager = new McpManager(Added(repo.Root, Programs(pc)), repo.Root, _ => new FakeMcpTransport((m, p) => answers ? FakeMcpTransport.DefaultHandler(m, p) : null));
            using var stop = new CancellationTokenSource(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.PrepareAsync("에뮬레이터 켜 줘", _ => { }, stop.Token));
            Assert.Equal(McpServerState.Idle, manager.Find("plc")!.State);

            answers = true;
            await manager.PrepareAsync("에뮬레이터 켜 줘", _ => { }, CancellationToken.None);
            Assert.Equal(McpServerState.Connected, manager.Find("plc")!.State);
        }
    }
}
