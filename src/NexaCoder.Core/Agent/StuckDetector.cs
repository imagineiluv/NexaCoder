using System;
using System.Collections.Generic;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Watches the tool calls of one request for the ways a model gets stuck: the same call again and again, two calls in
    /// turn (A, B, A, B, ...), one tool failing time after time, and edits to one file that keep failing. Small models do
    /// all of these; a plain error message rarely gets them out, a concrete next step more often does (OpenHands, SWE-agent).
    /// </summary>
    internal sealed class StuckDetector
    {
        /// <summary>Errors in a row from one tool before the result says to change approach.</summary>
        public const int ToolFailureLimit = 3;

        /// <summary>Failed edits of one file before the result suggests reading it again or replacing the whole member.</summary>
        public const int EditFailureLimit = 2;

        static readonly HashSet<string> EditTools = new(StringComparer.OrdinalIgnoreCase) { "edit", "replace_symbol" };

        readonly List<string> _signatures = new();
        readonly Dictionary<string, int> _noProgress = new(NexaCoder.Core.Files.PathUtil.Comparer);

        // Distinct textual requests can all leave exactly the same executable code.
        public int NoProgress(string path, bool unchanged)
        {
            if (!unchanged) { _noProgress.Remove(path); return 0; }
            _noProgress.TryGetValue(path, out int count);
            return _noProgress[path] = count + 1;
        }
        readonly Dictionary<string, int> _editFailures = new(StringComparer.OrdinalIgnoreCase);
        string? _failingTool;
        int _toolFailures;

        /// <summary>The last advice was about one tool failing time after time, whatever it was asked to do.</summary>
        public bool ToolKeepsFailing { get; private set; }

        /// <summary>
        /// The last advice was about edits of one file that keep failing. A small model writes old_string from what it thinks the
        /// code says, also right after it was shown the lines; replace_symbol needs no old text.
        /// </summary>
        public bool EditKeepsFailing { get; private set; }

        /// <summary>How often an edit may bring a file back to what it was before: once is taking a change back.</summary>
        public const int ReturnLimit = 2;

        string? _checkTool, _lastError;

        /// <summary>Remembers what the last build, test or other check said was wrong: its output may be gone from the conversation when it is needed.</summary>
        public void AfterCheck(string tool, string output)
        {
            if (ToolGist.Of(tool, output) is { } error) (_checkTool, _lastError) = (tool, error);
            else if (tool == _checkTool) _lastError = null; // it passed
        }

        readonly Dictionary<string, HashSet<string>> _versions = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> _returns = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// After an edit: advice when the file is, not for the first time, again exactly what an earlier edit of this request made
        /// of it, or null. A small model changes a value to and fro between two wrong ones when the mistake is next to it.
        /// </summary>
        public string? AfterEdit(string path, string text)
        {
            if (!_versions.TryGetValue(path, out var versions)) _versions[path] = versions = new HashSet<string>(StringComparer.Ordinal);
            if (versions.Add(text)) return null;
            _returns.TryGetValue(path, out var returns);
            _returns[path] = ++returns;
            if (returns < ReturnLimit) return null;
            return $"{path} is again exactly what it was after an earlier edit: you are changing it to and fro between the same versions, and none of them was right. " +
                   "So what you keep changing is not all that is wrong. Read the last error again, word by word, look at the other values next to that place, " +
                   "and change everything the error is about in one edit." + (_lastError is null ? "" : $"\nThe last error, from {_checkTool}: {_lastError}");
        }

        /// <summary>How many times in a row, just before now, the same call was made.</summary>
        public int Repeats(string signature)
        {
            int n = 0;
            for (int i = _signatures.Count - 1; i >= 0 && _signatures[i] == signature; i--) n++;
            return n;
        }

        /// <summary>Whether this call would be the sixth of A, B, A, B, A, B: two calls taking turns with nothing new.</summary>
        public bool Alternates(string signature)
        {
            int n = _signatures.Count;
            if (n < 5) return false;
            string a = signature, b = _signatures[n - 1];
            if (a == b) return false;
            for (int i = 1; i <= 5; i++)
            {
                if (_signatures[n - i] != (i % 2 == 1 ? b : a)) return false;
            }

            return true;
        }

        public void Add(string signature) => _signatures.Add(signature);

        /// <summary>Whether this call was made before in this request; <paramref name="exceptLast"/> leaves out the newest one.</summary>
        public bool Seen(string signature, bool exceptLast) => _signatures.IndexOf(signature) is int at && at >= 0 && at < _signatures.Count - (exceptLast ? 1 : 0);

        /// <summary>
        /// Counts a tool's result, and returns advice to add to it when the model is going round in circles, or null.
        /// <paramref name="path"/> is the file an edit tool was given.
        /// </summary>
        public string? AfterResult(string tool, string? path, bool isError)
        {
            ToolKeepsFailing = false;
            EditKeepsFailing = false;
            if (!isError)
            {
                if (string.Equals(tool, _failingTool, StringComparison.OrdinalIgnoreCase)) _toolFailures = 0;
                if (path is not null && EditTools.Contains(tool)) _editFailures.Remove(path);
                return null;
            }

            if (string.Equals(tool, _failingTool, StringComparison.OrdinalIgnoreCase)) _toolFailures++;
            else
            {
                _failingTool = tool;
                _toolFailures = 1;
            }

            if (path is not null && EditTools.Contains(tool))
            {
                _editFailures.TryGetValue(path, out var edits);
                _editFailures[path] = ++edits;
                EditKeepsFailing = edits == EditFailureLimit;
                if (edits > EditFailureLimit && edits % EditFailureLimit == 0)
                {
                    return $"Editing {path} failed {edits} times. Do not send the same edit again. Check that {path} is the file with the code you want to change, " +
                           "and whether that code has to change at all. To change a C# method or property, send its complete new code with replace_symbol.";
                }

                if (edits == EditFailureLimit)
                {
                    return $"Editing {path} failed {edits} times. Read the part you want to change again (read with offset and limit) " +
                           "and copy old_string from that output exactly. In a C# file, replace the whole method or property with replace_symbol instead; " +
                           "write the whole file only if it is small.";
                }
            }

            if (_toolFailures == ToolFailureLimit)
            {
                ToolKeepsFailing = true;
                return $"{tool} failed {_toolFailures} times in a row. Stop and think about why before calling it again: " +
                       "check the arguments against the tool's parameters, look at the files involved, or take another approach.";
            }

            return null;
        }
    }
}
