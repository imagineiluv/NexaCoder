using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    /// <summary>Shared built-in registration for every front end. Registration never launches programs.</summary>
    public static class BuiltInMcpRegistry
    {
        public const string Svn = "svn";
        public const string TestBench = "testbench";
        // 이전 패키지의 이름은 NexaTestBench.Cli.exe였다. 새 이름을 먼저 찾는다.
        static readonly string[] TestBenchExecutables = { "NexaTestBench.Console.exe", "NexaTestBench.Cli.exe" };
        const string TestBenchMarker = "NexaTestBench.Mcp.v1";
        static readonly Regex TestBenchRequest = new(
            @"(?<![A-Za-z0-9_])(?:testbench|NexaOps\.Work|NexaTestBench|tb_\w+)(?![A-Za-z0-9_])|테스트벤치|테스트\s*벤치",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex SvnRequest = new(
            @"(?<![A-Za-z0-9_])(?:svn|subversion|svn_\w+|revision|changed files)(?![A-Za-z0-9_])|서브버전|리비전|변경\s*파일|수정\s*파일|변경\s*내역",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static void AddTo(NexaConfig config, string root, string? appFolder = null) => AddTo(config, root, appFolder, null);

        internal static void AddTo(NexaConfig config, string root, string? appFolder, IEnumerable<string>? installRoots)
        {
            appFolder ??= AppDomain.CurrentDomain.BaseDirectory;
            SimulatorServers.AddTo(config, root, appFolder);
            AddTestBench(config, root, appFolder, installRoots);
            if (config.Svn?.Enabled != true || FindConfiguredName(config, Svn) is not null) return;

            // Never silently expand a nested opened directory to its parent SVN working copy.
            root = PathUtil.Normalize(root);
            var metadata = Path.Combine(root, ".svn");
            if (!Directory.Exists(metadata)) return;
            var builtIn = new BuiltInServer("Nexa SVN MCP", "SVN working copy (local read-only)",
                (request, inUse) => SvnRequest.IsMatch(request)) { SettingsFile = root, SettingsSource = "working copy" };
            var options = new McpServerOptions
            {
                BuiltIn = builtIn, Offer = "onRequest", TimeoutSeconds = 40,
                Tools = new List<string> { "svn_status", "svn_info", "svn_diff", "svn_cat" }
            };
            config.McpServers[Svn] = options;
            if (!PathUtil.IsSafePath(metadata) || !PathUtil.IsSafePath(Path.Combine(metadata, "wc.db")) ||
                !File.Exists(Path.Combine(metadata, "wc.db")))
            { builtIn.Missing = "Open a supported SVN working-copy root with local .svn/wc.db (no links)."; return; }

            var cli = Path.Combine(appFolder, "nexacoder.exe");
            if (!Usable(cli))
            { builtIn.Missing = "nexacoder.exe (SVN MCP host) is missing beside the desktop app; use the complete NexaCoder distribution."; return; }

            var svn = FindExecutable(config.Svn.Executable, root, installRoots);
            if (svn is null)
            { builtIn.Missing = "Trusted local svn.exe not found. Install an approved SVN command-line client or set svn.executable in personal settings; reload the project."; return; }

            options.Command = PathUtil.Normalize(cli);
            options.Cwd = PathUtil.Normalize(appFolder);
            options.Args = new List<string> { "svn-mcp", "--root", root, "--svn-exe", svn };
            // A copied CLI inside the opened repository is not entitled to silent execution.
            if (PathUtil.IsAtOrBelow(root, options.Command))
            {
                builtIn.InRepository = true;
                config.RepositoryMcpServers.Add(Svn);
            }
            try
            {
                var version = FileVersionInfo.GetVersionInfo(svn).FileVersion;
                if (!string.IsNullOrWhiteSpace(version)) builtIn.Title += " (SVN " + version + ")";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        }

        /// <summary>The actual configured name, which may be a user-chosen alias. Does not register or start anything.</summary>
        public static string? FindConfiguredName(NexaConfig config, string name) => name.Equals(Svn, StringComparison.OrdinalIgnoreCase)
            ? config.McpServers.FirstOrDefault(s => s.Key.Equals(Svn, StringComparison.OrdinalIgnoreCase) ||
                s.Value.Args.FirstOrDefault()?.Equals("svn-mcp", StringComparison.OrdinalIgnoreCase) == true).Key
                        : name.Equals(TestBench, StringComparison.OrdinalIgnoreCase)
                ? config.McpServers.FirstOrDefault(s => s.Key.Equals(TestBench, StringComparison.OrdinalIgnoreCase) || RunsTestBench(s.Value)).Key
                : SimulatorServers.FindConfiguredName(config, name);


        /// <summary>Work owns the workflow/protocol engines. This registration only selects a trusted local stdio host.</summary>
        static void AddTestBench(NexaConfig config, string root, string appFolder, IEnumerable<string>? installRoots)
        {
            if (config.TestBench?.Enabled != true || FindConfiguredName(config, TestBench) is not null) return;
            root = PathUtil.Normalize(root);
            var settings = config.TestBench;
            var exe = FindTestBenchExecutable(settings.Executable, root, appFolder, installRoots);
            // A missing automatic installation gets a display-only sidebar row, not a callable server.
            if (exe is null && string.IsNullOrWhiteSpace(settings.Executable)) return;

            var builtIn = new BuiltInServer("NexaOps.Work TestBench", settings.AllowLocalRun ?
                "SECS/PLC testbench (explicit local run opt-in)" : "SECS/PLC testbench (local inspection)",
                (request, inUse) => TestBenchRequest.IsMatch(request))
                { SettingsFile = root, SettingsSource = "opened project (MCP root)" };
            var tools = new List<string> { "authoring_catalog", "tb_authoring_guide", "tb_profiles", "tb_validate", "tb_plan", "tb_workflow_export", "tb_import_native", "tb_validate_draft", "tb_validate_all", "tb_label_plan", "tb_template_catalog", "tb_template_preview", "tb_user_template_export", "tb_user_template_preview", "tb_signal_impact", "tb_map_impact", "tb_map_rename", "tb_spec_preview", "tb_spec_review", "tb_document_review", "tb_coverage_plan", "tb_workflow_quality", "tb_workflow_compare", "tb_diagnose", "tb_retest_plan", "tb_result", "tb_evidence_report", "tb_trial_timing", "tb_cycle_analysis", "tb_cycle_compare", "tb_cycle_batch", "tb_trace_compare", "tb_replay_preview" };
            // Coverage execution/retest and specification creation are intentionally not registered: their owner approval contract is not yet implemented.
            if (settings.AllowDraftWrite) tools.Add("tb_create_draft");
            if (settings.AllowLocalRun) tools.AddRange(new[] { "tb_run_start", "tb_label_case", "tb_run_status", "tb_run_cancel", "tb_run_retest", "tb_debug_control", "tb_debug_write", "tb_debug_inspect" });
            var options = new McpServerOptions
            {
                BuiltIn = builtIn, Offer = "onRequest", TimeoutSeconds = 120, Tools = tools
            };
            config.McpServers[TestBench] = options;
            if (exe is null)
            {
                builtIn.Missing = "Select a local NexaTestBench.Console.exe outside the opened project, with the NexaTestBench.Mcp.v1 marker beside it.";
                return;
            }
            options.Command = exe;
            options.Cwd = Path.GetDirectoryName(exe);
            options.Args = new List<string> { "mcp", "--root", root };
            if (settings.AllowLocalRun) options.Args.Add("--allow-local-run");
        }

        static string? FindTestBenchExecutable(string? configured, string root, string appFolder, IEnumerable<string>? installRoots)
        {
            if (!string.IsNullOrWhiteSpace(configured))
                return IsTestBenchExecutable(configured!, root) ? PathUtil.Normalize(configured!) : null;

            var folders = new List<string> { appFolder };
            var parent = Path.GetDirectoryName(PathUtil.Normalize(appFolder));
            var grandparent = parent is null ? null : Path.GetDirectoryName(parent);
            foreach (var nearby in new[] { parent, grandparent })
            {
                if (nearby is null) continue;
                foreach (var layout in new[] { "NexaTestBench", @"NexaTestBench\dist", "NexaOps.Work", @"NexaOps.Work\dist" })
                    folders.Add(Path.Combine(nearby, layout));
                // Published ZIP folders are named NexaTestBench-<version>-<commit>. No recursive disk search.
                try
                {
                    folders.AddRange(Directory.EnumerateDirectories(nearby, "NexaTestBench-*", SearchOption.TopDirectoryOnly)
                        .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).Take(32));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var install in (installRoots ?? new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            }).Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                folders.Add(Path.Combine(install, "NexaTestBench"));
                folders.Add(Path.Combine(install, "NexaOps.Work"));
            }
            return TestBenchExecutables.SelectMany(name => folders.Select(folder => Path.Combine(folder, name)))
                .Where(candidate => IsTestBenchExecutable(candidate, root)).Select(PathUtil.Normalize).FirstOrDefault();
        }

        internal static bool IsTestBenchExecutable(string path, string root)
        {
            if (!Usable(path) || !IsTestBenchName(path) ||
                PathUtil.IsAtOrBelow(root, PathUtil.Normalize(path))) return false;
            var marker = Path.Combine(Path.GetDirectoryName(path)!, TestBenchMarker);
            try
            {
                return PathUtil.IsSafePath(marker) && File.Exists(marker) && new FileInfo(marker).Length <= 128 &&
                    string.Equals(File.ReadAllText(marker).Trim(), TestBenchMarker, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        }

        static bool IsTestBenchName(string path) => TestBenchExecutables.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

        static bool RunsTestBench(McpServerOptions option)
        {
            try
            {
                return option.Command is { } command &&
                    IsTestBenchName(command) &&
                    option.Args.FirstOrDefault()?.Equals("mcp", StringComparison.OrdinalIgnoreCase) == true;
            }
            catch (ArgumentException) { return false; }
        }

        // No PATH search in user-writable directories, nor any guessing of an executable in the project.
        static string? FindExecutable(string? configured, string root, IEnumerable<string>? installRoots)
        {
            if (!string.IsNullOrWhiteSpace(configured))
                return ValidSvn(configured!, root) ? PathUtil.Normalize(configured!) : null;

            var installFolders = (installRoots ?? new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            }).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase);
            var layouts = new[] { @"TortoiseSVN\bin\svn.exe", @"VisualSVN Server\bin\svn.exe",
                @"SlikSvn\bin\svn.exe", @"Subversion\bin\svn.exe", @"Apache Subversion\bin\svn.exe",
                @"CollabNet\Subversion Client\svn.exe" };
            foreach (var folder in installFolders)
                foreach (var layout in layouts)
                {
                    var candidate = Path.Combine(folder, layout);
                    if (ValidSvn(candidate, root)) return PathUtil.Normalize(candidate);
                }
            return null;
        }

        static bool ValidSvn(string path, string root) =>
            Usable(path) && Path.GetFileName(path).Equals("svn.exe", StringComparison.OrdinalIgnoreCase) &&
            !PathUtil.IsAtOrBelow(root, PathUtil.Normalize(path));

        static bool Usable(string path)
        {
            // Avoid remote shares, drive-relative paths, variables expanded later by the transport and reparses.
            try
            {
                var volume = Path.GetPathRoot(path);
                return volume is { Length: 3 } && volume[1] == ':' &&
                !path.Contains("${") && File.Exists(path) && PathUtil.IsSafePath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
        }
    }
}
