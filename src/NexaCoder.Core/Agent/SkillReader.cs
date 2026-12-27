using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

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

        /// <summary>Open a previously parsed skill without filesystem access (built-in skills only).</summary>
        public static string? Read(IReadOnlyList<Skill> skills, string name, string? part, int offset, int maxChars, out string error)
        {
            var builtIn = skills.Where(s => s.Path is null).ToList();
            var result = ReadCoreAsync(builtIn, null, name, part, offset, maxChars, null, CancellationToken.None).GetAwaiter().GetResult();
            error = result.Error;
            return result.Text;
        }

        /// <summary>Discover using the actual call context; never use a catalog cached under a different policy.</summary>
        public static Task<(string? Text, string Error)> ReadAsync(Skills owner, NexaConfig config, string name, string? part, int offset,
            int maxChars, ToolContext context, CancellationToken cancellationToken) =>
            ReadCoreAsync(owner.Usable(config, context), owner, name, part, offset, maxChars, context, cancellationToken);

        static async Task<(string? Text, string Error)> ReadCoreAsync(IReadOnlyList<Skill> skills, Skills? owner, string name, string? part,
            int offset, int maxChars, ToolContext? context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            name = name.Trim();
            var skill = skills.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (skill is null)
                return (null, $"There is no skill '{name}'. There are: {string.Join(", ", skills.Select(s => s.Name))}.");
            if (skill.Path is not null && (owner is null || context is null || !owner.CanDiscover(skill.Path, context)))
                return (null, "Skill is not available under the current read permissions.");

            var files = owner is null ? Array.Empty<string>() :
                owner.CompanionFiles(skill, context);
            part = part?.Trim().TrimStart('#', ' ');
            string title = skill.Name, text;
            var more = new List<string>();
            if (string.IsNullOrEmpty(part))
            {
                text = Whole(skill);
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
            else if (owner is not null && context is not null && part is not null && CompanionPath(skill, part, p => owner.CanTraverse(p, context)) is { } path)
            {
                // Resolve the exact named file, not a path selected by an untrusted recursive listing. No read, length
                // or existence check is made before authorization. Ask files are never advertised by discovery.
                if (!owner.CanOpenCompanion(path, context)) return (null, "Skill part is not available under the current read permissions.");
                var denied = await context.AuthorizeAsync("read", path, "Read skill companion", null, cancellationToken);
                if (denied is not null || !owner.CanOpenCompanion(path, context) ||
                    context.Permissions.Evaluate("read", context.Display(path)) == PermissionEffect.Deny ||
                    CompanionPath(skill, part, p => owner.CanTraverse(p, context)) is not { } rechecked ||
                    !PathUtil.Comparer.Equals(path, rechecked))
                    return (null, "Skill part is not available under the current read permissions.");
                if (!File.Exists(path)) return Missing(skill, part, files);
                try
                {
                    if (new FileInfo(path).Length > Math.Min(MaxFileBytes, context.Limits.MaxFileBytes))
                        return (null, "Skill companion is too large to read here.");
                    text = TextFile.Read(path).Text;
                    if (!owner.CanOpenCompanion(path, context) || context.Permissions.Evaluate("read", context.Display(path)) == PermissionEffect.Deny)
                        return (null, "Skill part is not available under the current read permissions.");
                    title += ", " + PathUtil.Relative(Path.GetDirectoryName(skill.Path!)!, path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    return (null, "Skill companion cannot be read.");
                }
            }
            else return Missing(skill, part, files);

            offset = Math.Max(0, Math.Min(offset, text.Length));
            maxChars = Math.Max(1, maxChars);
            var shown = Head(text.Substring(offset), maxChars);
            var sb = new StringBuilder("[").Append(title).Append(offset > 0 ? $", from {offset}" : "").Append("]\n").Append(shown.TrimEnd());
            if (offset + shown.Length < text.Length) sb.Append($"\n\nMore follows: call skill with the same name{(string.IsNullOrEmpty(part) ? "" : " and part")}, and offset={offset + shown.Length}.");
            foreach (var line in more) sb.Append("\n\n").Append(line).Append('.');
            return (sb.ToString(), "");
        }

        static (string? Text, string Error) Missing(Skill skill, string? part, IReadOnlyList<string> files)
        {
            var has = skill.Sections.Select(s => s.Title).Concat(files.Take(MaxFiles)).ToList();
            return (null, $"The skill {skill.Name} has no part '{part}'. " +
                (has.Count == 0 ? "It has no parts: call skill with the name only." : $"It has: {string.Join("; ", has)}."));
        }

        internal static string? CompanionPath(Skill skill, string part, Func<string, bool> mayTraverse)
        {
            if (skill.Path is null || Path.GetDirectoryName(skill.Path) is not { } folder) return null;
            var segments = part.Replace('\\', '/').Split('/');
            if (segments.Any(p => p.Length == 0 || p is "." or ".." || p.IndexOf(':') >= 0 ||
                p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.EndsWith(".", StringComparison.Ordinal) || p.EndsWith(" ", StringComparison.Ordinal))) return null;
            try
            {
                if (!mayTraverse(folder)) return null;
                string path = folder;
                foreach (var segment in segments.Take(segments.Length - 1))
                {
                    path = Path.Combine(path, segment);
                    if (!PathUtil.IsUnder(folder, path) || !mayTraverse(path)) return null;
                }
                path = PathUtil.Normalize(Path.Combine(path, segments[segments.Length - 1]));
                return PathUtil.IsUnder(folder, path) && !PathUtil.Comparer.Equals(path, skill.Path) && !BinaryName(path) ? path : null;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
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
        internal static IReadOnlyList<string> FilesOf(Skill skill, Func<string, bool> mayRead, Func<string, bool> mayTraverse)
        {
            if (skill.Path is null || Path.GetDirectoryName(skill.Path) is not { } folder || !mayRead(skill.Path) || !mayTraverse(folder))
                return Array.Empty<string>();
            var files = new List<string>();
            var stack = new Stack<string>();
            stack.Push(folder);
            int remaining = MaxFolderFiles;
            while (remaining > 0 && stack.Count > 0)
            {
                var dir = stack.Pop();
                if (!PathUtil.IsUnder(folder, dir) || !mayTraverse(dir)) continue;
                string[] entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir).Take(remaining).ToArray(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
                remaining -= entries.Length;
                foreach (var path in entries)
                {
                    if (!PathUtil.IsUnder(folder, path)) continue;
                    if (Directory.Exists(path))
                    {
                        if (mayTraverse(path)) stack.Push(path);
                    }
                    else if (!PathUtil.Comparer.Equals(path, skill.Path) && !BinaryName(path) && mayRead(path))
                        files.Add(PathUtil.Relative(folder, path));
                }
            }
            return files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }
        static bool BinaryName(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".ico" or ".pdf" or ".zip" or ".dll" or ".exe" or ".docx" or ".xlsx" or ".pptx" or ".ttf";

        static string Clip(string text, int length) => text.Length <= length ? text : text.Substring(0, length).TrimEnd() + "...";
    }
}
