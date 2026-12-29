using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace NexaCoder.Core.Agent
{
    /// <summary>What @ in a request may name: a path, optionally with a line range ("src/A.cs:10-40").</summary>
    public sealed record MentionTarget(string Path, int? FirstLine = null, int? LastLine = null);

    /// <summary>A file or folder sent with a request because the user named it with @.</summary>
    /// <param name="Mention">What followed the @, as typed.</param>
    /// <param name="Path">The repository path that was read, or the mention when nothing was found.</param>
    /// <param name="Summary">What was sent, e.g. "120 lines" or "lines 1-300 of 1,204"; null when nothing was.</param>
    /// <param name="Error">Why nothing was sent, e.g. "not found"; null when it was.</param>
    public sealed record AttachedFile(string Mention, string Path, string? Summary, string? Error);

    /// <summary>One @ token in a request (e.g. "@src/OrderService.cs").</summary>
    public sealed class Mention
    {
        static readonly Regex Range = new(@"^(?<path>.+?):(?<first>\d{1,7})(?:-(?<last>\d{1,7}))?$", RegexOptions.CultureInvariant);

        public Mention(int index, int length, string text, bool quoted)
        {
            Index = index;
            Length = length;
            Text = text;
            Quoted = quoted;
        }

        /// <summary>Where the @ is.</summary>
        public int Index { get; }

        /// <summary>The length of the whole token: the @, the text and any quotes.</summary>
        public int Length { get; }

        /// <summary>What follows the @, without quotes; it may end in punctuation or a Korean particle ("A.cs를").</summary>
        public string Text { get; }

        public bool Quoted { get; }

        /// <summary>The mention without what ends the sentence: "src/A.cs" for "@src/A.cs,", "A.cs" for "@A.cs를".</summary>
        public string Bare => Candidates().Last().Path;

        /// <summary>
        /// True when the user evidently meant a file: the text has a folder or an extension. Only then is a mention that
        /// names nothing reported; "@Override" or "@param" are just words.
        /// </summary>
        public bool LooksLikePath
        {
            get
            {
                var last = Bare;
                return last.IndexOf('/') >= 0 || last.IndexOf('\\') >= 0 || Mentions.HasExtension(last);
            }
        }

        /// <summary>
        /// What the mention may mean, the text as typed first. Then without what usually follows a path in a sentence:
        /// a Korean (or other non-Latin) particle, closing punctuation ("@A.cs," "(@A.cs)"), and with a line range
        /// ("A.cs:10-40", "A.cs:10") read as one.
        /// </summary>
        public IReadOnlyList<MentionTarget> Candidates()
        {
            var result = new List<MentionTarget>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Add(string path)
            {
                if (path.Length == 0 || !seen.Add(path)) return;
                result.Add(new MentionTarget(path));
                var range = Range.Match(path);
                if (!range.Success) return;
                int first = int.Parse(range.Groups["first"].Value, CultureInfo.InvariantCulture);
                int? last = range.Groups["last"].Success ? int.Parse(range.Groups["last"].Value, CultureInfo.InvariantCulture) : null;
                if (first >= 1) result.Add(new MentionTarget(range.Groups["path"].Value, first, last is int l && l >= first ? l : null));
            }

            var current = Text;
            while (current.Length > 0)
            {
                Add(current);
                var next = Mentions.TrimSentenceEnd(current);
                if (next == current) break;
                current = next;
            }

            if (result.Count == 0) result.Add(new MentionTarget(Text));
            return result;
        }
    }

    /// <summary>Finds the @ mentions in a request; the agent attaches the files they name (see CodingAgent).</summary>
    public static class Mentions
    {
        /// <summary>Most mentions read from one request.</summary>
        public const int MaxPerRequest = 10;

        /// <summary>Starts the message that carries the attached files, so the model knows where they came from.</summary>
        public const string MessageHeader =
            "[attached] The user attached these with @ to the request that follows. They are shown as the read tool shows them: " +
            "no need to read them again.";

        // @ at the start or after a space or an opening bracket (not in "me@example.com"), then a quoted path or a run of
        // path characters.
        static readonly Regex Token = new(
            "(?<=^|[\\s(\\[{<,;])@(?:\"(?<quoted>[^\"\\r\\n]+)\"|(?<plain>[^\\s\"'`<>|*?]+))",
            RegexOptions.CultureInvariant);

        static readonly Regex Extension = new(@"\.[A-Za-z][A-Za-z0-9_]{0,9}$", RegexOptions.CultureInvariant);

        static readonly Regex ReadHeader = new(@"\((?<unit>line|row)s (?<first>\d+)-(?<last>\d+) of (?<total>\d+)\)", RegexOptions.CultureInvariant);

        static readonly Regex AttachedPath = new("<(?:file|picture) path=\"(?<path>[^\"]+)\">\\n(?<header>[^\\n]*)", RegexOptions.CultureInvariant);

        static readonly Regex PictureHeader = new(@"^Picture \d+ of this message: (?<size>.+)$", RegexOptions.CultureInvariant);

        static readonly Regex DatabaseHeader = new(@" \(SQLite database: (?<what>[^)]+)\)$", RegexOptions.CultureInvariant);

        static readonly Regex DescribedHeader = new(@"^Described by (?<model>.+) for you, as you cannot see it \((?<size>[^)]+)\):$", RegexOptions.CultureInvariant);

        /// <summary>The first line about a picture that another model put into words; the description follows.</summary>
        internal static string DescribedLine(string model, string size) => $"Described by {model} for you, as you cannot see it ({size}):";

        /// <summary>The first line about a picture that is sent with the message, e.g. "Picture 1 of this message: 1280x720".</summary>
        internal static string PictureLine(int number, string size) => $"Picture {number} of this message: {size}";

        /// <summary>The mentions in <paramref name="text"/>, in order; none inside code (```fences``` or `backticks`).</summary>
        public static IReadOnlyList<Mention> Find(string? text)
        {
            if (string.IsNullOrEmpty(text) || text!.IndexOf('@') < 0) return Array.Empty<Mention>();
            var code = CodeRanges(text);
            var result = new List<Mention>();
            foreach (Match match in Token.Matches(text))
            {
                if (code.Any(r => match.Index >= r.Start && match.Index < r.End)) continue;
                var quoted = match.Groups["quoted"];
                var value = quoted.Success ? quoted.Value.Trim() : match.Groups["plain"].Value;
                if (value.Length == 0) continue;
                result.Add(new Mention(match.Index, match.Length, value, quoted.Success));
            }

            return result;
        }

        // A Windows path without @, as Explorer's "Copy as path" and people write it; not in "file:///C:/" or "http://".
        static readonly Regex PathStart = new(@"(?<![\w/\\@])(?<!@"")(?<quote>""?)(?<path>[A-Za-z]:[\\/])", RegexOptions.CultureInvariant);


        static readonly Regex AsksToRead = new(
            @"읽|열어|보고|봐|보여|확인|분석|요약|체크|검토|참고|비교|정리|번역|설명|찾아|" +
            @"\b(?:read|open|look|see|show|inspect|summari[sz]e|review|list|check|analy[sz]e|compare|explain|translate|find|use)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        const int MaxPathChars = 400;

        /// <summary>
        /// The mentions in a request, and the files and folders whose full path was pasted without @ ("C:\Work\orders.xlsx 요약해 줘"). A path
        /// counts when it exists and the request begins with it or asks to read something; one in code or in a stack trace does not.
        /// </summary>
        public static IReadOnlyList<Mention> ForRequest(string? input)
        {
            var mentions = Find(input);
            if (string.IsNullOrEmpty(input) || !Compat.IsWindows) return mentions;
            var starts = PathStart.Matches(input).Cast<Match>().ToList();
            if (starts.Count == 0 || (input!.Substring(0, starts[0].Index).Trim().Length > 0 && !AsksToRead.IsMatch(input))) return mentions;

            var code = CodeRanges(input);
            var result = mentions.ToList();
            int done = 0;
            foreach (var start in starts)
            {
                if (start.Index < done || code.Any(r => start.Index >= r.Start && start.Index < r.End)) continue;
                int from = start.Groups["path"].Index, end = from + 3;
                while (end < input.Length && end - from < MaxPathChars && "\r\n\t:\"<>|?*".IndexOf(input[end]) < 0) end++;
                bool quoted = start.Groups["quote"].Length > 0 && end < input.Length && input[end] == '"';
                var text = input.Substring(from, end - from);

                // The next path in the same line: "C:\a.txt와 D:\b.txt 비교해 줘".
                if (end + 1 < input.Length && input[end] == ':' && input[end + 1] is '\\' or '/') text = text.Substring(0, text.Length - 1);

                if (Existing(text, quoted) is not { } path) continue;
                done = from + path.Length;
                var after = input.Substring(done, Math.Min(20, input.Length - done));
                if (TraceLine.IsMatch(after)) continue;
                if (LineRange.Match(after) is { Success: true } lines) path += lines.Value;
                if (result.Any(m => m.Text == path)) continue;
                result.Add(new Mention(start.Index, done - start.Index, path, true));
            }

            return result.OrderBy(m => m.Index).ToList();
        }

        static readonly Regex TraceLine = new(@"^:(?:line|줄)\b", RegexOptions.CultureInvariant);
        static readonly Regex LineRange = new(@"^:\d{1,7}(?:-\d{1,7})?(?![\d,:])", RegexOptions.CultureInvariant);

        /// <summary>The file or folder a text begins with; what follows it in the sentence is left out. null when there is none.</summary>
        static string? Existing(string text, bool quoted)
        {
            if (!System.IO.Directory.Exists(text.Substring(0, 3))) return null; // a drive that is not there: each of the checks below would wait for it
            for (var path = text.TrimEnd(); path.Length > 3;)
            {
                bool isFolder = System.IO.Directory.Exists(path);
                if (isFolder || System.IO.File.Exists(path))
                {
                    // Of a file that is not there the folder is left: not what was named, and the model can say so.
                    var rest = text.Substring(path.Length);
                    if (isFolder && rest.Length > 0 && (rest.IndexOfAny(new[] { '\\', '/' }) >= 0 || (path.EndsWith("\\", StringComparison.Ordinal) && !char.IsWhiteSpace(rest[0])))) return null;
                    return path.EndsWith(".", StringComparison.Ordinal) && !path.EndsWith("..", StringComparison.Ordinal) ? path.Substring(0, path.Length - 1) : path;
                }

                if (quoted) return null;
                var shorter = TrimSentenceEnd(path);
                if (shorter == path)
                {
                    int space = path.LastIndexOf(' ');
                    if (space < 0) return null;
                    shorter = path.Substring(0, space);
                }

                path = shorter.TrimEnd();
            }

            return null;
        }

        /// <summary>True for "A.cs" or "nexacoder.json"; false for "Override" or "1.5".</summary>
        public static bool HasExtension(string path) => Extension.IsMatch(path);

        /// <summary>
        /// A short description of what the read tool returned: "120 lines", "lines 1-300 of 1,204", "folder" or "empty".
        /// </summary>
        public static string Describe(string readOutput)
        {
            var header = readOutput.Split('\n')[0].TrimEnd();
            var match = ReadHeader.Match(header);
            if (match.Success)
            {
                int first = int.Parse(match.Groups["first"].Value, CultureInfo.InvariantCulture);
                int last = int.Parse(match.Groups["last"].Value, CultureInfo.InvariantCulture);
                int total = int.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
                var unit = match.Groups["unit"].Value;
                string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
                return first == 1 && last == total
                    ? (total == 1 ? "1 " + unit : N(total) + " " + unit + "s")
                    : $"{unit}s {N(first)}-{N(last)} of {N(total)}";
            }

            if (PictureHeader.Match(header) is { Success: true } picture) return picture.Groups["size"].Value;
            if (DatabaseHeader.Match(header) is { Success: true } database) return database.Groups["what"].Value;
            if (DescribedHeader.Match(header) is { Success: true } described) return described.Groups["size"].Value + ", described by " + described.Groups["model"].Value;
            if (header.EndsWith("/", StringComparison.Ordinal)) return "folder";
            return header.EndsWith(" is empty.", StringComparison.Ordinal) ? "empty" : "attached";
        }

        /// <summary>The files a message of attachments carries (for showing a saved conversation).</summary>
        public static IReadOnlyList<AttachedFile> ReadMessage(string? content)
        {
            if (string.IsNullOrEmpty(content)) return Array.Empty<AttachedFile>();
            return AttachedPath.Matches(content).Cast<Match>()
                .Select(m => new AttachedFile(m.Groups["path"].Value, m.Groups["path"].Value, Describe(m.Groups["header"].Value), null))
                .ToList();
        }

        /// <summary>The marker that replaces attached files when old context is pruned.</summary>
        public static string PrunedMarker(string? content)
        {
            var paths = ReadMessage(content).Select(f => f.Path).ToList();
            return "[files the user attached were removed to save context" + (paths.Count > 0 ? ": " + string.Join(", ", paths) : "") +
                   "; read them again if you need them]";
        }

        /// <summary>Removes what ends a sentence after a path: a run of non-Latin letters (a Korean particle) or punctuation.</summary>
        internal static string TrimSentenceEnd(string text)
        {
            int end = text.Length;
            if (end > 0 && IsParticle(text[end - 1]))
            {
                while (end > 0 && IsParticle(text[end - 1])) end--;
                return text.Substring(0, end);
            }

            while (end > 0 && ".,;:!?)]}>'\"".IndexOf(text[end - 1]) >= 0) end--;
            return text.Substring(0, end);
        }

        // Hangul, kana, CJK and other scripts after U+1100: a particle glued to the path ("A.cs를", "A.csの").
        static bool IsParticle(char c) => c >= 'ᄀ' && !char.IsWhiteSpace(c) && !char.IsPunctuation(c);

        /// <summary>The parts of a request that are code: fenced blocks and `inline` spans.</summary>
        static List<(int Start, int End)> CodeRanges(string text)
        {
            var ranges = new List<(int, int)>();
            int position = 0;
            int fenceStart = -1;
            string? fence = null;
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.TrimStart();
                int lineEnd = position + rawLine.Length;
                if (fence is null && (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal)))
                {
                    fence = line.Substring(0, 3);
                    fenceStart = position;
                }
                else if (fence is not null && line.StartsWith(fence, StringComparison.Ordinal))
                {
                    ranges.Add((fenceStart, lineEnd + 1));
                    fence = null;
                }
                else if (fence is null)
                {
                    int open = -1;
                    for (int i = 0; i < rawLine.Length; i++)
                    {
                        if (rawLine[i] != '`') continue;
                        if (open < 0)
                        {
                            open = i;
                        }
                        else
                        {
                            ranges.Add((position + open, position + i + 1));
                            open = -1;
                        }
                    }
                }

                position = lineEnd + 1;
            }

            if (fence is not null) ranges.Add((fenceStart, text.Length));
            return ranges;
        }
    }
}
