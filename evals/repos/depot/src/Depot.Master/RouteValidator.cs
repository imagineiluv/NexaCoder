using System.Collections.Generic;
using System.Text.RegularExpressions;
using Depot.Core;

namespace Depot.Master
{
    public static class RouteValidator
    {
        static readonly Regex CodePattern = new("^[A-Z]{2}-[0-9]{2,4}$");

        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Route route)
        {
            var problems = new List<string>();
            if (!CodePattern.IsMatch(route.Code)) problems.Add("Code must look like AB-12.");
            if (route.Weekday < 1 || route.Weekday > 7) problems.Add("Weekday must be between 1 and 7.");
            if (route.Stops < 1 || route.Stops > 50) problems.Add("Stops must be between 1 and 50.");
            if (route.Kilometers <= 0) problems.Add("Kilometers must be more than zero.");
            return problems;
        }
    }
}
