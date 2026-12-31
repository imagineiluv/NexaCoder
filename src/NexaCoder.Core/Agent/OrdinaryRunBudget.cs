using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace NexaCoder.Core.Agent
{
    public enum OrdinaryRunPhase
    {
        WaitingForModel,
        Reasoning,
        Answering,
        Tool,
        Approval,
    }

    /// <summary>One cooperative deadline over an ordinary request, including all model retries and tools.
    /// Never abandons work which may still be changing files. GoalRunner owns its separate budgets.</summary>
    public sealed class OrdinaryRunBudget : IDisposable
    {
        readonly CancellationToken _user;
        readonly CancellationTokenSource _stop;
        readonly TimeSpan _limit;
        readonly Stopwatch _clock = Stopwatch.StartNew();
        int _phase;
        long _lastVisibleTicks;

        public OrdinaryRunBudget(int seconds, CancellationToken user) : this(Seconds(seconds), user) { }

        internal OrdinaryRunBudget(TimeSpan limit, CancellationToken user)
        {
            if (limit < TimeSpan.Zero || limit > TimeSpan.FromDays(1))
                throw new ArgumentOutOfRangeException(nameof(limit), "Ordinary request timeout must be between 0 and 86400 seconds.");
            _limit = limit;
            _user = user;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(user);
            if (Enabled) _stop.CancelAfter(limit);
        }

        static TimeSpan Seconds(int seconds)
        {
            if (seconds < 0 || seconds > 86400)
                throw new ArgumentOutOfRangeException(nameof(seconds), "agent.requestTimeoutSeconds must be between 0 and 86400.");
            return TimeSpan.FromSeconds(seconds);
        }

        public bool Enabled => _limit > TimeSpan.Zero;
        public TimeSpan Elapsed => _clock.Elapsed;
        public bool DeadlineReached => Enabled && !_user.IsCancellationRequested && (_stop.IsCancellationRequested || Elapsed >= _limit);
        public OrdinaryRunPhase Phase
        {
            get => (OrdinaryRunPhase)Volatile.Read(ref _phase);
            set => Volatile.Write(ref _phase, (int)value);
        }

        public string ProgressText
        {
            get
            {
                var phase = _user.IsCancellationRequested ? "Stopping" : DeadlineReached ? "Stopping (time limit)" : Phase switch
                {
                    OrdinaryRunPhase.Reasoning => "Thinking",
                    OrdinaryRunPhase.Answering => "Receiving answer",
                    OrdinaryRunPhase.Tool => "Running tool",
                    OrdinaryRunPhase.Approval => "Waiting for approval",
                    _ => "Waiting for model",
                };
                var elapsed = (long)Elapsed.TotalSeconds;
                return Enabled ? $"{phase}... {elapsed}s / {(long)_limit.TotalSeconds}s" : $"{phase}... {elapsed}s";
            }
        }

        /// <summary>Used by CLI heartbeat to avoid interrupting active visible streaming.</summary>
        public void MarkVisible() => Interlocked.Exchange(ref _lastVisibleTicks, _clock.ElapsedTicks);

        public bool QuietFor(TimeSpan interval)
        {
            var elapsedTicks = _clock.ElapsedTicks - Interlocked.Read(ref _lastVisibleTicks);
            return elapsedTicks / (double)Stopwatch.Frequency >= interval.TotalSeconds;
        }

        /// <summary>Wait for cleanup even on cancellation, and never turn a late result into success.</summary>
        public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work)
        {
            _user.ThrowIfCancellationRequested();
            try
            {
                if (DeadlineReached) throw new OrdinaryRunTimeoutException(_limit);
                var result = await work(_stop.Token).ConfigureAwait(false);
                _user.ThrowIfCancellationRequested();
                if (DeadlineReached) throw new OrdinaryRunTimeoutException(_limit);
                return result;
            }
            catch (OperationCanceledException) when (DeadlineReached)
            {
                throw new OrdinaryRunTimeoutException(_limit);
            }
        }

        public void Dispose() => _stop.Dispose();
    }

    public sealed class OrdinaryRunTimeoutException : TimeoutException
    {
        public OrdinaryRunTimeoutException(TimeSpan limit) :
            base($"Ordinary request time limit ({limit.TotalSeconds:0.###}s, agent.requestTimeoutSeconds) reached. Request incomplete; review saved changes before continuing.") { }
    }
}
