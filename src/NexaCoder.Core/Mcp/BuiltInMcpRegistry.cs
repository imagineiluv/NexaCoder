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
        static readonly Regex SvnRequest = new(
            @"(?<![A-Za-z0-9_])(?:svn|subversion|svn_\w+|revision|changed files)(?![A-Za-z0-9_])|서브버전|리비전|변경\s*파일|수정\s*파일|변경\s*내역",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static void AddTo(NexaConfig config, string root, string? appFolder = null) => AddTo(config, root, appFolder, null);

        internal static void AddTo(NexaConfig config, string root, string? appFolder, IEnumerable<string>? installRoots)
        {
            appFolder ??= AppDomain.CurrentDomain.BaseDirectory;
            SimulatorServers.AddTo(config, root, appFolder);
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
            : SimulatorServers.FindConfiguredName(config, name);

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
