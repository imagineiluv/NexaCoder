using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// .nexacoder/memory.md: facts the model saved with the remember tool, for later sessions in this repository. It stays on
    /// this PC (.nexacoder is not committed), apart from the team's AGENTS.md. Each note is a "- " line; the user may edit
    /// the file freely. Each request selects a bounded set of relevant facts from this local project.
    /// </summary>
    public sealed class ProjectMemory
    {
        public const string FileName = "memory.md";

        /// <summary>The on-disk character ceiling; prompt selection has its own smaller budget.</summary>
        public const int MaxChars = 64000;
        public const int PromptMaxChars = 4000;

        public const int MaxNoteChars = 300;

        readonly string _root;

        public ProjectMemory(string root)
        {
            _root = root;
            FilePath = Path.Combine(root, StateDirectory.Name, FileName);
        }

        public string FilePath { get; }

        /// <summary>The file's text, trimmed; "" when there is none or it cannot be read.</summary>
        public string Read()
        {
            try
            {
                return ReadContent()?.Text.Trim() ?? "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "";
            }
        }

        string LockPath => Path.Combine(Path.GetDirectoryName(FilePath)!, "memory.lock");

        bool SafePaths() => PathUtil.IsUnder(_root, FilePath) && PathUtil.IsUnder(_root, LockPath) &&
            PathUtil.IsUnder(_root, Path.Combine(Path.GetDirectoryName(FilePath)!, ".gitignore"));

        TextFileContent? ReadContent()
        {
            if (!PathUtil.IsUnder(_root, FilePath)) throw new IOException("Unsafe memory path.");
            if (!File.Exists(FilePath)) return null;
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 4L * MaxChars) throw new IOException("Memory file exceeds the local limit.");
            var bytes = new byte[(int)stream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int n = stream.Read(bytes, offset, bytes.Length - offset);
                if (n == 0) throw new IOException("Memory file changed while reading.");
                offset += n;
            }
            if (stream.ReadByte() != -1) throw new IOException("Memory file changed while reading.");
            var content = TextFile.Decode(bytes);
            if (content.Text.Length > MaxChars) throw new IOException("Memory file exceeds the local limit.");
            return content;
        }

        /// <summary>The notes for a request: all when they fit, else those that share words with it first, then the newest.</summary>
        public string Select(string? request, int maxChars = PromptMaxChars)
        {
            maxChars = Math.Max(0, Math.Min(maxChars, PromptMaxChars));
            var text = Read();
            if (text.Length <= maxChars) return text;
            var terms = Regex.Matches(request ?? "", @"[\p{L}\p{N}_]+").Cast<Match>()
                .Select(m => m.Value).Where(t => t.Length >= 2 && t.Length <= 128)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
            var ranked = TextFile.SplitLines(text).Select((line, index) => new { Line = line.Trim(), Index = index })
                .Where(n => IsNote(n.Line) && n.Line.Length <= MaxNoteChars + 2)
                .Select(n => new { n.Line, n.Index, Score = terms.Sum(t => Math.Min(Forms(t).FirstOrDefault(f => n.Line.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)?.Length ?? 0, 32)) })
                .OrderByDescending(n => n.Score).ThenByDescending(n => n.Index);
            var result = new System.Text.StringBuilder();
            foreach (var note in ranked)
            {
                if (result.Length + note.Line.Length + 1 > maxChars) continue;
                result.Append(note.Line).Append('\n');
            }
            return result.ToString().TrimEnd();
        }

        /// <summary>The word, then without the particle a Korean word may end with: "주문서비스에서는", "OrderService를".</summary>
        static IEnumerable<string> Forms(string word)
        {
            yield return word;
            for (int cut = 1; cut <= 3 && word.Length - cut >= 2 && word[word.Length - cut] is >= '\uAC00' and <= '\uD7A3'; cut++) yield return word.Substring(0, word.Length - cut);
        }

        /// <summary>
        /// Adds <paramref name="note"/> as a "- " line, or puts it in place of the one note that contains
        /// <paramref name="replaces"/>. Returns false with the reason, for the model, when it cannot.
        /// </summary>
        public bool Save(string note, string? replaces, out string message)
        {
            try
            {
                if (!SafePaths()) throw new IOException("Unsafe memory path.");
                StateDirectory.Ensure(_root);
                if (!SafePaths()) throw new IOException("Unsafe memory path.");
                using var gate = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return SaveLocked(note, replaces, out message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                message = "Memory could not be saved; check the local file or retry after another writer finishes.";
                return false;
            }
        }

        bool SaveLocked(string note, string? replaces, out string message)
        {
            var line = OneLine(note);
            if (line.StartsWith("- ", StringComparison.Ordinal)) line = line.Substring(2).Trim();
            if (line.Length == 0)
            {
                message = "note is empty: write the fact to remember.";
                return false;
            }

            if (line.Length > MaxNoteChars)
            {
                message = $"The note has {line.Length} characters; keep it under {MaxNoteChars}, one fact per note.";
                return false;
            }

            var existing = ReadContent();
            var lines = TextFile.SplitLines(existing?.Text ?? "").ToList();
            var entry = "- " + line;
            var old = OneLine(replaces ?? "");
            if (old.StartsWith("- ", StringComparison.Ordinal)) old = old.Substring(2).Trim();
            if (old.Length > 0)
            {
                var matches = Enumerable.Range(0, lines.Count)
                    .Where(i => IsNote(lines[i]) && lines[i].IndexOf(old, StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToList();
                if (matches.Count != 1)
                {
                    message = (matches.Count == 0 ? $"No saved note contains \"{old}\"." : $"{matches.Count} notes contain \"{old}\"; give more of the one to replace.") +
                              " Saved notes:\n" + string.Join("\n", lines.Where(IsNote));
                    return false;
                }

                lines[matches[0]] = entry;
            }
            else if (lines.Any(l => l.Trim().Equals(entry, StringComparison.OrdinalIgnoreCase)))
            {
                message = "Already saved.";
                return true;
            }
            else
            {
                while (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
                lines.Add(entry);
            }

            var text = string.Join("\n", lines) + "\n";
            if (text.Length > MaxChars)
            {
                message = $"Memory is full ({MaxChars} characters). Replace a note that is out of date or less useful: call remember with replaces set to part of its text.";
                return false;
            }

            var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!SafePaths() || !PathUtil.IsUnder(_root, temp)) throw new IOException("Unsafe memory path.");
                TextFile.Write(temp, text, existing?.Format ?? TextFileFormat.Utf8());
                if (!SafePaths() || !PathUtil.IsUnder(_root, temp)) throw new IOException("Unsafe memory path.");
                var current = ReadContent();
                if ((existing is null) != (current is null) || !string.Equals(existing?.SourceHash, current?.SourceHash, StringComparison.Ordinal))
                    throw new IOException("Memory changed while saving.");
                if (existing is null) File.Move(temp, FilePath);
                else File.Replace(temp, FilePath, null);
            }
            finally
            {
                try { if (PathUtil.IsUnder(_root, temp) && File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            message = $"Saved in {StateDirectory.Name}/{FileName}; later sessions in this repository will read it.";
            return true;
        }

        /// <summary>How many notes the file holds.</summary>
        public int CountNotes() => TextFile.SplitLines(Read()).Count(IsNote);

        /// <summary>For /status: the notes and the file, or why there are none.</summary>
        public string Describe(bool enabled) =>
            !enabled ? "off (agent.memory)" : CountNotes() is var n && n > 0 ? $"{n} note(s) in {FilePath} (/memory shows them)" : "nothing saved yet";

        /// <summary>Deletes the file; false when there was none.</summary>
        public bool Clear()
        {
            try
            {
                if (!SafePaths() || !File.Exists(FilePath)) return false;
                using var gate = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (!SafePaths() || !File.Exists(FilePath)) return false;
                File.Delete(FilePath);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        static bool IsNote(string line) => line.TrimStart().StartsWith("- ", StringComparison.Ordinal);

        static string OneLine(string text) =>
            string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();
    }
}
