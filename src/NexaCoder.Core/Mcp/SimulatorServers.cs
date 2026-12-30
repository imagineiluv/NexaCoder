using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;

namespace NexaCoder.Core.Mcp
{
    /// <summary>What NexaCoder knows about a server that it adds itself (<see cref="SimulatorServers"/>).</summary>
    public sealed class BuiltInServer
    {
        internal BuiltInServer(string title, string purpose, Func<string, bool, bool> wants)
        {
            Title = title;
            Purpose = purpose;
            _wants = wants;
        }

        readonly Func<string, bool, bool> _wants;

        /// <summary>"NexaEmulator 0.6.1".</summary>
        public string Title { get; internal set; }

        /// <summary>"PLC emulator".</summary>
        public string Purpose { get; }

        /// <summary>Why there is nothing to start: not installed, or a version without MCP tools. null: it can start.</summary>
        public string? Missing { get; internal set; }

        /// <summary>The settings file it is started with; it need not exist yet.</summary>
        public string? SettingsFile { get; internal set; }
        /// <summary>Why the resolved settings file was chosen; for operator diagnostics.</summary>
        public string? SettingsSource { get; internal set; }

        /// <summary>Its program is in the opened folder, so it came with the repository: starting it is asked about.</summary>
        public bool InRepository { get; internal set; }

        /// <summary>Whether a request is about it. <paramref name="inUse"/>: it is running already, so less is enough.</summary>
        public bool IsWantedFor(string request, bool inUse) => _wants(request, inUse);
    }

    /// <summary>
    /// The MCP servers of the simulators NexaEmulator (PLC) and NexaSimulator (SECS), there without any settings when the
    /// programs are on this PC ("simulators" in nexacoder.json). They cost a request nothing unless it is about them: the
    /// programs start, and their tools are sent, once a request names them. In a folder whose own settings file is a simulator's
    /// they start with the session.
    /// </summary>
    public static class SimulatorServers
    {
        public const string Plc = "plc";
        public const string Secs = "secs";

        /// <summary>Below this context the tools for writing and checking files are offered, not those for running a simulator by hand.</summary>
        const int SmallContext = 24_000;

        /// <summary>Words for either simulator.</summary>
        static readonly Regex Either = Words("시뮬레이터|시뮬레이션|simulator");

        sealed class Kind
        {
            public Kind(string name, string program, string purpose, string settingsName, Regex own, Regex related, string[] writing, string[] reading)
            {
                Name = name;
                Program = program;
                Purpose = purpose;
                SettingsName = settingsName;
                Own = own;
                Related = related;
                WritingTools = writing;
                ReadingTools = reading;
            }

            public string Name { get; }
            public string Program { get; }
            public string Purpose { get; }
            public string SettingsName { get; }

            /// <summary>Words that mean this simulator and nothing else.</summary>
            public Regex Own { get; }

            /// <summary>Words of its field, which code may be about just as well: they count with a simulator in sight.</summary>
            public Regex Related { get; }

            public string[] WritingTools { get; }

            /// <summary>Tools that change nothing, asked about no more than reading a file.</summary>
            public string[] ReadingTools { get; }
        }

        static readonly Kind[] Kinds =
        {
            new(Plc, "NexaEmulator", "PLC emulator", "emulator.yaml",
                Words(@"NexaEmulator|에뮬레이터|emulator|emu_\w+"),
                Words(@"PLC|MAP|IOConfig|설비|워크플로우?|[^\s""'`]*\.workflow|[^\s""'`]*\.expect\.ya?ml"),
                new[] { "emu_devices", "emu_tags", "emu_nodes", "emu_check", "emu_expect" },
                new[] { "emu_devices", "emu_tags", "emu_nodes", "emu_check", "emu_read", "emu_log" }),
            new(Secs, "NexaSimulator", "SECS/GEM simulator", "simulator.yaml",
                Words(@"NexaSimulator|sim_\w+|[^\s""'`]*\.scenario\.ya?ml"),
                Words(@"SECS|HSMS|GEM|SMD|S\d{1,3}F\d{1,3}|시나리오|[^\s""'`]*\.smd|[^\s""'`]*\.expect\.ya?ml"),
                new[] { "sim_links", "sim_messages", "sim_guide", "sim_check", "sim_expect" },
                new[] { "sim_links", "sim_messages", "sim_guide", "sim_check", "sim_log" }),
        };

        /// <summary>Whole words; a Korean particle may follow ("에뮬레이터로").</summary>
        static Regex Words(string words) => new(@"(?<![A-Za-z0-9_])(?:" + words + @")(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Adds the simulators to config.McpServers; a server of that name, or with that program, in the settings stays as it is.</summary>
        /// <param name="appFolder">NexaCoder's own folder: the simulators are looked for beside it.</param>
        public static void AddTo(NexaConfig config, string root, string? appFolder = null)
        {
            if (!config.Simulators.Enabled) return;
            var wanted = Kinds.Where(k => FindConfiguredName(config, k.Name) is null).ToList();
            if (wanted.Count == 0) return;

            var found = FindSettings(root);
            foreach (var kind in wanted)
            {
                var program = FindProgram(kind, config.Simulators.Folder, appFolder ?? AppDomain.CurrentDomain.BaseDirectory);
                var configured = kind.Name == Plc ? config.Simulators.PlcSettings : config.Simulators.SecsSettings;
                found.TryGetValue(kind.Name, out var inFolder);
                var explicitSettings = !string.IsNullOrWhiteSpace(configured);
                var lastOpened = !explicitSettings && inFolder is null && kind.Name == Plc ? LastOpened() : null;
                var settings = explicitSettings ? PathUtil.Normalize(Path.Combine(root, NexaConfig.ExpandVariables(configured!.Trim())))
                    : inFolder ?? lastOpened ?? Path.Combine(root, kind.SettingsName);
                var source = explicitSettings ? "explicit settings" : inFolder is not null ? "current project" : lastOpened is not null ? "last opened (may be another project)" : "default path";

                bool ownFolder = string.Equals(Path.GetDirectoryName(settings), PathUtil.Normalize(root), PathUtil.Comparison) && File.Exists(settings);
                bool near = inFolder is not null || !string.IsNullOrWhiteSpace(configured);
                var builtIn = new BuiltInServer(kind.Program, kind.Purpose, (request, inUse) => IsWanted(kind, request, near || inUse)) { SettingsFile = settings, SettingsSource = source };
                var options = new McpServerOptions
                {
                    BuiltIn = builtIn,
                    Offer = ownFolder ? "auto" : "onRequest",
                    TimeoutSeconds = 600, // a test of expectations takes as long as they wait
                };
                config.McpServers[kind.Name] = options;
                if (program is null)
                {
                    builtIn.Missing = config.Simulators.Folder is { Length: > 0 } folder
                        ? $"{kind.Program} was not found in {folder} (simulators.folder in the settings)"
                        : $"{kind.Program} was not found beside NexaCoder: install it there, or name its folder in simulators.folder in the settings";
                    continue;
                }

                if (!PathUtil.IsSafePath(program))
                {
                    builtIn.Missing = "Unsafe program path (link or reparse point): " + program;
                    continue;
                }
                builtIn.Title = kind.Program + (Version(program) is { } version ? " " + version : "");
                options.Command = program;
                options.Args = new List<string> { PathUtil.IsUnder(root, settings) ? PathUtil.ToSlash(PathUtil.Below(root, settings)) : settings, "--mcp" };
                if (config.Llm.ContextWindow < SmallContext) options.Tools = kind.WritingTools.ToList();
                if (!HasMcp(program))
                {
                    builtIn.Missing = $"{builtIn.Title} has no MCP tools yet; a newer version does ({program})";
                    continue;
                }

                builtIn.InRepository = PathUtil.IsUnder(root, program);
                if (builtIn.InRepository) config.RepositoryMcpServers.Add(kind.Name);

                // First, so that a rule in the settings has the last word.
                else config.Permissions.InsertRange(0, kind.ReadingTools.Select(tool => new PermissionRule(PermissionEngine.McpAction, kind.Name + "/" + tool, PermissionEffect.Allow)));
            }
        }

        internal static string? FindConfiguredName(NexaConfig config, string name)
        {
            var kind = Kinds.FirstOrDefault(k => k.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            return kind is null ? null : config.McpServers.FirstOrDefault(s => s.Key.Equals(name, StringComparison.OrdinalIgnoreCase) || Runs(s.Value, kind)).Key;
        }

        static bool Runs(McpServerOptions server, Kind kind) =>
            server.Command is { } command && command.TrimEnd('"', ' ').EndsWith(kind.Program + ".Console.exe", StringComparison.OrdinalIgnoreCase);

        static bool IsWanted(Kind kind, string request, bool near)
        {
            if (kind.Own.IsMatch(request)) return true;
            bool either = Either.IsMatch(request);
            if (kind.Related.IsMatch(request)) return near || either;

            // "Start the simulator": both, unless something says which.
            return either && !Kinds.Any(k => k != kind && (k.Own.IsMatch(request) || k.Related.IsMatch(request)));
        }

        // ---- the programs ----------------------------------------------------------------

        /// <summary>
        /// The console program: in the folder of the settings, else in NexaCoder's folder, or in a folder of the simulator's
        /// name (or "dist" in it) beside NexaCoder's folder or up to two levels further out.
        /// </summary>
        static string? FindProgram(Kind kind, string? configured, string appFolder)
        {
            var file = kind.Program + ".Console.exe";
            try
            {
                if (!string.IsNullOrWhiteSpace(configured)) return In(NexaConfig.ExpandVariables(configured!.Trim()), file);
                var folder = new DirectoryInfo(appFolder);
                for (int level = 0; folder is not null && level < 4; level++, folder = folder.Parent)
                {
                    if (In(folder.FullName, file) is { } here) return here;
                    if (folder.Parent is null) break; // a whole drive is not searched

                    // Both programs come in one package, which either name may stand for.
                    var candidates = folder.EnumerateDirectories("Nexa*")
                        .Select(d => (d.Name, Rank: Rank(d.Name, kind), Path: In(d.FullName, file)))
                        .Where(c => c.Rank >= 0 && c.Path is not null)
                        .OrderBy(c => c.Rank).ThenByDescending(c => FileVersion(c.Path!)).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);
                    if (candidates.FirstOrDefault().Path is { } beside) return beside;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                // Not found, then.
            }

            return null;
        }

        static string? In(string folder, string file) =>
            new[] { Path.Combine(folder, file), Path.Combine(folder, "dist", file) }.Where(File.Exists).Select(PathUtil.Normalize).FirstOrDefault();

        /// <summary>The program's own folder first, then the other names of the package, then those with something after the name ("NexaEmulator-0.6.1").</summary>
        static int Rank(string folder, Kind kind)
        {
            var names = new[] { kind.Program }.Concat(Kinds.Select(k => k.Program)).Append("NexaOps.Simulator").Distinct().ToList();
            int exact = names.FindIndex(n => n.Equals(folder, StringComparison.OrdinalIgnoreCase));
            return exact >= 0 ? exact : names.Any(n => folder.StartsWith(n, StringComparison.OrdinalIgnoreCase)) ? names.Count : -1;
        }

        static Version FileVersion(string program) =>
            System.Version.TryParse(FileVersionInfo.GetVersionInfo(program).FileVersion ?? "", out var version) ? version : new Version();

        static string? Version(string program) => FileVersion(program) is { Major: >= 0 } v && v > new Version(0, 0) ? v.ToString(v.Build >= 0 ? 3 : 2) : null;

        /// <summary>Whether the program knows --mcp: the option is a text in it. Starting it to find out could open a port.</summary>
        static bool HasMcp(string program)
        {
            try
            {
                using var file = new FileStream(program, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length > 50_000_000) return true;
                var bytes = new byte[file.Length];
                int read = 0;
                for (int n; read < bytes.Length && (n = file.Read(bytes, read, bytes.Length - read)) > 0; read += n) { }
                return Contains(bytes, Encoding.Unicode.GetBytes("--mcp"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true; // starting it tells
            }
        }

        static bool Contains(byte[] bytes, byte[] part)
        {
            for (int i = Array.IndexOf(bytes, part[0]); i >= 0 && i <= bytes.Length - part.Length; i = Array.IndexOf(bytes, part[0], i + 1))
            {
                int n = 1;
                while (n < part.Length && bytes[i + n] == part[n]) n++;
                if (n == part.Length) return true;
            }

            return false;
        }

        // ---- the settings files ----------------------------------------------------------

        const int MaxFolders = 1_500;
        const int MaxFiles = 300;
        const int MaxDepth = 4;

        static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", "packages", "TestResults", "logs" };

        static readonly Regex Devices = new(@"^devices[ \t]*:", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex MapFile = new(@"^[ \t]+(?:-[ \t]+)?mapFile[ \t]*:", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex Links = new(@"^secs[ \t]*:", RegexOptions.Multiline | RegexOptions.CultureInvariant);

        /// <summary>The simulators' settings files of a folder, the one nearest to its root for each; only a few levels down are looked at.</summary>
        internal static Dictionary<string, string> FindSettings(string root)
        {
            var found = new Dictionary<string, string>();
            var level = new List<string> { PathUtil.Normalize(root) };
            int folders = 0, files = 0;
            for (int depth = 0; depth <= MaxDepth && level.Count > 0 && found.Count < Kinds.Length; depth++)
            {
                var next = new List<string>();
                foreach (var folder in level)
                {
                    if (++folders > MaxFolders) return found;
                    try
                    {
                        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if ((entry.Attributes & FileAttributes.Directory) != 0)
                            {
                                if (entry.Name[0] != '.' && !Skipped.Contains(entry.Name)) next.Add(entry.FullName);
                                continue;
                            }

                            if (!IsSettingsName(entry.Name) || ++files > MaxFiles || entry is not FileInfo { Length: < 1_000_000 }) continue;
                            var text = File.ReadAllText(entry.FullName);
                            if (Links.IsMatch(text)) Take(Secs, entry);
                            if (Devices.IsMatch(text) && MapFile.IsMatch(text)) Take(Plc, entry);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Not readable: no settings there.
                    }
                }

                level = next;
            }

            return found;

            void Take(string kind, FileSystemInfo file)
            {
                // Two in one folder: the one with the usual name.
                if (!found.TryGetValue(kind, out var other)) found[kind] = file.FullName;
                else if (string.Equals(Path.GetDirectoryName(other), Path.GetDirectoryName(file.FullName), PathUtil.Comparison) &&
                         file.Name.Equals(Kinds.First(k => k.Name == kind).SettingsName, StringComparison.OrdinalIgnoreCase)) found[kind] = file.FullName;
            }
        }

        static bool IsSettingsName(string name) =>
            (name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)) &&
            name.IndexOf(".expect.", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf(".scenario.", StringComparison.OrdinalIgnoreCase) < 0;

        /// <summary>The settings file NexaEmulator's window had open last.</summary>
        static string? LastOpened()
        {
            try
            {
                var note = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexaEmulator", "last-settings.txt");
                if (!File.Exists(note)) return null;
                var path = File.ReadAllText(note).Trim();
                return path.Length > 0 && Path.IsPathRooted(path) && File.Exists(path) ? PathUtil.Normalize(path) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
