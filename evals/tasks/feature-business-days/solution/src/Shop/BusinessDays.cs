using System;
using System.Collections.Generic;
using System.Linq;

namespace Shop
{
    public static class BusinessDays
    {
        /// <summary>The day that is this many business days after <paramref name="start"/>, or before it for a negative number.</summary>
        public static DateTime Add(DateTime start, int days, IEnumerable<DateTime> holidays)
        {
            var closed = new HashSet<DateTime>(holidays.Select(h => h.Date));
            bool IsOpen(DateTime day) => day.DayOfWeek != DayOfWeek.Saturday && day.DayOfWeek != DayOfWeek.Sunday && !closed.Contains(day);

            var date = start.Date;
            if (days == 0)
            {
                while (!IsOpen(date)) date = date.AddDays(1);
                return date;
            }

            int step = Math.Sign(days);
            for (int left = Math.Abs(days); left > 0;)
            {
                date = date.AddDays(step);
                if (IsOpen(date)) left--;
            }

            return date;
        }
    }
}
