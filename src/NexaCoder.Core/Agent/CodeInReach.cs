using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Whether a session has .NET code to work on. In a folder with other files only (workflows, scripts, documents) the tools
    /// for C# and the rules about them have no use, and in a window of 8k they take the room of the conversation: a small model
    /// does not get them there (agent.csharpTools). They come back with the first code: written, opened with /add-dir or asked for.
    /// </summary>
    public sealed class CodeInReach
    {
        /// <summary>A folder with more files than this is not searched to the end; it counts as one with code.</summary>
        const int MaxFiles = 20_000;

        static readonly HashSet<string> CodeFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".csproj", ".vb", ".vbproj", ".fs", ".fsproj", ".vcxproj", ".sln", ".slnx",
        };

        static readonly string[] ForCode = { "find_symbol", "find_references", "replace_symbol", "rename_symbol", "move_symbol", "outline", "compare_projects" };

        // "C#", "Program.cs", "a WPF window"; a particle may follow ("C#으로").
        static readonly Regex AsksForCode = new(@"C#|(?<![a-z])(?:csharp|csproj|wpf|winforms)(?![a-z])|\.(?:cs|sln|net)(?![a-z])|닷넷|씨샵",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        bool _found;
        int _turn = -1, _version;
        string _folders = "";

        public CodeInReach(ToolContext context) => _context = context;

        /// <summary>A request that is about .NET code: it may be the first of a new program.</summary>
        public void Request(string text) => _found |= AsksForCode.IsMatch(text);

        /// <summary>Whether this configuration's model works without the tools and rules for C# now.</summary>
        public bool IsMissing(NexaConfig config) =>
            !string.Equals(config.Agent.CsharpTools?.Trim(), "on", StringComparison.OrdinalIgnoreCase) && ModelProfile.For(config) == ModelProfile.Small && !Found();

        /// <summary>Whether a tool has nothing to work on while the code is missing.</summary>
        public static bool IsForCode(string tool, NexaConfig config) => tool switch
        {
            "build" => string.IsNullOrWhiteSpace(config.Build.BuildCommand),
            "test" => string.IsNullOrWhiteSpace(config.Build.TestCommand),
            _ => ForCode.Contains(tool),
        };

        bool Found()
        {
            if (_found) return true;
            var folders = string.Join("|", _context.Others.List);
            var backups = _context.Backups;
            if (_turn != backups.CurrentTurn || folders != _folders)
            {
                // Once for each request: a command may have made files.
                _found = _context.Others.List.Prepend(_context.Root).Any(HasCode) || !_context.Walker.EnumerateFiles(_context.Root).Any();
            }
            else if (_version != backups.Version)
            {
                _found = backups.ChangedSince(_version).Any(f => IsCode(f) && File.Exists(f));
            }

            (_turn, _folders, _version) = (backups.CurrentTurn, folders, backups.Version);
            return _found;
        }

        bool HasCode(string folder)
        {
            int count = 0;
            return _context.Walker.EnumerateFiles(folder).Any(f => IsCode(f) || ++count > MaxFiles);
        }

        static bool IsCode(string path) => CodeFiles.Contains(Path.GetExtension(path));

        /// <summary>A file that a build of the projects looks at: code, XAML, resources.</summary>
        internal static bool IsBuilt(string path) => IsCode(path) || Path.GetExtension(path).ToLowerInvariant() is ".xaml" or ".resx" or ".props" or ".targets";
    }
}
