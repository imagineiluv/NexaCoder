using System.Collections.Generic;
using System.Text.RegularExpressions;
using Depot.Core;

namespace Depot.Master
{
    public static class WarehouseValidator
    {
        static readonly Regex CodePattern = new("^[A-Z]{2}-[0-9]{2,4}$");

        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Warehouse warehouse)
        {
            var problems = new List<string>();
            if (!CodePattern.IsMatch(warehouse.Code)) problems.Add("Code must look like AB-12.");
            if (string.IsNullOrWhiteSpace(warehouse.City)) problems.Add("City is needed.");
            if (warehouse.City.Length > 40) problems.Add("City has at most 40 characters.");
            if (warehouse.Doors < 1 || warehouse.Doors > 60) problems.Add("Doors must be between 1 and 60.");
            if (warehouse.SquareMeters <= 0) problems.Add("Square meters must be more than zero.");
            return problems;
        }
    }
}
