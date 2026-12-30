using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools.Routing;

namespace NexaCoder.Core.Agent
{
    /// <summary>A part of a skill, given when the request has one of its words.</summary>
    public sealed record SkillSection(string Title, IReadOnlyList<string> Words, string Text);

    /// <summary>What to know for one kind of code: a markdown file with a few lines in front that say when it is for.</summary>
    public sealed class Skill
    {
        static readonly Regex FrontMatter = new(@"\A\s*---\r?\n(?<head>.*?)\r?\n---[ \t]*(?:\r?\n|\z)", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        static readonly Regex Heading = new(@"^#{1,6}[ \t]+(?<title>[^(\r\n]+?)[ \t]*(?:\((?<words>[^)\r\n]*)\))?[ \t]*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

        public string Name { get; private init; } = "";

        public string Description { get; private init; } = "";

        /// <summary>Words of a request that is for this kind of code.</summary>
        public IReadOnlyList<string> Words { get; private init; } = Array.Empty<string>();

        /// <summary>Globs of the files that are of this kind.</summary>
        public IReadOnlyList<string> Files { get; private init; } = Array.Empty<string>();

        /// <summary>Texts of which a project file has one when the project is of this kind; none: every project.</summary>
        public IReadOnlyList<string> Projects { get; private init; } = Array.Empty<string>();

        /// <summary>Globs (with a *) of files and words of a request: a folder with other files only and a request without these words is not for this skill; none: every folder is.</summary>
        public IReadOnlyList<string> Needs { get; private init; } = Array.Empty<string>();

        /// <summary>The text before the first heading, which always goes with the skill.</summary>
        public string Intro { get; private init; } = "";

        public IReadOnlyList<SkillSection> Sections { get; private init; } = Array.Empty<SkillSection>();

        /// <summary>The file it was read from; null for one that comes with NexaCoder.</summary>
        public string? Path { get; private init; }

        /// <summary>Only its description says when it is for, as in a skill written for another agent.</summary>
        public bool IsDescribed { get; private init; }

        /// <summary>Null when the text says nothing.</summary>
        /// <param name="name">Used when the text gives none.</param>
        public static Skill? Parse(string name, string text, string? path)
        {
            var head = FrontMatter.Match(text);
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in head.Groups["head"].Value.Split('\n'))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) values[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim().Trim('"', '\'');
            }

            var body = (head.Success ? text.Substring(head.Length) : text).Replace("\r\n", "\n");
            var headings = Heading.Matches(body).Cast<Match>().ToList();
            var sections = headings.Select((h, i) =>
            {
                int start = h.Index + h.Length, end = i + 1 < headings.Count ? headings[i + 1].Index : body.Length;
                return new SkillSection(h.Groups["title"].Value.Trim(), List(h.Groups["words"].Value), body.Substring(start, end - start).Trim());
            }).Where(s => s.Text.Length > 0).ToList();
            var intro = body.Substring(0, headings.Count > 0 ? headings[0].Index : body.Length).Trim();
            if (intro.Length == 0 && sections.Count == 0) return null;
            if (Value("name") is { Length: > 0 } given) name = given;
            var words = List(Value("words"));
            var files = List(Value("files"));
            var projects = List(Value("projects"));
            var needs = List(Value("needs"));

            // A skill written for another agent has only a name and a description.
            bool described = words.Count == 0 && files.Count == 0 && projects.Count == 0 && needs.Count == 0 && sections.All(s => s.Words.Count == 0);
            if (described) words = new[] { name };
            return new Skill { Name = name, Description = Value("description"), Words = words, Files = files, Projects = projects, Needs = needs, Intro = intro, Sections = sections, Path = path, IsDescribed = described };

            string Value(string key) => values.TryGetValue(key, out var value) ? value : "";
        }

        static IReadOnlyList<string> List(string text) =>
            text.Trim('[', ']').Split(',').Select(w => w.Trim().Trim('"', '\'')).Where(w => w.Length > 0).ToList();
    }

    /// <summary>What goes with a request or under a file, and the skills it is from, for the user.</summary>
    public sealed record SkillNote(string Text, IReadOnlyList<string> From);

    /// <summary>
    /// Short guides for a kind of code (C#, WPF, Windows Forms), given to the model when a request or a file it opens is about that
    /// (agent.skills): a small model does not choose what to read, and all of them in the prompt would leave no room for the code. In a
    /// small window only the parts whose words are in the request are given. What was not given can be opened with the tool skill
    /// (<see cref="SkillReader"/>). Own ones are SKILL.md files in .agents/skills/name or
    /// .nexacoder/skills/name of the repository, or in ~/.nexacoder/skills/name; one with the name of a built-in skill replaces it.
    /// </summary>
    public sealed class Skills
    {
        const int SmallWindow = 16384;
        const int SmallWindowChars = 1500;
        const int MaxChars = 6000;
        const int MaxProjects = 200;
        const int MaxDescribed = 2;
        const int MinHead = 400;
        const int MaxLeft = 12;
        const int MaxFiles = 20000;
        const string Resource = "NexaCoder.Skills.";

        static readonly Lazy<IReadOnlyList<Skill>> Included = new(ReadIncluded);

        readonly string _root;
        readonly FileWalker _walker;
        readonly string? _userFolder;
        readonly HashSet<string> _hasProject = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _hasNeeded = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<Skill>? _all;

        /// <param name="userFolder"><see cref="UserFolder"/>, or null for none.</param>
        public Skills(string root, FileWalker walker, string? userFolder = null)
        {
            _root = root;
            _walker = walker;
            _userFolder = userFolder;
        }

        /// <summary>~/.nexacoder/skills: the user's own, for every repository.</summary>
        public static string UserFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexacoder", "skills");

        /// <summary>Those that come with NexaCoder.</summary>
        public static IReadOnlyList<Skill> BuiltIn => Included.Value;

        public static bool IsOn(NexaConfig config) => !string.Equals((config.Agent.Skills ?? "").Trim(), "off", StringComparison.OrdinalIgnoreCase);

        public static bool IsSmall(NexaConfig config) => config.Llm.ContextWindow < SmallWindow;

        /// <summary>The skills that agent.skills leaves on.</summary>
        public IReadOnlyList<Skill> Usable(NexaConfig config) => IsOn(config) ? Active(_all ?? Read(), config) : Array.Empty<Skill>();

        /// <summary>
        /// Those the model is told about, to open them itself. In a small window only the own ones: the built-in ones are given by their words, and
        /// every line about a tool is taken from the code.
        /// </summary>
        public IReadOnlyList<Skill> ToOpen(NexaConfig config) => Usable(config).Where(s => s.Path is not null || !IsSmall(config)).ToList();

        /// <summary>Every skill there is, the own ones read again.</summary>
        public IReadOnlyList<Skill> Read()
        {
            var skills = new List<Skill>();
            foreach (var folder in new[] { Path.Combine(_root, ".nexacoder", "skills"), Path.Combine(_root, ".agents", "skills"), _userFolder })
            {
                if (folder is null || !Directory.Exists(folder)) continue;
                foreach (var own in Directory.GetDirectories(folder).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var file = Path.Combine(own, "SKILL.md");
                    try
                    {
                        if (File.Exists(file) && Skill.Parse(Path.GetFileName(own), TextFile.Read(file).Text, file) is { } skill) skills.Add(skill);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Only a help.
                    }
                }
            }

            return _all = skills.Concat(BuiltIn).GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        }

        /// <summary>The skills there are, for the user: where each is from, what it is about, and whether it is used.</summary>
        public string Describe(NexaConfig config)
        {
            var skills = Read();
            var active = IsOn(config) ? Active(skills, config) : Array.Empty<Skill>();
            var sb = new StringBuilder(IsOn(config) ? "Skills go with a request for a change, or under a file the model opens, when they are about it (agent.skills: " + config.Agent.Skills + "):" : "Skills are off (agent.skills):");
            foreach (var skill in skills)
            {
                sb.Append("\n  ").Append(skill.Name).Append(active.Contains(skill) || !IsOn(config) ? "" : " (not used)").Append(": ").Append(skill.Description.Length > 0 ? skill.Description : "no description");
                if (skill.Sections.Count > 0) sb.Append("\n      ").Append(string.Join(", ", skill.Sections.Select(s => s.Title)));
                sb.Append("\n      ").Append(skill.Path ?? "comes with NexaCoder");
            }

            return sb.Append("\nYour own: .agents/skills/<name>/SKILL.md in the repository, or ").Append((_userFolder ?? UserFolder).TrimEnd('\\', '/')).Append("\\<name>\\SKILL.md")
                .Append(" for every repository. The name of a built-in one replaces it.").ToString();
        }

        /// <summary>
        /// The skills to ask the model about: only their descriptions say when they are for, and none of them has the words of the request. In a
        /// large window the model has them all before it, in the description of the tool.
        /// </summary>
        public IReadOnlyList<Skill> Undecided(string request, NexaConfig config)
        {
            if (!IsOn(config) || !config.Agent.AskForSkills || !IsSmall(config) || Wanted(request) is not { } text || Recipes.KindOf(request) is "rename" or "build") return Array.Empty<Skill>();
            var described = Active(Read(), config).Where(s => s.IsDescribed && s.Path is not null && s.Description.Length > 0).ToList();
            return described.Any(s => Hits(s.Words, text) > 0 || SkillDescription.Score(s.Name, s.Description, text) >= SkillDescription.Enough) ? Array.Empty<Skill>() : described;
        }

        /// <summary>The note for a request, or null when it asks for no change or no skill fits.</summary>
        /// <param name="given">Whether the conversation has a text already.</param>
        /// <param name="chosen">Names of skills that were found in another way (<see cref="SkillChoice"/>).</param>
        public SkillNote? For(string request, NexaConfig config, Func<string, bool> given, IReadOnlyList<string>? chosen = null)
        {
            if (!IsOn(config) || Wanted(request) is not { } text) return null;
            var skills = Active(Read(), config).Where(s => HasNeeded(s, text)).ToList();
            var named = skills.Where(s => Hits(s.Words, text) > 0 || (s.Files.Count > 0 && NamesFile(s, text) && HasProject(s))).ToList();
            named.AddRange(skills.Except(named).Where(s => s.IsDescribed).Select(s => (Skill: s, Score: SkillDescription.Score(s.Name, s.Description, text)))
                .Where(s => s.Score >= SkillDescription.Enough).OrderByDescending(s => s.Score).Take(MaxDescribed).Select(s => s.Skill).ToList());
            if (chosen is not null) named.InsertRange(0, skills.Where(s => chosen.Contains(s.Name, StringComparer.OrdinalIgnoreCase) && !named.Contains(s)).ToList());
            if (!named.Any(s => s.Projects.Count > 0) && OfNamedWindow(skills, text) is { } window) named.Add(window);

            // "WPF" says which of the two window kinds of a repository is meant. Without it and with both there, the first file tells.
            var others = skills.Except(named).Where(s => s.Sections.Any(p => Hits(p.Words, text) > 0)).ToList();
            var kinds = others.Where(s => s.Projects.Count > 0).ToList();
            if (kinds.Count > 0 && (named.Any(n => n.Projects.Count > 0) || (kinds = kinds.Where(HasProject).ToList()).Count > 1)) kinds.Clear();

            // What fits best comes first, for the room may end: "고객별로 묶어서 합계를" is more about LINQ than about a total in a window.
            var parts = kinds.Concat(others.Where(s => s.Projects.Count == 0)).OrderByDescending(s => s.Sections.Max(p => Hits(p.Words, text))).ToList();
            return Note(named, parts, text, config, given);
        }

        /// <summary>The note under a file that the model opened or wrote, or null when there is none or the model has it already.</summary>
        public SkillNote? ForFile(string path, string request, NexaConfig config, Func<string, bool> given)
        {
            if (!IsOn(config) || Wanted(request) is not { } text) return null;
            var name = path.Replace('\\', '/').Split('/').Last();
            var skills = Active(_all ?? Read(), config).Where(s => s.Files.Any(f => Glob.IsMatch(f, name)) && HasProject(s)).ToList();
            return skills.Count == 0 ? null : Note(skills, Array.Empty<Skill>(), text, config, given);
        }

        /// <summary>
        /// The text to compare with, or null for a request that does not ask for a change. One without any sign ("너비를 맞춰 주세요") is taken for
        /// a change, as its tools are.
        /// </summary>
        static string? Wanted(string request) =>
            RuleClassifier.Classify(request).Groups.Contains(ToolGroups.Edit) ? RuleClassifier.WithoutNegated(request) : null;

        /// <summary>"MainForm에 버튼을": the one kind of window that has files of that name here, MainForm.Designer.cs or MainForm.xaml.</summary>
        Skill? OfNamedWindow(IEnumerable<Skill> skills, string text)
        {
            var kinds = skills.Where(s => s.Projects.Count > 0 && s.Files.Any(f => f.StartsWith("*.", StringComparison.Ordinal))).ToList();
            var names = new HashSet<string>(Regex.Matches(text, @"(?<![A-Za-z0-9_./\\])[A-Z][A-Za-z0-9_]{3,}(?![A-Za-z0-9_/\\])", RegexOptions.CultureInvariant).Cast<Match>().Select(m => m.Value), StringComparer.OrdinalIgnoreCase);
            if (kinds.Count == 0 || names.Count == 0) return null;
            var found = new HashSet<Skill>();
            foreach (var file in _walker.EnumerateFiles(_root).Take(MaxFiles).Select(Path.GetFileName))
            {
                int dot = file!.IndexOf('.');
                if (dot > 0 && names.Contains(file.Substring(0, dot))) found.UnionWith(kinds.Where(k => k.Files.Any(f => Glob.IsMatch(f, file))));
            }

            return found.Count == 1 ? found.Single() : null;
        }

        static IReadOnlyList<Skill> Active(IReadOnlyList<Skill> skills, NexaConfig config)
        {
            var setting = (config.Agent.Skills ?? "").Trim();
            if (setting.Length == 0 || setting.ToLowerInvariant() is "on" or "auto") return skills;
            var names = setting.Split(',').Select(n => n.Trim()).ToList();
            return skills.Where(s => names.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        /// <param name="whole">Skills the request or the file is about: in a large window with all their parts.</param>
        /// <param name="parts">Skills of which only the parts that the request has a word of are given.</param>
        static SkillNote? Note(IReadOnlyList<Skill> whole, IReadOnlyList<Skill> parts, string text, NexaConfig config, Func<string, bool> given)
        {
            bool small = IsSmall(config);
            int room = small ? SmallWindowChars : MaxChars;
            var sb = new StringBuilder();
            var from = new List<string>();
            foreach (var skill in whole.Concat(parts))
            {
                bool all = !small && whole.Contains(skill);
                var titles = new List<string>();
                bool own = skill.Path is not null;
                bool added = Add(skill.Name, skill.Intro) || (own && AddHead(skill));
                var left = new List<string>();
                foreach (var section in skill.Sections.Select(s => (Section: s, Hits: Hits(s.Words, text)))
                             .Where(s => all || s.Hits > 0 || (s.Section.Words.Count == 0 && whole.Contains(skill))).OrderByDescending(s => s.Hits).Select(s => s.Section))
                {
                    if (Add(skill.Name + ", " + section.Title, section.Text)) titles.Add(section.Title);
                    else if (own && !given(section.Text)) left.Add(section.Title);
                }

                if ((added || titles.Count > 0) && own)
                {
                    // No room, or no word of the request in them: the model sees that they are there.
                    left.AddRange(skill.Sections.Select(s => s.Title).Where(t => !titles.Contains(t) && !left.Contains(t)));
                    left.AddRange(SkillReader.FilesOf(skill).Take(MaxLeft));
                    if (left.Count > 0) sb.Append($"\nMore of {skill.Name}, to open with the tool skill (name and part): ").Append(string.Join("; ", left.Take(MaxLeft))).Append('.');
                }

                if (added || titles.Count > 0) from.Add(titles.Count == 0 ? skill.Name : $"{skill.Name} ({string.Join(", ", titles)})");
            }

            return from.Count == 0 ? null : new SkillNote("What to watch for in this kind of code. Leave out what does not apply; the request itself comes first:" + sb, from);

            // Longer than there is room for: its beginning, and how to get the rest.
            bool AddHead(Skill skill)
            {
                if (skill.Intro.Length <= room || room < MinHead) return false;
                var head = SkillReader.Head(skill.Intro, room);
                if (given(head.TrimEnd())) return false;
                room = 0;
                sb.Append("\n[").Append(skill.Name).Append("]\n").Append(head.TrimEnd()).Append($"\n... The rest: call skill with name \"{skill.Name}\" and offset={head.Length}.");
                return true;
            }

            bool Add(string title, string lines)
            {
                if (lines.Length == 0 || lines.Length > room || given(lines)) return false;
                room -= lines.Length;
                sb.Append("\n[").Append(title).Append("]\n").Append(lines);
                return true;
            }
        }

        static bool NamesFile(Skill skill, string text) =>
            Regex.Matches(text, @"[\w./\\-]+\.[A-Za-z0-9]+", RegexOptions.CultureInvariant).Cast<Match>()
                .Any(m => skill.Files.Any(f => Glob.IsMatch(f, m.Value.Replace('\\', '/').Split('/').Last())));

        /// <summary>How many of the words are in the text. An English word has to stand alone; a Korean one can go on with a particle ("표를", not "목표를").</summary>
        static int Hits(IReadOnlyList<string> words, string text) => words.Count(w =>
        {
            for (int at = text.IndexOf(w, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(w, at + 1, StringComparison.OrdinalIgnoreCase))
            {
                int end = at + w.Length;
                bool begins = at == 0 || !(IsLatin(w[0]) && IsLatin(text[at - 1])) && !(IsHangul(w[0]) && IsHangul(text[at - 1]));
                if (begins && !(IsLatin(w[w.Length - 1]) && end < text.Length && IsLatin(text[end]))) return true;
            }

            return false;
        });

        static bool IsLatin(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';

        static bool IsHangul(char c) => c is >= '가' and <= '힣';

        /// <summary>
        /// In a folder with workflow files and address lists, "이벤트 신호" brought rules about C# events into a window of 8K. An empty folder can become anything.
        /// </summary>
        bool HasNeeded(Skill skill, string text)
        {
            if (skill.Needs.Count == 0 || _hasNeeded.Contains(skill.Name)) return true;
            var globs = skill.Needs.Where(n => n.IndexOf('*') >= 0).ToList();
            if (Hits(skill.Needs.Except(globs).ToList(), text) > 0) return true;
            int count = 0;
            foreach (var file in _walker.EnumerateFiles(_root))
            {
                var name = Path.GetFileName(file);
                if (globs.Any(g => Glob.IsMatch(g, name)))
                {
                    _hasNeeded.Add(skill.Name);
                    return true;
                }

                if (++count >= MaxFiles) return true; // too many to say that there is none
            }

            return count == 0;
        }

        bool HasProject(Skill skill)
        {
            if (skill.Projects.Count == 0 || _hasProject.Contains(skill.Name)) return true;
            foreach (var file in _walker.EnumerateFiles(_root).Where(f => f.EndsWith("proj", StringComparison.OrdinalIgnoreCase)).Take(MaxProjects))
            {
                try
                {
                    var text = File.ReadAllText(file);
                    if (!skill.Projects.Any(p => text.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    _hasProject.Add(skill.Name);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another project may tell.
                }
            }

            return false;
        }

        static IReadOnlyList<Skill> ReadIncluded()
        {
            var assembly = typeof(Skills).Assembly;
            var skills = new List<Skill>();
            foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Resource, StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal))
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!, Encoding.UTF8);
                if (Skill.Parse(Path.GetFileNameWithoutExtension(resource.Substring(Resource.Length)), reader.ReadToEnd(), null) is { } skill) skills.Add(skill);
            }

            return skills;
        }
    }
}
