using System.Collections.Generic;
using System.Text.RegularExpressions;
using Depot.Core;

namespace Depot.Master
{
    public static class ZoneValidator
    {
        static readonly Regex CodePattern = new("^[A-Z]{2}-[0-9]{2,4}$");

        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Zone zone)
        {
            var problems = new List<string>();
            if (!CodePattern.IsMatch(zone.Code)) problems.Add("Code must look like AB-12.");
            if (string.IsNullOrWhiteSpace(zone.WarehouseId)) problems.Add("Warehouse id is needed.");
            if (zone.Aisles < 1 || zone.Aisles > 80) problems.Add("Aisles must be between 1 and 80.");
            if (zone.Celsius < -30 || zone.Celsius > 30) problems.Add("Celsius must be between -30 and 30.");
            return problems;
        }
    }
}
