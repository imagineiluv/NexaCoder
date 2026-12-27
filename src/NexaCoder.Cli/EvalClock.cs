using System;
using System.Diagnostics;
using System.Threading;

namespace NexaCoder.Cli
{
    /// <summary>
    /// The time limit of one evaluation run. Time in which the server did not answer is given back, up to the limit once more:
    /// with a server that falls silent now and then, the score would show the network instead of the model.
    /// </summary>
    internal sealed class EvalClock : IDisposable
    {
        readonly CancellationTokenSource _source = new();
        readonly Stopwatch _watch = Stopwatch.StartNew();
        readonly TimeSpan _limit;
        readonly object _gate = new();

        public EvalClock(TimeSpan limit)
        {
            _limit = limit;
            _source.CancelAfter(limit);
        }

        public CancellationToken Token => _source.Token;

        /// <summary>How long the server did not answer, all together.</summary>
        public TimeSpan Silent { get; private set; }

        public void GiveBack(TimeSpan silent)
        {
            lock (_gate)
            {
                Silent += silent;
                if (_source.IsCancellationRequested) return;
                var left = Limit(_limit, Silent) - _watch.Elapsed;
                if (left > TimeSpan.Zero) _source.CancelAfter(left);
            }
        }

        internal static TimeSpan Limit(TimeSpan limit, TimeSpan silent) => limit + (silent < limit ? silent : limit);

        public void Dispose() => _source.Dispose();
    }
}
