using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class PackagingValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Packaging packaging)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(packaging.Name)) problems.Add("Name is needed.");
            if (packaging.Name.Length > 40) problems.Add("Name has at most 40 characters.");
            if (packaging.LengthCm <= 0) problems.Add("Length cm must be more than zero.");
            if (packaging.WidthCm <= 0) problems.Add("Width cm must be more than zero.");
            if (packaging.HeightCm <= 0) problems.Add("Height cm must be more than zero.");
            if (packaging.Cost < 0) problems.Add("Cost must be at least 0.");
            return problems;
        }
    }
}
