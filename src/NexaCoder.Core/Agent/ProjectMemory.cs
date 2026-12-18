using System;
using System.IO;
using System.Linq;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// .nexacoder/memory.md: facts the model saved with the remember tool, for later sessions in this repository. It stays on
    /// this PC (.nexacoder is not committed), apart from the team's AGENTS.md. Each note is a "- " line; the user may edit
    /// the file freely. A session reads it once when it starts: the model already has what it saves later in its conversation.
    /// </summary>
    public sealed class ProjectMemory
    {
        public const string FileName = "memory.md";

        /// <summary>The most the file may hold, so it stays a small part of every prompt.</summary>
        public const int MaxChars = 4000;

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
                return File.Exists(FilePath) ? TextFile.Read(FilePath).Text.Trim() : "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "";
            }
        }

        /// <summary>
        /// Adds <paramref name="note"/> as a "- " line, or puts it in place of the one note that contains
        /// <paramref name="replaces"/>. Returns false with the reason, for the model, when it cannot.
        /// </summary>
        public bool Save(string note, string? replaces, out string message)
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

            var existing = File.Exists(FilePath) ? TextFile.Read(FilePath) : null;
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

            StateDirectory.Ensure(_root);
            TextFile.Write(FilePath, text, existing?.Format ?? TextFileFormat.Utf8());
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
            if (!File.Exists(FilePath)) return false;
            File.Delete(FilePath);
            return true;
        }

        static bool IsNote(string line) => line.TrimStart().StartsWith("- ", StringComparison.Ordinal);

        static string OneLine(string text) =>
            string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();
    }
}
