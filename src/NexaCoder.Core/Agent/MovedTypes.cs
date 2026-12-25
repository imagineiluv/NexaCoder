using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// A small model that has to move a type writes it to the new file and forgets the old one. The build then says that the type
    /// is defined already, but not where, and the model gives the copy another namespace. This finds the place that is left.
    /// </summary>
    public static class MovedTypes
    {
        static readonly Regex Declaration = new(
            @"^[ \t]*(?:\[[^\]\r\n]*\][ \t]*)*(?<mods>(?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|ref|unsafe|new)[ \t]+)*)" +
            @"(?:class|struct|interface|enum|record(?:[ \t]+(?:class|struct))?)[ \t]+(?<name>\w+)", RegexOptions.Multiline | RegexOptions.CultureInvariant);

        static readonly Regex AsksToMove = new(@"옮겨|옮기|옮긴|이동|분리|빼내|나눠|나누|\b(?:mov(?:e|ing)|split|extract|separate)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The type declared on a line of code, or null.</summary>
        public static string? NameOn(string line) => Declaration.Match(line) is { Success: true } m ? m.Groups["name"].Value : null;

        /// <summary>The types that this request added to a file and that another file of the project still has, when the request asks to move something; else null.</summary>
        public static string? StillThere(string request, IEnumerable<ChangedFile> files, ToolContext context)
        {
            if (!AsksToMove.IsMatch(request)) return null;
            foreach (var file in files.Where(f => f.Exists && IsCSharp(f.Target)))
            {
                try
                {
                    var before = file.Original is null || !File.Exists(file.Original) ? new HashSet<string>() : new HashSet<string>(Names(TextFile.Read(file.Original).Text));
                    foreach (var name in Names(TextFile.Read(file.Target).Text).Where(n => !before.Contains(n)))
                    {
                        if (Elsewhere(name, file.Target, context) is not { } other) continue;
                        return $"{name} was added to {context.Display(file.Target)}, and {context.Display(other.Path)} still has it, line {other.Line}. If the request is to move it, {HowToDelete(name, context.Display(other.Path))}. " +
                               "The moved type keeps the namespace it had there.";
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // only a hint
                }
            }

            return null;
        }

        /// <summary>The call that deletes a declaration, in words for the model.</summary>
        public static string HowToDelete(string name, string display) =>
            $"delete it there: replace_symbol with path \"{display}\", symbol \"{name}\", new_code \"\" and delete_members true";

        /// <summary>Another file of the same project that declares a type of this name, not as a part of a partial one.</summary>
        public static (string Path, int Line)? Elsewhere(string name, string file, ToolContext context)
        {
            foreach (var other in context.Walker.EnumerateFiles(ProjectFolder(file, context.Root)).Where(IsCSharp))
            {
                if (PathUtil.Comparer.Equals(other, file)) continue;
                try
                {
                    var text = TextFile.Read(other).Text;
                    if (text.IndexOf(name, StringComparison.Ordinal) < 0) continue;
                    foreach (Match m in Declaration.Matches(text))
                    {
                        if (m.Groups["name"].Value == name && !m.Groups["mods"].Value.Contains("partial")) return (other, text.Take(m.Index).Count(c => c == '\n') + 1);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // the next one
                }
            }

            return null;
        }

        static IEnumerable<string> Names(string text) =>
            Declaration.Matches(text).Cast<Match>().Where(m => !m.Groups["mods"].Value.Contains("partial")).Select(m => m.Groups["name"].Value).Distinct();

        static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

        static string ProjectFolder(string file, string root)
        {
            for (var folder = Path.GetDirectoryName(file); folder is not null && PathUtil.IsUnder(root, folder); folder = Path.GetDirectoryName(folder))
            {
                if (Directory.EnumerateFiles(folder, "*.csproj").Any()) return folder;
            }

            return root;
        }
    }
}
