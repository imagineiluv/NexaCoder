using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NexaCoder.Core.Config;
using NexaCoder.Core.Mcp;
using Xunit;

namespace NexaCoder.Tests
{
    public class TestBenchMcpTests
    {
        static string Install(TempRepo pc)
        {
            var exe = pc.Write("apps/NexaCoder/dist/NexaTestBench.Cli.exe", "fixture");
            pc.Write("apps/NexaCoder/dist/NexaTestBench.Mcp.v1", "NexaTestBench.Mcp.v1");
            return exe;
        }

        [Fact]
        public void Trusted_installation_is_on_demand_and_read_only_by_default()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc);
            var config = new NexaConfig();
            BuiltInMcpRegistry.AddTo(config, repo.Root, Path.GetDirectoryName(exe), Array.Empty<string>());
            var server = config.McpServers["testbench"];
            Assert.Equal(exe, server.Command);
            Assert.Equal(new[] { "mcp", "--root", repo.Root }, server.Args);
            Assert.Equal("onRequest", server.Offer);
            Assert.Contains("tb_plan", server.Tools);
            Assert.Contains("tb_workflow_export", server.Tools);
            Assert.DoesNotContain("tb_run_start", server.Tools);
            Assert.DoesNotContain("tb_create_draft", server.Tools);
            Assert.True(server.BuiltIn!.IsWantedFor("NexaOps.Work scenario", false));
            Assert.False(server.BuiltIn.IsWantedFor("PLC register", false));
        }

        [Fact]
        public void Owner_can_opt_in_to_local_run_and_draft_without_auto_start()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc);
            var config = new NexaConfig { TestBench = new TestBenchOptions { Executable = exe, AllowLocalRun = true, AllowDraftWrite = true } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, Path.GetDirectoryName(exe), Array.Empty<string>());
            var server = config.McpServers["testbench"];
            Assert.Equal(new[] { "mcp", "--root", repo.Root, "--allow-local-run" }, server.Args);
            Assert.Contains("tb_run_start", server.Tools);
            Assert.Contains("tb_run_cancel", server.Tools);
            Assert.Contains("tb_create_draft", server.Tools);
            Assert.Equal("onRequest", server.Offer);
        }

        [Fact]
        public void Old_binary_without_marker_and_project_executable_are_never_launched()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var old = pc.Write("old/NexaTestBench.Cli.exe", "fixture");
            var config = new NexaConfig { TestBench = new TestBenchOptions { Executable = old } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, pc.Root, Array.Empty<string>());
            Assert.NotNull(config.McpServers["testbench"].BuiltIn!.Missing);
            Assert.Null(config.McpServers["testbench"].Command);
            var inside = repo.Write("NexaTestBench.Cli.exe", "fixture");
            repo.Write("NexaTestBench.Mcp.v1", "NexaTestBench.Mcp.v1");
            config = new NexaConfig { TestBench = new TestBenchOptions { Executable = inside } };
            BuiltInMcpRegistry.AddTo(config, repo.Root, pc.Root, Array.Empty<string>());
            Assert.NotNull(config.McpServers["testbench"].BuiltIn!.Missing);
            Assert.Null(config.McpServers["testbench"].Command);
        }

        [Fact]
        public void Explicit_mcp_alias_is_not_replaced_by_builtin()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc);
            var explicitServer = new McpServerOptions { Command = exe, Args = new List<string> { "mcp", "--root", repo.Root } };
            var config = new NexaConfig();
            config.McpServers["work"] = explicitServer;
            BuiltInMcpRegistry.AddTo(config, repo.Root, Path.GetDirectoryName(exe), Array.Empty<string>());
            Assert.Same(explicitServer, config.McpServers["work"]);
            Assert.False(config.McpServers.ContainsKey("testbench"));
            Assert.Equal("work", BuiltInMcpRegistry.FindConfiguredName(config, "testbench"));
        }

        [Fact]
        public void Repository_cannot_enable_execution_or_direct_an_installation()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var user = pc.Write("config.json", "{\"testBench\":{\"enabled\":false,\"allowLocalRun\":false,\"allowDraftWrite\":false}}");
            repo.Write("nexacoder.json", "{\"testBench\":{\"enabled\":true,\"allowLocalRun\":true,\"allowDraftWrite\":true,\"executable\":\"untrusted.exe\"}}");
            var config = NexaConfig.LoadDraft(repo.Root, null, user, null, null);
            Assert.False(config.TestBench.Enabled);
            Assert.False(config.TestBench.AllowLocalRun);
            Assert.False(config.TestBench.AllowDraftWrite);
            Assert.Null(config.TestBench.Executable);
        }

        [Fact]
        public void Dedicated_editor_saves_work_opt_in_only_to_owner_file()
        {
            using var pc = new TempRepo();
            using var repo = new TempRepo();
            var exe = Install(pc);
            var user = pc.Write("config.yaml", "agent:\n  maxSteps: 42\n");
            var editor = McpSettingsEditor.Open(repo.Root, null, "testbench", true, false, Path.ChangeExtension(user, ".json"));
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            values["executable"] = exe;
            values["allowLocalRun"] = "true";
            Assert.True(editor.Save(values));
            var config = NexaConfig.LoadDraft(repo.Root, null, Path.ChangeExtension(user, ".json"), null, null);
            Assert.True(config.TestBench.AllowLocalRun);
            Assert.Equal(exe, config.TestBench.Executable);
            Assert.Equal(42, config.Agent.MaxSteps);
        }
    }
}