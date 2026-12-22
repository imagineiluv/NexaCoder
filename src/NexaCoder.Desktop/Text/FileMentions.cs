using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            int slash = path.LastIndexOf('/');
            Name = slash < 0 ? path : path.Substring(slash + 1);
            Folder = slash < 0 ? "" : path.Substring(0, slash);
            Depth = path.Count(c => c == '/');
        }

        /// <summary>Repository-relative, with '/': "src/Services/OrderService.cs".</summary>
        public string Path { get; }

        public string Name { get; }

        /// <summary>"src/Services"; empty at the root.</summary>
        public string Folder { get; }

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
        /// <summary>Most entries read from a repository.</summary>
        public const int MaxEntries = 30_000;

        /// <summary>The files of the repository (respecting .gitignore) and the folders that hold them.</summary>
        public static List<FileEntry> Scan(FileWalker walker, string root)
        {
            var entries = new List<FileEntry>();
            var folders = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in walker.EnumerateFiles(root).Take(MaxEntries))
            {
                var relative = PathUtil.Relative(root, file);
                DateTime modified;
                try
                {
                    modified = File.GetLastWriteTimeUtc(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    modified = DateTime.MinValue;
                }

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
        /// The entries that match what is typed after @, best first: the file name, then the start of the path, then
        /// anywhere in the path, then the letters in order ("osvc" finds OrderService.cs). With nothing typed yet: the
        /// files changed most recently.
        /// </summary>
        public static IReadOnlyList<FileEntry> Rank(IReadOnlyList<FileEntry> entries, string query, int max = 8)
        {
            var q = query.Replace('\\', '/').Trim();
            if (q.StartsWith("./", StringComparison.Ordinal)) q = q.Substring(2);
            if (q.Length == 0)
            {
                return entries.Where(e => !e.IsDirectory).OrderByDescending(e => e.Modified).ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Take(max).ToList();
            }

            bool path = q.IndexOf('/') >= 0;
            var scored = new List<(FileEntry Entry, int Score)>();
            foreach (var entry in entries)
            {
                int score = path ? PathScore(entry, q) : NameScore(entry, q);
                if (score >= 0) scored.Add((entry, score));
            }

            // A name: the closest name first (Order.cs before OrderServiceTests.cs). A path ("src/"): what is directly
            // in that folder first, folders included, so one can go down folder by folder.
            var ordered = path
                ? scored.OrderBy(s => s.Score).ThenBy(s => s.Entry.Depth).ThenBy(s => s.Entry.IsDirectory)
                : scored.OrderBy(s => s.Score).ThenBy(s => s.Entry.IsDirectory).ThenBy(s => s.Entry.Name.Length).ThenBy(s => s.Entry.Depth);
            return ordered
                .ThenBy(s => s.Entry.Path, StringComparer.OrdinalIgnoreCase)
                .Take(max)
                .Select(s => s.Entry)
                .ToList();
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

        static int NameScore(FileEntry entry, string q)
        {
            var name = entry.Name;
            if (name.Equals(q, StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return 2;
            if (entry.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return 3;
            if (InOrder(name, q)) return 4;
            return InOrder(entry.Path, q) ? 5 : -1;
        }

        static int PathScore(FileEntry entry, string q)
        {
            var path = entry.Path;
            if (path.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 1;
            if (path.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return 3;
            return InOrder(path, q) ? 5 : -1;
        }

        /// <summary>True when the letters of <paramref name="query"/> appear in <paramref name="text"/> in order.</summary>
        static bool InOrder(string text, string query)
        {
            int j = 0;
            for (int i = 0; i < text.Length && j < query.Length; i++)
            {
                if (char.ToLowerInvariant(text[i]) == char.ToLowerInvariant(query[j])) j++;
            }

            return j == query.Length;
        }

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
