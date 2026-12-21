using System.Collections.Generic;
using System.Text.RegularExpressions;
using Depot.Core;

namespace Depot.Master
{
    public static class ShelfValidator
    {
        static readonly Regex CodePattern = new("^[A-Z]{2}-[0-9]{2,4}$");

        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Shelf shelf)
        {
            var problems = new List<string>();
            if (!CodePattern.IsMatch(shelf.Code)) problems.Add("Code must look like AB-12.");
            if (string.IsNullOrWhiteSpace(shelf.ZoneId)) problems.Add("Zone id is needed.");
            if (shelf.Level < 0 || shelf.Level > 12) problems.Add("Level must be between 0 and 12.");
            if (shelf.MaxKilos <= 0) problems.Add("Max kilos must be more than zero.");
            return problems;
        }
    }
}
