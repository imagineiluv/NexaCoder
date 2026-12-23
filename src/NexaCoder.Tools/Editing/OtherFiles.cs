using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.Editing
{
    /// <summary>
    /// Where the old_string of a failed edit is, when that is another file than the one the model named. A model that has read
    /// several files gives the text of one with the path of another; shown the most similar lines of the wrong file, it reads
    /// that file again and again and sends the same edit.
    /// </summary>
    static class OtherFiles
    {
        /// <summary>A line shorter than this is in too many files to say anything.</summary>
        public const int MinLine = 12;
        const int MaxFiles = 5000;
        const int MaxPlaces = 3;

        /// <summary>What to tell the model, or null when the text is in no other file.</summary>
        public static string? Find(ToolContext context, string full, string oldText, CancellationToken cancellationToken)
        {
            var wanted = EditMatcher.LongestLine(oldText);
            if (wanted.Length < MinLine) return null;

            // First the files the model has seen: that is where it has the text from.
            var seen = context.Tracker.Seen.Where(f => !PathUtil.Comparer.Equals(f, full)).OrderBy(f => f, PathUtil.Comparer).ToList();
            var places = Places(seen);
            if (places.Count == 0)
            {
                var extension = Path.GetExtension(full);
                places = Places(context.Walker.EnumerateFiles(context.Root)
                    .Where(f => string.Equals(Path.GetExtension(f), extension, StringComparison.OrdinalIgnoreCase) && !PathUtil.Comparer.Equals(f, full) && !seen.Contains(f, PathUtil.Comparer))
                    .Take(MaxFiles));
            }

            if (places.Count == 0) return null;
            var display = context.Display(full);
            var first = places[0];
            var where = string.Join(" and ", places.Select(p => $"{context.Display(p.File)} (line {p.Line})"));
            return $"old_string is not in {display}, but it is in {where}. If you mean to change it there, call edit again with path \"{context.Display(first.File)}\"" +
                   (context.Tracker.HasRead(first.File) ? "." : " after reading that file.") +
                   $" If you mean {display}, copy old_string from that file.";

            List<(string File, int Line)> Places(IEnumerable<string> files)
            {
                var found = new List<(string, int)>();
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (LineOf(file) is int line) found.Add((file, line));
                    if (found.Count == MaxPlaces) break;
                }

                return found;
            }

            int? LineOf(string file)
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || info.Length > context.Limits.MaxFileBytes || context.Permissions.Evaluate("read", context.Display(file)) != PermissionEffect.Allow) return null;
                    var text = TextFile.Read(file).Text;
                    if (text.IndexOf(wanted, StringComparison.Ordinal) < 0) return null;
                    var match = EditMatcher.Find(text, oldText, oldText, replaceAll: true, nearLine: null);
                    return match.Error is null && match.Spans.Count > 0 ? EditMatcher.LineNumberAt(text, match.Spans[0].Start) : (int?)null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }
        }
    }
}
