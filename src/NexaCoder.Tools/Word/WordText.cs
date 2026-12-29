using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.Word
{
    /// <summary>Shows a Word document as the read tool shows a text file. Word opens it; a .docx is also read where there is no Word.</summary>
    internal static class WordText
    {
        const long MaxFileBytes = 100_000_000;
        const int MaxHeadings = 60;
        const int Kept = 4;

        /// <summary>The first start of Word on a PC can take a while.</summary>
        static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(90);

        static readonly string[] Zipped = { ".docx", ".docm", ".dotx", ".dotm" };
        static readonly string[] Other = { ".doc", ".dot", ".odt" };

        /// <summary>The documents read last: the next page of one does not start Word again.</summary>
        static readonly List<(string Key, WordDocument Document, int Pages, string? Note)> Cache = new();

        public static bool IsDocument(string path) => Has(Zipped, path) || Has(Other, path);

        static bool Has(string[] extensions, string path) => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        /// <summary>Text in a file of this name would only damage it.</summary>
        public static string CannotWrite(string display) => $"{display} is a Word document, which the file tools cannot write. Write a .md or .txt file, or code that makes or changes the document.";

        public static ToolResult Read(string full, string display, int? offset, int? limit, ToolLimits limits, int maxChars, CancellationToken cancellationToken)
        {
            var info = new FileInfo(full);
            if (info.Length == 0) return ToolResult.Ok($"{display} is empty.");
            if (info.Length > MaxFileBytes) return ToolResult.Error($"{display} is too large ({info.Length >> 20:N0} MB). Ask the user to save the part you need as a document of its own.");
            try
            {
                var (document, pages, note) = Open(full, $"{full.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}", cancellationToken);
                return Show(document, pages, note, display, offset, limit, limits, maxChars);
            }
            catch (WordException ex)
            {
                return ToolResult.Error($"Word cannot open {display}: {ex.Message.TrimEnd('.')}. If it has a password or is damaged, ask the user to save it as a new .docx.");
            }
            catch (Exception ex) when (ex is InvalidDataException or XmlException)
            {
                return ToolResult.Error($"{display} cannot be read as a Word document: {ex.Message}");
            }
        }

        static (WordDocument Document, int Pages, string? Note) Open(string full, string key, CancellationToken cancellationToken)
        {
            lock (Cache)
            {
                int at = Cache.FindIndex(c => c.Key == key);
                if (at >= 0) return (Cache[at].Document, Cache[at].Pages, Cache[at].Note);
            }

            var (document, pages, note) = WordAutomation.IsInstalled ? WithWord(full, cancellationToken) : (Direct(full), 0, null);
            lock (Cache)
            {
                Cache.Add((key, document, pages, note));
                if (Cache.Count > Kept) Cache.RemoveAt(0);
            }

            return (document, pages, note);
        }

        static (WordDocument Document, int Pages, string? Note) WithWord(string full, CancellationToken cancellationToken)
        {
            try
            {
                var read = WordAutomation.Read(full, TimeLimit, cancellationToken);
                return read.Xml is not null ? (WordDocument.FromFlat(read.Xml), read.Pages, null)
                    : (WordDocument.FromText(read.Text ?? ""), read.Pages, "Word gave out the text only: comments and tracked changes are not shown.");
            }
            catch (WordException ex) when (Has(Zipped, full))
            {
                try
                {
                    return (Direct(full), 0, $"Word could not open it ({ex.Message.TrimEnd('.')}), so it was read without Word.");
                }
                catch (InvalidDataException)
                {
                    throw ex;
                }
            }
        }

        /// <summary>Reads the file itself.</summary>
        internal static WordDocument Direct(string full)
        {
            if (!Has(Zipped, full)) throw new InvalidDataException("This format needs Word, which is not installed here. Ask the user to save it as .docx.");

            // It may be open in Word, which keeps the file for writing.
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.ReadByte() != 'P') throw new InvalidDataException("It has a password, is protected or is no .docx file. Ask the user to save it as a new .docx.");
            stream.Position = 0;
            return WordDocument.FromZip(stream);
        }

        internal static ToolResult Show(WordDocument document, int pages, string? note, string display, int? offset, int? limit, ToolLimits limits, int maxChars)
        {
            var lines = document.Lines;
            if (lines.Count == 0) return ToolResult.Ok($"{display} is a Word document without text{(document.Pictures > 0 ? $" ({document.Pictures} pictures)" : "")}.");
            int start = Math.Max(1, offset ?? 1);
            if (start > lines.Count) return ToolResult.Error($"offset {start} is past the end of {display} ({lines.Count} lines).");
            int count = Math.Max(1, limits.ReadMaxLines);
            if (limit is int l && l > 0) count = Math.Min(count, l);

            var body = new StringBuilder();
            int end = start - 1;
            for (int i = start; i <= lines.Count && i < start + count; i++)
            {
                var line = $"{i,5}| {lines[i - 1]}\n";
                if (body.Length + line.Length > maxChars && i > start) break;
                body.Append(line);
                end = i;
            }

            var sb = new StringBuilder($"{display} (lines {start}-{end} of {lines.Count}) Word document");
            var facts = new List<string>();
            void Fact(int n, string what)
            {
                if (n > 0) facts.Add($"{n:N0} {what}{(n == 1 ? "" : "s")}");
            }

            Fact(pages, "page");
            Fact(document.Tables, "table");
            Fact(document.Pictures, "picture");
            Fact(document.Comments, "comment");
            Fact(document.Changes, "tracked change");
            if (facts.Count > 0) sb.Append(": ").Append(string.Join(", ", facts));
            if (document.Authors.Count > 0) sb.Append(" by ").Append(string.Join(", ", document.Authors.Take(10)));
            sb.Append('\n');
            if (note is not null) sb.Append(note).Append('\n');
            if (document.Changes > 0) sb.Append("Tracked changes: [+added+], [-removed-].\n");
            if (document.HasMergedCells) sb.Append("Merged cells: \"^\" belongs to the cell above, \"<\" to the one before.\n");
            sb.Append(body);
            if (end < lines.Count)
            {
                sb.Append($"... {lines.Count - end} more lines. Continue with offset={end + 1}.\n");
                if (start == 1 && document.Headings.Count(h => h.Line > end) is int later and > 0)
                {
                    sb.Append("Headings below: ").Append(string.Join("; ", document.Headings.Where(h => h.Line > end).Take(MaxHeadings).Select(h => $"{h.Line} {h.Text}")));
                    sb.Append(later > MaxHeadings ? "; ..." : "").Append('\n');
                }
            }

            return ToolResult.Ok(sb.ToString().TrimEnd());
        }
    }
}
