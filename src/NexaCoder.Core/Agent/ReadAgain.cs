using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Notices when a model reads the same lines again and again although nothing was changed: in a small context window the
    /// text of one file pushes out that of another, and the model takes turns between them until its steps are used up. The
    /// result then says so, and names the files close to the request that it has not opened yet.
    /// </summary>
    internal sealed class ReadAgain
    {
        /// <summary>From this read of the same lines on, the result has the note.</summary>
        const int Limit = 3;

        const int MaxNames = 4;

        // A line of the list of files close to the request (agent.requestMapChars).
        static readonly Regex MapLine = new(@"^- (?<path>[^\s:][^:]*\.cs): ", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        readonly ToolContext _context;
        readonly bool _change;
        readonly List<string> _close;
        readonly HashSet<string> _opened = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> _times = new(StringComparer.OrdinalIgnoreCase);
        int _version;

        /// <param name="history">The conversation up to and with the request.</param>
        /// <param name="change">The request asks for a change of code.</param>
        public ReadAgain(IEnumerable<ChatMessage> history, ToolContext context, bool change)
        {
            _context = context;
            _change = change;
            _version = context.Backups.Version;
            _close = history.Where(m => m.Role == Roles.User && m.Kind == MessageKind.Note && m.Content is not null)
                .Select(m => MapLine.Matches(m.Content!)).LastOrDefault(m => m.Count > 0)?.Cast<Match>().Select(m => m.Groups["path"].Value).ToList() ?? new List<string>();
        }

        /// <summary>What to add to the result of a read, or null.</summary>
        public string? After(string result)
        {
            if (ContextPruner.ReadLines(result) is not { } read) return null;
            if (_version != _context.Backups.Version)
            {
                _version = _context.Backups.Version;
                _times.Clear();
            }

            _opened.Add(read.Path);
            _times.TryGetValue(read.Lines, out int times);
            _times[read.Lines] = ++times;
            if (times < Limit) return null;

            _context.Stats.Count(AgentStats.ReadAgain);
            var closed = _close.Where(p => !_opened.Contains(p)).Take(MaxNames).ToList();
            return $"You have read this part of {read.Path} {times} times now, and nothing was changed in between: it is the same as before. " +
                   (closed.Count == 0 ? "" : $"Close to the request and not read yet: {string.Join(", ", closed)}. Read the one that fits best, or ") +
                   (_change ? "make the change at the most likely place" : "give your answer") + (closed.Count == 0 ? " now." : ".");
        }
    }
}
