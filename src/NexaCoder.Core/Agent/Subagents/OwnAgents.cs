using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent.Subagents
{
    /// <summary>
    /// Subagents that the user or the project describes in a file, one for each: name.md in .agents/agents of the repository (shared
    /// through git), in .nexacoder/agents of it (only here), or in ~/.nexacoder/agents (for every repository). The lines between --- at its top say
    /// what it is for (description), what it may do at most (kind: explore, review or edit), and, if wanted, only some of the
    /// tools of that kind (tools) and how many steps it has (steps); the text below is what it is told. The files are read again each time.
    /// </summary>
    public sealed class OwnAgents
    {
        /// <summary>The word after /agent that writes a new file.</summary>
        internal const string New = "new";

        const int MaxFileBytes = 64 * 1024;
        const int MaxAgents = 50;

        static readonly Regex FrontMatter = new(@"\A\uFEFF?---[ \t]*\r?\n(?<head>.*?)\r?\n---[ \t]*(?:\r?\n|\z)", RegexOptions.Singleline | RegexOptions.CultureInvariant);

        // One word, for it stands after /agent; a number there means a subagent of the session.
        static readonly Regex GoodName = new(@"\A(?!\d+\z)[\p{L}\p{N}][\p{L}\p{N}_-]{0,39}\z", RegexOptions.CultureInvariant);

        readonly string _root;
        readonly string? _userFolder;

        /// <param name="userFolder"><see cref="UserFolder"/>, or null for none.</param>
        public OwnAgents(string root, string? userFolder = null)
        {
            _root = root;
            _userFolder = userFolder;
        }

        /// <summary>~/.nexacoder/agents: the user's own, for every repository.</summary>
        public static string UserFolder => Path.Combine(NexaConfig.UserFolder, "agents");

        /// <summary>Those there are, by name.</summary>
        public IReadOnlyList<SubagentKind> All => Read(out _);

        public SubagentKind? Find(string name) => All.FirstOrDefault(k => k.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>The first of two with one name counts, as with skills: the repository's before the user's.</summary>
        /// <param name="problems">Files that cannot be used, and why.</param>
        public IReadOnlyList<SubagentKind> Read(out IReadOnlyList<string> problems)
        {
            var found = new List<SubagentKind>();
            var wrong = new List<string>();
            foreach (var folder in new[] { Path.Combine(_root, ".nexacoder", "agents"), Path.Combine(_root, ".agents", "agents"), _userFolder })
            {
                if (folder is null) continue;
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    foreach (var file in new DirectoryInfo(folder).GetFiles("*.md").OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Take(MaxAgents))
                    {
                        try
                        {
                            if (file.Length > MaxFileBytes) throw new InvalidDataException("it is longer than 64 KB");
                            var agent = Parse(Path.GetFileNameWithoutExtension(file.Name), TextFile.Read(file.FullName).Text, file.FullName);
                            if (!found.Any(a => a.Name.Equals(agent.Name, StringComparison.OrdinalIgnoreCase))) found.Add(agent);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                        {
                            wrong.Add($"The agent in {Display(file.FullName)} is not used: {ex.Message.TrimEnd('.')}.");
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    wrong.Add($"The agents in {Display(folder)} cannot be read: {ex.Message}");
                }
            }

            problems = wrong;
            return found.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Throws <see cref="InvalidDataException"/> with the reason when the file makes no agent.</summary>
        /// <param name="name">Used when the text gives none.</param>
        internal static SubagentKind Parse(string name, string text, string path)
        {
            var head = FrontMatter.Match(text);
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in head.Groups["head"].Value.Split('\n'))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                var value = Regex.Replace(line.Substring(colon + 1), @"(?:^|\s)#.*$", "", RegexOptions.CultureInvariant | RegexOptions.Singleline);
                values[line.Substring(0, colon).Trim()] = value.Trim().Trim('"', '\'');
            }

            if (Value("name").Length > 0) name = Value("name");
            if (WhyNot(name) is { } reason) throw new InvalidDataException(reason);
            var kind = Value("kind").Length == 0 ? SubagentKind.Explore : SubagentKind.Find(Value("kind"));
            if (kind is null) throw new InvalidDataException($"kind is \"{Value("kind")}\"; it can be {SubagentKind.Names}");
            int? steps = null;
            if (Value("steps").Length > 0)
            {
                if (!int.TryParse(Value("steps"), NumberStyles.None, CultureInfo.InvariantCulture, out int given) || given == 0) throw new InvalidDataException($"steps is \"{Value("steps")}\"; it has to be a number from 1 on");
                steps = given;
            }

            var body = (head.Success ? text.Substring(head.Length) : text).Replace("\r\n", "\n").Trim('\uFEFF', '\n', ' ', '\t');
            if (body == Unwritten) throw new InvalidDataException("nobody has written yet what it has to do");
            if (body.Length == 0) throw new InvalidDataException("it says nothing about what to do; write that below the second ---");
            var tools = Value("tools").Trim('[', ']').Split(',').Select(t => t.Trim().Trim('"', '\'')).Where(t => t.Length > 0).ToList();
            return SubagentKind.Own(name, kind, Value("description"), body, path, tools, steps);

            string Value(string key) => values.TryGetValue(key, out var value) ? value : "";
        }

        /// <summary>Why an agent cannot have a name; null when it can.</summary>
        static string? WhyNot(string name) =>
            !GoodName.IsMatch(name) ? $"\"{name}\" cannot be its name: one word of up to 40 letters, digits, - and _, not only digits"
            : SubagentKind.IsTaken(name) || name.Equals(New, StringComparison.OrdinalIgnoreCase) ? $"the name \"{name}\" is taken by NexaCoder itself" : null;

        /// <summary>
        /// Writes a file for a new agent, to be filled in, into .nexacoder/agents of the repository and returns its path. Throws
        /// <see cref="InvalidOperationException"/> when there is one, or it cannot have that name.
        /// </summary>
        public string Create(string name)
        {
            name = name.Trim();
            if (WhyNot(name) is { } reason) throw new InvalidOperationException(char.ToUpperInvariant(reason[0]) + reason.Substring(1) + ".");
            if (Find(name) is { } there) throw new InvalidOperationException($"There is an agent \"{name}\" already: {Display(there.Path!)}");
            var folder = Path.Combine(StateDirectory.Ensure(_root), "agents");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name + ".md");
            if (File.Exists(path)) throw new InvalidOperationException($"There is a file for it already: {Display(path)}");
            try
            {
                using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(true));
                file.Write((Template.Replace("{name}", name) + Unwritten + "\n").Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"The file for the agent cannot be written: {ex.Message}", ex);
            }

            return path;
        }

        /// <summary>What to tell the user about a file that <see cref="Create"/> wrote.</summary>
        public static string Written(string name, string path) =>
            $"Fill in what it is for and what it has to do, save it, and use it with /agent {name} <task>:\n{path}\nOnly this PC has it. In .agents/agents of the repository it goes to the others with git; in {UserFolder} it is there in every project.";

        const string Unwritten = "Write here what it has to look at, what counts as a mistake, and what its report should say.";

        const string Template = @"---
name: {name}
description: What it is for, in one line
# explore: searches and reads. review: also builds and tests. edit: also changes files, and asks you as always.
kind: explore
# Only some of the tools of that kind, for example: read, grep, find_symbol
# tools:
# At most so many steps:
# steps: 20
---
";

        /// <summary>A file of the repository by its path in it, another one in full.</summary>
        string Display(string path) => PathUtil.IsUnder(_root, path) ? PathUtil.Relative(_root, path) : path;

        /// <summary>The own agents, for the user: what each is for, what it may do and where it is from; empty when there is none.</summary>
        public string Describe()
        {
            var agents = Read(out var problems);
            var sb = new StringBuilder();
            foreach (var agent in agents)
            {
                sb.Append(sb.Length == 0 ? "Your own agents:" : "").Append($"\n  {agent.Name}: ").Append(agent.Description.Length > 0 ? agent.Description.TrimEnd('.') : "no description")
                    .Append($" ({agent.Base.Name}, {Display(agent.Path!)})");
            }

            foreach (var problem in problems) sb.Append(sb.Length == 0 ? "" : "\n").Append(problem);
            return sb.ToString();
        }
    }
}
