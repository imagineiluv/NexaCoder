using System.Collections.Generic;

namespace Depot.Core
{
    /// <summary>Numbers by prefix and day: ORD-20260105-0001.</summary>
    public sealed class IdGenerator
    {
        readonly IClock _clock;
        readonly Dictionary<string, int> _last = new();

        public IdGenerator(IClock clock) => _clock = clock;

        public string Next(string prefix)
        {
            var day = $"{prefix}-{_clock.Now:yyyyMMdd}";
            _last.TryGetValue(day, out var last);
            _last[day] = ++last;
            return $"{day}-{last:0000}";
        }
    }
}
