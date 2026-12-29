using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace NexaCoder.Desktop.Text
{
    /// <summary>
    /// Finds the files for the @ being typed. Whatever matches "ser" also matches "se", so each letter more looks only at what
    /// matched before; taking a letter back goes back to the matches of the shorter text. A first letter in a repository of
    /// 100,000 files still takes tens of milliseconds, so the window lets a long list be searched in the background
    /// (<see cref="Work"/> says how long it is). One search at a time: a newer one waits for the older, which is cancelled.
    /// </summary>
    public sealed class FileSearch
    {
        public const int MaxShown = 8;

        readonly object _gate = new();
        readonly IReadOnlyList<FileEntry> _entries;
        readonly Stack<Step> _steps = new();

        public FileSearch(IReadOnlyList<FileEntry> entries) => _entries = entries;

        /// <summary>One text searched for: everything that matched, and the best of it.</summary>
        sealed class Step
        {
            public Step(string text, IReadOnlyList<FileEntry> matches, IReadOnlyList<FileEntry> best)
            {
                Text = text;
                Matches = matches;
                Best = best;
            }

            public string Text { get; }

            public IReadOnlyList<FileEntry> Matches { get; }

            public IReadOnlyList<FileEntry> Best { get; }
        }

        /// <summary>How many entries a search for this looks at; 0 when it is already known.</summary>
        public int Work(string query)
        {
            var q = Clean(query);
            lock (_gate)
            {
                BackTo(q);
                return _steps.Count == 0 ? _entries.Count : _steps.Peek().Text.Equals(q, StringComparison.OrdinalIgnoreCase) ? 0 : _steps.Peek().Matches.Count;
            }
        }

        /// <summary>
        /// The entries that match what is typed after @, best first: the file name, then the start of the path, then
        /// anywhere in the path, then the letters in order ("osvc" finds OrderService.cs). With nothing typed yet: the
        /// files changed most recently.
        /// </summary>
        public IReadOnlyList<FileEntry> Find(string query, CancellationToken cancellationToken = default)
        {
            var q = Clean(query);
            lock (_gate)
            {
                BackTo(q);
                if (_steps.Count > 0 && _steps.Peek().Text.Equals(q, StringComparison.OrdinalIgnoreCase)) return _steps.Peek().Best;
                var among = _steps.Count == 0 ? _entries : _steps.Peek().Matches;
                var step = q.Length == 0 ? Newest(cancellationToken) : Search(q, among, cancellationToken);
                _steps.Push(step);
                return step.Best;
            }
        }

        static string Clean(string query)
        {
            var q = query.Replace('\\', '/').Trim();
            return q.StartsWith("./", StringComparison.Ordinal) ? q.Substring(2) : q;
        }

        /// <summary>Forgets the steps that this text does not go on from.</summary>
        void BackTo(string q)
        {
            while (_steps.Count > 0 && !q.StartsWith(_steps.Peek().Text, StringComparison.OrdinalIgnoreCase)) _steps.Pop();
        }

        Step Newest(CancellationToken cancellationToken)
        {
            var best = new Best((a, b) =>
            {
                int order = b.Entry.Modified.CompareTo(a.Entry.Modified);
                return order != 0 ? order : string.Compare(a.Entry.Path, b.Entry.Path, StringComparison.OrdinalIgnoreCase);
            });
            for (int i = 0; i < _entries.Count; i++)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!_entries[i].IsDirectory) best.Add(_entries[i], 0);
            }

            return new Step("", _entries, best.Entries);
        }

        static Step Search(string q, IReadOnlyList<FileEntry> among, CancellationToken cancellationToken)
        {
            // A name: the closest name first (Order.cs before OrderServiceTests.cs). A path ("src/"): what is directly
            // in that folder first, folders included, so one can go down folder by folder.
            bool path = q.IndexOf('/') >= 0;
            var best = new Best(path ? ComparePaths : CompareNames);
            var lower = q.ToLowerInvariant();
            var matches = new List<FileEntry>();
            for (int i = 0; i < among.Count; i++)
            {
                if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                var entry = among[i];
                if (!InOrder(entry.Path, lower)) continue; // every kind of match has the letters in order
                matches.Add(entry);
                best.Add(entry, path ? PathScore(entry, q) : NameScore(entry, q, lower));
            }

            return new Step(q, matches, best.Entries);
        }

        static int ComparePaths((FileEntry Entry, int Score) a, (FileEntry Entry, int Score) b)
        {
            int order = a.Score - b.Score;
            if (order == 0) order = a.Entry.Depth - b.Entry.Depth;
            if (order == 0) order = a.Entry.IsDirectory.CompareTo(b.Entry.IsDirectory);
            return order != 0 ? order : string.Compare(a.Entry.Path, b.Entry.Path, StringComparison.OrdinalIgnoreCase);
        }

        static int CompareNames((FileEntry Entry, int Score) a, (FileEntry Entry, int Score) b)
        {
            int order = a.Score - b.Score;
            if (order == 0) order = a.Entry.IsDirectory.CompareTo(b.Entry.IsDirectory);
            if (order == 0) order = a.Entry.Name.Length - b.Entry.Name.Length;
            if (order == 0) order = a.Entry.Depth - b.Entry.Depth;
            return order != 0 ? order : string.Compare(a.Entry.Path, b.Entry.Path, StringComparison.OrdinalIgnoreCase);
        }

        static int NameScore(FileEntry entry, string q, string lower)
        {
            var name = entry.Name;
            int at = name.IndexOf(q, StringComparison.OrdinalIgnoreCase);
            if (at == 0) return name.Length == q.Length ? 0 : 1;
            if (at > 0) return 2;
            if (entry.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return 3;
            return InOrder(name, lower) ? 4 : 5;
        }

        static int PathScore(FileEntry entry, string q)
        {
            int at = entry.Path.IndexOf(q, StringComparison.OrdinalIgnoreCase);
            return at == 0 ? 1 : at > 0 ? 3 : 5;
        }

        /// <summary>True when the letters of <paramref name="lower"/> (lower case) appear in <paramref name="text"/> in order.</summary>
        static bool InOrder(string text, string lower)
        {
            int j = 0;
            foreach (char c in text)
            {
                if (Lower(c) == lower[j] && ++j == lower.Length) return true;
            }

            return false;
        }

        static char Lower(char c) => c < 128 ? (c >= 'A' && c <= 'Z' ? (char)(c | 0x20) : c) : char.ToLowerInvariant(c);

        /// <summary>The best few of many, in order, without sorting the many.</summary>
        sealed class Best
        {
            readonly Comparison<(FileEntry Entry, int Score)> _compare;
            readonly List<(FileEntry Entry, int Score)> _kept = new(MaxShown + 1);

            public Best(Comparison<(FileEntry Entry, int Score)> compare) => _compare = compare;

            public IReadOnlyList<FileEntry> Entries => _kept.Select(k => k.Entry).ToList();

            public void Add(FileEntry entry, int score)
            {
                var item = (entry, score);
                if (_kept.Count == MaxShown && _compare(item, _kept[MaxShown - 1]) >= 0) return;
                int at = _kept.Count;
                while (at > 0 && _compare(item, _kept[at - 1]) < 0) at--;
                _kept.Insert(at, item);
                if (_kept.Count > MaxShown) _kept.RemoveAt(MaxShown);
            }
        }
    }
}
