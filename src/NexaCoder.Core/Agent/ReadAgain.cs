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
    /// result then says so, and names the files close to the request that it has not opened yet. The same with searches: a model
    /// that does not know what to do next asks for one after the other, and then for all of them again. The third time a search
    /// is not made, and when the change waits for its first check, that is what comes next.
    /// </summary>
    internal sealed class ReadAgain
    {
        /// <summary>From this read of the same lines on, the result has the note; this search is refused.</summary>
        const int Limit = 3;

        const int MaxNames = 4;

        /// <summary>So many looks at the repository after a change that passed its tests: the model does not see that it is done.</summary>
        const int LooksAfterCheck = 5;

        /// <summary>
        /// So many looks after a change that nothing has built yet. In the saved evaluation runs, those with four or more passed 2 times out of 13: the model does not see
        /// that its change does not build, and reads until its steps are used up.
        /// </summary>
        const int LooksBeforeCheck = 6;

        /// <summary>So many notes without a change after them: the model goes on in circles although it was told.</summary>
        const int Ignored = 3;

        // A line of the list of files close to the request (agent.requestMapChars).
        static readonly Regex MapLine = new(@"^- (?<path>[^\s:][^:]*\.cs): ", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        readonly ToolContext _context;
        readonly bool _change;
        readonly List<string> _close;
        readonly HashSet<string> _opened = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> _times = new(StringComparer.OrdinalIgnoreCase);
        readonly List<(string Path, int From, int To)> _reads = new();
        int _version;
        int _checked = -1;
        int _notes;
        int _looks;

        /// <param name="history">The conversation up to and with the request.</param>
        /// <param name="change">The request says to change code. Else nothing pushes the model to do so.</param>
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
            _opened.Add(read.Path);
            int times = Seen(read.Path, read.From, read.To);
            if (times < Limit) return null;
            _context.Stats.Count(AgentStats.ReadAgain);
            _notes++;
            return $"You have read this part of {read.Path} {times} times now, and nothing was changed in between: it is the same as before. " +
                   (ChangeNow ? $"Now you can only change code: send the change {Place} with edit or replace_symbol. Build and test will show what is wrong with it." : Next());
        }

        /// <summary>
        /// What this request changed, and that its tests pass; null when it changed nothing, or they did not run or do not pass on the code as it is now. An 8B model fixed a
        /// bug in its second edit, saw the tests pass, and read eleven files after that; told to make the change at the most likely place, it began to change right code.
        /// </summary>
        public string? Done
        {
            get
            {
                if (!_change || _context.Verification.Verified(_context.Backups) != "test") return null;
                var files = _context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn).Select(c => _context.Display(c.Target)).Distinct().ToList();
                if (files.Count == 0) return null;
                return $"You changed {Names(files)} for this request, and the tests passed on the code as it is now. " +
                       "If something the request asks for is still missing, make that change now. If nothing is, give your answer: what you did, in a few sentences.";
            }
        }

        /// <summary>A tool looked at the repository. What to add to its result, or null.</summary>
        public string? Looked()
        {
            Follow();
            _looks++;
            if (_looks % LooksBeforeCheck == 0 && _change && Unchecked && Built().ToList() is { Count: > 0 } files)
            {
                _context.Stats.Count(AgentStats.ReadBeforeCheck);
                return $"You changed {Names(files)}, and nothing was built or tested since. Looking at more files does not show whether it works. Call test now, it builds too, and correct what it finds.";
            }

            if (_looks % LooksAfterCheck != 0 || Done is not { } done) return null;
            _context.Stats.Count(AgentStats.ReadAfterCheck);
            return done;
        }

        /// <summary>
        /// The notes did not help: only the tools that change code are offered, until something is changed. A change at the most
        /// likely place can be tested; one more round of the same files brings nothing. The same after a change that made a test
        /// fail: that is as open as before the change.
        /// </summary>
        public bool ChangeNow => _change && _notes >= Ignored && _version == _context.Backups.Version && (!Changed || TestsFail);

        bool TestsFail => _context.Verification.TestsFail(_context.Backups) is not null;

        /// <summary>Where the change belongs: "at the most likely place", or the line of a test that can only be wrong itself.</summary>
        public string Place => new NextStep(_context).LineToCorrect() is { } line ? "at " + line : "at the most likely place";

        /// <summary>Why a search is not made once more, or null: then it counts as made.</summary>
        public string? Refusal(string tool, string signature)
        {
            if (Count(signature) < Limit) return null;
            _context.Stats.Count(AgentStats.SearchAgain);
            _notes++;
            return $"You have made this {tool} call before, more than once, and nothing was changed in between: its result is the same. " + Next();
        }

        /// <summary>A tool ran that does more than look.</summary>
        /// <param name="check">A build or a test; anything else may have changed files in a way NexaCoder does not see.</param>
        public void Ran(bool check)
        {
            _looks = 0;
            if (check) _checked = _context.Backups.Version;
            else
            {
                _times.Clear();
                _reads.Clear();
                _notes = 0;
            }
        }

        /// <summary>This request changed code, and no build or test ran since.</summary>
        public bool Unchecked => _checked != _context.Backups.Version && Changed;

        bool Changed => _context.Backups.Changes.Any(c => c.Turn == _context.Backups.CurrentTurn);

        static string Names(IReadOnlyList<string> files) => string.Join(", ", files.Take(MaxNames)) + (files.Count > MaxNames ? ", ..." : "");

        /// <summary>The files changed for this request that a build looks at: not a README.</summary>
        IEnumerable<string> Built() => _context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn && CodeInReach.IsBuilt(c.Target)).Select(c => _context.Display(c.Target)).Distinct();

        /// <summary>After a change everything may be read again.</summary>
        void Follow()
        {
            if (_version == _context.Backups.Version) return;
            _version = _context.Backups.Version;
            _times.Clear();
            _reads.Clear();
            _notes = 0;
            _looks = 0;
        }

        int Count(string what)
        {
            Follow();
            _times.TryGetValue(what, out int times);
            return _times[what] = times + 1;
        }

        /// <summary>
        /// How many times these lines were shown, this read included. They need not be the same ones each time: an 8B model that did not find the place for its
        /// change read a file of 63 lines from line 54 on, then from 50, 45, 40 and so on, 20 times. An earlier read counts when it had half of them or more, and
        /// a read with a line that was not shown before is one for the first time.
        /// </summary>
        int Seen(string path, int from, int to)
        {
            Follow();
            var earlier = _reads.Where(r => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList();
            _reads.Add((path, from, to));
            for (int line = from; line <= to; line++)
            {
                if (!earlier.Any(r => r.From <= line && line <= r.To)) return 1;
            }

            return 1 + earlier.Count(r => 2 * (Math.Min(r.To, to) - Math.Max(r.From, from) + 1) >= to - from + 1);
        }

        /// <summary>The first of the files close to the request that were not read yet.</summary>
        public IReadOnlyList<string> Closed => _close.Where(p => !_opened.Contains(p)).Take(MaxNames).ToList();

        string Next()
        {
            if (Done is { } done) return done;
            if (Unchecked) return "Your change is not checked yet: call test now, it builds too.";
            var closed = _change && TestsFail && new NextStep(_context).LineToCorrect() is not null ? new List<string>() : Closed;
            return (closed.Count == 0 ? "" : $"Close to the request and not read yet: {string.Join(", ", closed)}. Read the one that fits best, or ") +
                   (_change ? "make the change " + Place : "give your answer") + (closed.Count == 0 ? " now" : "") +
                   (_change ? "." : ", or go on with what the request asks for.");
        }
    }
}
