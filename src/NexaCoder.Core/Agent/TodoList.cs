using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// The model's plan for the current request, written with todo_write. While items are open it is repeated after the latest
    /// tool result, so the plan stays at the end of the context where a small model still sees it, and a reply that stops with
    /// open items is asked to go on.
    /// </summary>
    public sealed class TodoList
    {
        public const string Pending = "pending";
        public const string InProgress = "in_progress";
        public const string Completed = "completed";

        readonly List<(string Content, string Status)> _items = new();

        public IReadOnlyList<(string Content, string Status)> Items => _items;

        /// <summary>The request (session turn) the list was last written in; a list from an earlier request is not repeated.</summary>
        public int Turn { get; private set; }

        public bool HasOpen => _items.Any(i => i.Status != Completed);

        public void Set(IEnumerable<(string Content, string Status)> items, int turn)
        {
            _items.Clear();
            foreach (var (content, status) in items)
            {
                var text = content.Replace('\n', ' ').Trim();
                if (text.Length > 0) _items.Add((text, Normalize(status)));
            }

            Turn = turn;
        }

        public static string Normalize(string? status) =>
            (status ?? "").Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_') switch
            {
                "completed" or "complete" or "done" or "finished" => Completed,
                "in_progress" or "inprogress" or "doing" or "active" or "started" => InProgress,
                _ => Pending,
            };

        /// <summary>"- [x] done", "- [>] doing", "- [ ] to do", one per line.</summary>
        public string Render()
        {
            var sb = new StringBuilder();
            foreach (var (content, status) in _items)
            {
                sb.Append(status == Completed ? "- [x] " : status == InProgress ? "- [>] " : "- [ ] ").Append(content).Append('\n');
            }

            return sb.ToString().TrimEnd();
        }

        public string Progress => $"{_items.Count(i => i.Status == Completed)}/{_items.Count} done";
    }
}
