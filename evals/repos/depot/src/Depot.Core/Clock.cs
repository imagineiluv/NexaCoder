using System;

namespace Depot.Core
{
    public interface IClock
    {
        DateTime Now { get; }
    }

    public sealed class SystemClock : IClock
    {
        public DateTime Now => DateTime.Now;
    }

    /// <summary>A clock that stands still, for tests and for replaying a day.</summary>
    public sealed class FixedClock : IClock
    {
        public FixedClock(DateTime now) => Now = now;

        public DateTime Now { get; private set; }

        public void Advance(TimeSpan by) => Now += by;
    }
}
