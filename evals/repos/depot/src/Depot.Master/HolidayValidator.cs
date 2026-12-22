using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class HolidayValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Holiday holiday)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(holiday.Name)) problems.Add("Name is needed.");
            if (holiday.Name.Length > 40) problems.Add("Name has at most 40 characters.");
            if (holiday.Last < holiday.First) problems.Add("Last cannot be before first.");
            if (holiday.Region.Length > 30) problems.Add("Region has at most 30 characters.");
            return problems;
        }
    }
}
