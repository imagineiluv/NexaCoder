using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace NexaCoder.Core.Files
{
    /// <summary>How a text file is stored on disk, so it can be written back unchanged apart from the edit.</summary>
    public sealed class TextFileFormat
    {
        public Encoding Encoding { get; init; } = new UTF8Encoding(false);
        public bool Bom { get; init; }
        public string NewLine { get; init; } = "\n";

        public static TextFileFormat Utf8(string newLine = "\n") => new() { Encoding = new UTF8Encoding(false), NewLine = newLine };
    }

    /// <summary>File text with line endings normalized to "\n", plus the original format.</summary>
    public sealed record TextFileContent(string Text, TextFileFormat Format)
    {
        public string? SourceHash { get; init; }
    }

    public static class TextFile
    {

        /// <summary>Used for files that are not valid UTF-8 (Korean Windows: 949).</summary>
        public static int FallbackCodePage { get; set; } = DefaultFallbackCodePage();

        public static TextFileContent Read(string path) => Decode(File.ReadAllBytes(path));

        public static bool LooksBinary(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF))) return false;
            var head = bytes.Slice(0, Math.Min(bytes.Length, 8000));
            return head.IndexOf((byte)0) >= 0;
        }

        public static TextFileContent Decode(byte[] bytes)
        {
            Encoding encoding;
            bool bom = false;
            int skip = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                encoding = new UTF8Encoding(true);
                bom = true;
                skip = 3;
            }
            else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                encoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
                bom = true;
                skip = 2;
            }
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                encoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
                bom = true;
                skip = 2;
            }
            else if (IsValidUtf8(bytes))
            {
                encoding = new UTF8Encoding(false);
            }
            else
            {
                encoding = GetLegacyEncoding(FallbackCodePage);
            }

            var text = encoding.GetString(bytes, skip, bytes.Length - skip);
            return new TextFileContent(NormalizeNewLines(text), new TextFileFormat
            {
                Encoding = encoding,
                Bom = bom,
                NewLine = DetectNewLine(text),
            }) { SourceHash = BackupStore.HashBytes(bytes) };
        }

        /// <summary>Writes "\n"-normalized text using the file's original encoding, BOM and line endings.</summary>
        public static void Write(string path, string normalizedText, TextFileFormat format)
        {
            var bytes = Encoded(normalizedText, format);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            stream.Write(bytes, 0, bytes.Length);
        }

        internal static byte[] Encoded(string normalizedText, TextFileFormat format)
        {
            var text = format.NewLine == "\n" ? normalizedText : normalizedText.Replace("\n", format.NewLine);
            var encoding = format.Encoding;
            if (encoding is not UTF8Encoding and not UnicodeEncoding)
            {
                // Refuse to silently replace characters the legacy code page cannot hold.
                encoding = Encoding.GetEncoding(encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
            }

            byte[] body;
            try
            {
                body = encoding.GetBytes(text);
            }
            catch (EncoderFallbackException ex)
            {
                throw new InvalidOperationException(
                    $"The file is encoded as {format.Encoding.WebName} and cannot store the character '{ex.CharUnknown}'. Use characters that exist in that encoding.", ex);
            }

            var preamble = format.Bom ? format.Encoding.GetPreamble() : Array.Empty<byte>();
            return preamble.Concat(body).ToArray();
        }

        /// <summary>
        /// Existing file: lock, verify the actual bytes, save those bytes, then write via the same handle.
        /// New file: CreateNew instead of overwriting a name another editor has just created.
        /// This is not a hostile-process filesystem sandbox; filesystem path checks remain best-effort.
        /// </summary>
        public static bool WriteIfUnchanged(string path, string normalizedText, TextFileFormat format, string? expectedHash,
            BackupStore backups, FileTracker tracker)
        {
            if (!PathUtil.IsSafePath(path) || expectedHash == BackupStore.Unreadable) return false;
            return WriteBytesIfUnchanged(path, Encoded(normalizedText, format), expectedHash, backups, tracker);
        }

        /// <summary>Creates an exact-byte copy without overwriting another editor's destination; journals the same bytes for undo and verification.</summary>
        public static bool CreateCopyIfAbsent(string path, byte[] bytes, BackupStore backups, FileTracker tracker) =>
            WriteBytesIfUnchanged(path, bytes, null, backups, tracker);

        static bool WriteBytesIfUnchanged(string path, byte[] bytes, string? expectedHash, BackupStore backups, FileTracker tracker)
        {
            if (!PathUtil.IsSafePath(path) || expectedHash == BackupStore.Unreadable) return false;
            if (expectedHash is null)
            {
                if (File.Exists(path) || Directory.Exists(path)) return false;
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                if (!PathUtil.IsSafePath(path)) return false;
                FileStream created;
                try { created = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { return false; }
                using (created)
                {
                    backups.SaveObserved(path, null);
                    created.Write(bytes, 0, bytes.Length);
                }
            }
            else
            {
                FileStream opened;
                try { opened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                using (opened)
                {
                    using var original = new MemoryStream();
                    opened.CopyTo(original);
                    var observed = original.ToArray();
                    if (!PathUtil.IsSafePath(path) || !string.Equals(BackupStore.HashBytes(observed), expectedHash, StringComparison.Ordinal)) return false;
                    backups.SaveObserved(path, observed);
                    opened.Position = 0;
                    opened.Write(bytes, 0, bytes.Length);
                    opened.SetLength(bytes.Length);
                }
            }
            var writtenHash = BackupStore.HashBytes(bytes);
            backups.Written(path, writtenHash);
            tracker.RecordHash(path, writtenHash);
            return true;
        }

        public static string NormalizeNewLines(string text) => text.Replace("\r\n", "\n");

        public static string DetectNewLine(string text, string fallback = "\n")
        {
            int crlf = 0, lf = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') continue;
                if (i > 0 && text[i - 1] == '\r') crlf++;
                else lf++;
            }

            if (crlf == 0 && lf == 0) return fallback;
            return crlf > lf ? "\r\n" : "\n";
        }

        /// <summary>Line ending to use for a new file: that of a sibling file with the same extension, else "\n".</summary>
        public static string NewLineForNewFile(string path)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (directory is null || !Directory.Exists(directory)) return "\n";
                var sibling = Directory.EnumerateFiles(directory, "*" + Path.GetExtension(path)).FirstOrDefault();
                if (sibling is null) return "\n";
                using var stream = File.OpenRead(sibling);
                var buffer = new byte[4096];
                int read = stream.Read(buffer, 0, buffer.Length);
                return DetectNewLine(Encoding.UTF8.GetString(buffer, 0, read));
            }
            catch (IOException)
            {
                return "\n";
            }
        }

        public static IReadOnlyList<string> SplitLines(string normalizedText)
        {
            if (normalizedText.Length == 0) return Array.Empty<string>();
            var lines = normalizedText.Split('\n');
            return normalizedText.EndsWith('\n') ? lines.SubArray(0, lines.Length - 1) : lines;
        }

        static bool IsValidUtf8(byte[] bytes)
        {
            try
            {
                new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(bytes);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        static Encoding GetLegacyEncoding(int codePage)
        {
            try
            {
                return Encoding.GetEncoding(codePage);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Encoding.GetEncoding(28591); // Latin-1: every byte maps to a character
            }
        }

        static int DefaultFallbackCodePage()
        {
            int cp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            return cp is <= 0 or 65001 ? 949 : cp;
        }
    }
}
