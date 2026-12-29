using System;

namespace NexaCoder.Core.Tools
{
    /// <summary>
    /// How long a check may take that only adds a hint. When it takes longer, the hint is left out and the work goes on. The tests look at what is found, and run beside other programs:
    /// they give every check more time in one place.
    /// </summary>
    public static class HintTime
    {
        public static double Factor { get; internal set; } = 1;

        public static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds * Factor);
    }
}
