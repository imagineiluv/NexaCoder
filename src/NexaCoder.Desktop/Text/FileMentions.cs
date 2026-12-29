using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NexaCoder.Core.Files;

namespace NexaCoder.Desktop.Text
{
    /// <summary>A file or folder of the repository, for completing @ in the prompt.</summary>
    public sealed class FileEntry
    {
        public FileEntry(string path, bool isDirectory, DateTime modified)
        {
            Path = path;
            IsDirectory = isDirectory;
            Modified = modified;
            Name = path.Substring(path.LastIndexOf('/') + 1);
            foreach (char c in path)
            {
                if (c == '/') Depth++;
            }
        }

        /// <summary>Repository-relative, with '/': "src/Services/OrderService.cs".</summary>
        public string Path { get; }

        public string Name { get; }

        /// <summary>"src/Services"; empty at the root.</summary>
        public string Folder => Path.Length == Name.Length ? "" : Path.Substring(0, Path.Length - Name.Length - 1);

        public bool IsDirectory { get; }

        public DateTime Modified { get; }

        public int Depth { get; }
    }

    /// <summary>The @ being typed in the prompt: where it starts and ends, and the text after it so far.</summary>
    public sealed class MentionToken
    {
        public MentionToken(int start, int end, string query, bool quoted)
        {
            Start = start;
            End = end;
            Query = query;
            Quoted = quoted;
        }

        /// <summary>Where the @ is.</summary>
        public int Start { get; }

        /// <summary>Where the token ends (after any text right of the caret); completing replaces Start..End.</summary>
        public int End { get; }

        /// <summary>What is typed between the @ (and an opening quote) and the caret.</summary>
        public string Query { get; }

        public bool Quoted { get; }
    }

    /// <summary>Completes @ mentions in the prompt with the files of the repository (the agent attaches what they name).</summary>
    public static class FileMentions
    {
        /// <summary>Most files read from a repository.</summary>
        public const int MaxEntries = 200_000;

        /// <summary>How many files are read before the first ones are shown, and between one showing and the next: twice as many each time.</summary>
        const int FirstShown = 2_000;

        /// <summary>The files of the repository (respecting .gitignore) and the folders that hold them.</summary>
        /// <param name="soFar">Called with what was read up to then, in a large repository; from the thread that reads.</param>
        public static List<FileEntry> Scan(FileWalker walker, string root, Action<List<FileEntry>>? soFar = null, CancellationToken cancellationToken = default)
        {
            var entries = new List<FileEntry>();
            var folders = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            int show = FirstShown;
            foreach (var file in walker.Files(root).Take(MaxEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.Count == show)
                {
                    show *= 2;
                    soFar?.Invoke(entries.Concat(folders.Select(f => new FileEntry(f.Key, isDirectory: true, f.Value))).ToList());
                }

                var relative = PathUtil.Below(root, file.Path);
                var modified = file.ModifiedUtc;
                entries.Add(new FileEntry(relative, isDirectory: false, modified));
                for (int slash = relative.LastIndexOf('/'); slash > 0; slash = relative.LastIndexOf('/', slash - 1))
                {
                    var folder = relative.Substring(0, slash);
                    if (folders.TryGetValue(folder, out var newest) && newest >= modified) break;
                    folders[folder] = modified;
                }
            }

            entries.AddRange(folders.Select(f => new FileEntry(f.Key, isDirectory: true, f.Value)));
            return entries;
        }

        /// <summary>
        /// The @ token the caret is in or right after, or null. The @ starts the text or follows a space or an opening
        /// bracket (so "me@example.com" is not one); <c>@"a b/c.cs"</c> holds a path with spaces.
        /// </summary>
        public static MentionToken? TokenAt(string text, int caret)
        {
            caret = Math.Max(0, Math.Min(caret, text.Length));
            for (int i = caret - 1; i >= 0; i--)
            {
                char c = text[i];
                if (c == '@')
                {
                    if (i > 0 && !char.IsWhiteSpace(text[i - 1]) && "([{<,;".IndexOf(text[i - 1]) < 0) return null;
                    bool quoted = i + 1 < text.Length && text[i + 1] == '"';
                    int queryStart = i + 1 + (quoted ? 1 : 0);
                    if (caret < queryStart) return null;
                    var query = text.Substring(queryStart, caret - queryStart);
                    if (quoted && query.IndexOf('"') >= 0) return null; // the caret is past the closing quote
                    if (!quoted && query.Any(char.IsWhiteSpace)) return null;
                    return new MentionToken(i, TokenEnd(text, caret, quoted), query, quoted);
                }

                if (c == '\n' || c == '\r') return null;
                if (char.IsWhiteSpace(c) && !InsideQuotes(text, i, caret)) return null;
            }

            return null;
        }

        /// <summary>
        /// The prompt with the token replaced by the entry, and where the caret goes. A file gets a space after it (the
        /// mention is done); a folder ends in '/' so the list goes on with what is inside it.
        /// </summary>
        public static (string Text, int Caret) Complete(string text, MentionToken token, FileEntry entry)
        {
            bool quote = entry.Path.Any(char.IsWhiteSpace) || token.Quoted;
            string mention;
            if (entry.IsDirectory) mention = "@" + (quote ? "\"" : "") + entry.Path + "/";
            else mention = "@" + (quote ? "\"" + entry.Path + "\"" : entry.Path);

            var rest = text.Substring(Math.Min(text.Length, token.End));
            if (!entry.IsDirectory && (rest.Length == 0 || !char.IsWhiteSpace(rest[0]))) mention += " ";
            int caret = token.Start + mention.Length;
            if (!entry.IsDirectory && rest.Length > 0 && char.IsWhiteSpace(rest[0]) && rest[0] != '\n') caret++;
            return (text.Substring(0, token.Start) + mention + rest, caret);
        }

        /// <summary>What to type for a file or folder: <c>@src/A.cs</c>, or <c>@"My Docs/A.cs"</c> when the path has a space or a quote.</summary>
        public static string For(string path)
        {
            bool quote = path.Any(c => char.IsWhiteSpace(c) || c is '\'' or '`');
            return "@" + (quote ? "\"" + path + "\"" : path);
        }

        /// <summary>The prompt with the mentions put in at the caret, set apart from the text around them, and where the caret goes.</summary>
        public static (string Text, int Caret) Insert(string text, int caret, IEnumerable<string> mentions)
        {
            caret = Math.Max(0, Math.Min(caret, text.Length));
            var added = string.Join(" ", mentions);
            if (added.Length == 0) return (text, caret);
            var before = text.Substring(0, caret);
            var after = text.Substring(caret);
            if (before.Length > 0 && !char.IsWhiteSpace(before[before.Length - 1])) before += " ";
            if (after.Length == 0 || !char.IsWhiteSpace(after[0])) added += " ";
            return (before + added + after, before.Length + added.Length);
        }

        /// <summary>True when the query names exactly this file: nothing left to complete.</summary>
        public static bool IsComplete(FileEntry entry, string query) =>
            !entry.IsDirectory && entry.Path.Equals(query.Replace('\\', '/').Trim(), StringComparison.OrdinalIgnoreCase);

        static int TokenEnd(string text, int caret, bool quoted)
        {
            int end = caret;
            if (quoted)
            {
                while (end < text.Length && text[end] != '"' && text[end] != '\n') end++;
                return end < text.Length && text[end] == '"' ? end + 1 : end;
            }

            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            return end;
        }

        /// <summary>True when position <paramref name="index"/> is inside @"..." that is still open at the caret.</summary>
        static bool InsideQuotes(string text, int index, int caret)
        {
            int at = text.LastIndexOf("@\"", index, StringComparison.Ordinal);
            if (at < 0) return false;
            int close = text.IndexOf('"', at + 2);
            return close < 0 || close >= caret;
        }
    }
}
