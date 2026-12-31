using System;

namespace NexaCoder.Core.Llm
{
    /// <summary>
    /// Whether a server says at regular times that it is working (": keep-alive", empty deltas) while it reads a prompt or holds a tool call back until it
    /// is whole. When that stops, the connection was lost: replies that a server had finished after a minute were waited for for five. What one reply shows
    /// holds for the next ones, because a connection can be lost before the first sign.
    /// </summary>
    sealed class SignsOfLife
    {
        const int Enough = 2; // one can be chance
        const int Missed = 4; // so many of them in a row do not come late

        readonly object _lock = new();
        readonly TimeSpan?[] _every = new TimeSpan?[2]; // before the reply begins, and within it
        bool _doubted;

        /// <summary>Two of them closer together than this are no clock: a server may open its reply with a few empty deltas.</summary>
        internal TimeSpan Apart { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>The signs in one reply.</summary>
        internal sealed class Count
        {
            readonly int[] _signs = new int[2];
            readonly TimeSpan[] _longest = new TimeSpan[2];

            public TimeSpan? Add(bool begun, TimeSpan pause)
            {
                int at = begun ? 1 : 0;
                if (pause > _longest[at]) _longest[at] = pause;
                return ++_signs[at] >= Enough ? _longest[at] : null;
            }
        }

        /// <param name="begun">The reply has begun.</param>
        /// <param name="pause">How long nothing had come before it.</param>
        public void Seen(Count count, bool begun, TimeSpan pause)
        {
            if (pause < Apart || count.Add(begun, pause) is not { } every) return;
            lock (_lock) _every[begun ? 1 : 0] = every;
        }

        /// <summary>How far apart they are; null when the server sends none, or when it is not to be relied on now.</summary>
        public TimeSpan? Every(bool begun)
        {
            lock (_lock) return _doubted ? null : _every[begun ? 1 : 0];
        }

        /// <summary>How long to wait for the next one when they come so far apart.</summary>
        public static TimeSpan Wait(TimeSpan every, TimeSpan atLeast) => TimeSpan.FromTicks(Math.Max(atLeast.Ticks, every.Ticks * Missed));

        /// <summary>A reply was given up because they stopped. If that was wrong, it must not happen to the next try, too: that one waits as long as without them.</summary>
        public void GaveUp()
        {
            lock (_lock) _doubted = true;
        }

        /// <summary>A reply came in full.</summary>
        public void Answered()
        {
            lock (_lock) _doubted = false;
        }
    }
}
