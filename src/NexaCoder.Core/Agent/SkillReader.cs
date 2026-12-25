using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// What the model opens itself: it sees the name and the description of each skill, and gets the text, one part of it or a file that comes
    /// with it only when it asks. So a skill can be longer than a small window has room for.
    /// </summary>
    public static class SkillReader
    {
        const int MaxFiles = 20;
        const int MaxFolderFiles = 500;
        const long MaxFileBytes = 1000000;

        /// <summary>One line for each skill, for the description of the tool; empty when there is nothing to open.</summary>
        public static string Catalog(IReadOnlyList<Skill> skills, bool isSmall)
        {
            int most = isSmall ? 8 : 40, length = isSmall ? 140 : 300;
            var sb = new StringBuilder();
            foreach (var skill in skills.Take(most)) sb.Append("\n- ").Append(skill.Name).Append(": ").Append(Clip(skill.Description.Length > 0 ? skill.Description : string.Join(", ", skill.Words), length));
            if (skills.Count > most) sb.Append("\n- also: ").Append(string.Join(", ", skills.Skip(most).Select(s => s.Name)));
            return sb.ToString();
        }

        /// <summary>The text of a skill from <paramref name="offset"/> on, or null with what is wrong.</summary>
        /// <param name="part">The title of a part, or a file that comes with the skill; null for the skill itself.</param>
        public static string? Read(IReadOnlyList<Skill> skills, string name, string? part, int offset, int maxChars, out string error)
        {
            error = "";
            name = name.Trim();
            var skill = skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (skill is null)
            {
                error = $"There is no skill '{name}'. There are: {string.Join(", ", skills.Select(s => s.Name))}.";
                return null;
            }

            var files = FilesOf(skill);
            part = part?.Trim().TrimStart('#', ' ');
            string title = skill.Name, text;
            var more = new List<string>();
            if (string.IsNullOrEmpty(part))
            {
                text = Whole(skill);

                // Of a long one its first lines and what else there is, not the first pages of everything.
                if (offset <= 0 && text.Length > maxChars && skill.Sections.Count > 1 && skill.Intro.Length <= maxChars)
                {
                    text = skill.Intro;
                    more.Add("Its parts, each with a call of its own (name and part): " + string.Join("; ", skill.Sections.Select(s => s.Title)));
                }

                if (files.Count > 0) more.Add("Files that come with it (name and part): " + string.Join(", ", files.Take(MaxFiles)) + (files.Count > MaxFiles ? $" and {files.Count - MaxFiles} more" : ""));
            }
            else if (skill.Sections.FirstOrDefault(s => s.Title.Equals(part, StringComparison.OrdinalIgnoreCase)) is { } section)
            {
                title += ", " + section.Title;
                text = section.Text;
            }
            else if (files.FirstOrDefault(f => f.Equals(part!.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)) is { } file)
            {
                title += ", " + file;
                try
                {
                    var path = Path.Combine(Path.GetDirectoryName(skill.Path!)!, file);
                    if (new FileInfo(path).Length > MaxFileBytes)
                    {
                        error = $"{file} is too large to read here.";
                        return null;
                    }

                    text = TextFile.Read(path).Text;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    error = $"{file} cannot be read: {ex.Message}";
                    return null;
                }
            }
            else
            {
                var has = skill.Sections.Select(s => s.Title).Concat(files.Take(MaxFiles)).ToList();
                error = $"The skill {skill.Name} has no part '{part}'. " + (has.Count == 0 ? "It has no parts: call skill with the name only." : $"It has: {string.Join("; ", has)}.");
                return null;
            }

            offset = Math.Max(0, Math.Min(offset, text.Length));
            var shown = Head(text.Substring(offset), maxChars);
            var sb = new StringBuilder("[").Append(title).Append(offset > 0 ? $", from {offset}" : "").Append("]\n").Append(shown.TrimEnd());
            if (offset + shown.Length < text.Length) sb.Append($"\n\nMore follows: call skill with the same name{(string.IsNullOrEmpty(part) ? "" : " and part")}, and offset={offset + shown.Length}.");
            foreach (var line in more) sb.Append("\n\n").Append(line).Append('.');
            return sb.ToString();
        }

        /// <summary>The skill as one text, as <see cref="Read"/> counts its characters.</summary>
        internal static string Whole(Skill skill) =>
            string.Join("\n\n", new[] { skill.Intro }.Concat(skill.Sections.Select(s => "## " + s.Title + "\n" + s.Text)).Where(t => t.Length > 0));

        /// <summary>Whole lines of a text, at most so many characters.</summary>
        internal static string Head(string text, int maxChars)
        {
            if (text.Length <= maxChars) return text;
            int line = text.LastIndexOf('\n', maxChars - 1);
            return text.Substring(0, line > maxChars / 2 ? line + 1 : maxChars);
        }

        /// <summary>The other files in the folder of a skill, with / between folders. Nothing outside of it can be named.</summary>
        internal static IReadOnlyList<string> FilesOf(Skill skill)
        {
            if (skill.Path is null || Path.GetDirectoryName(skill.Path) is not { } folder) return Array.Empty<string>();
            try
            {
                return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Take(MaxFolderFiles).Where(f => !PathUtil.Comparer.Equals(f, skill.Path) && !BinaryName(f))
                    .Select(f => f.Substring(folder.Length).TrimStart('\\', '/').Replace('\\', '/')).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Array.Empty<string>();
            }
        }

        static bool BinaryName(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".ico" or ".pdf" or ".zip" or ".dll" or ".exe" or ".docx" or ".xlsx" or ".pptx" or ".ttf";

        static string Clip(string text, int length) => text.Length <= length ? text : text.Substring(0, length).TrimEnd() + "...";
    }
}
