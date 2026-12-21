using System.Collections.Generic;
using System.Text.RegularExpressions;
using Depot.Core;

namespace Depot.Master
{
    public static class CostCenterValidator
    {
        static readonly Regex CodePattern = new("^[A-Z]{2}-[0-9]{2,4}$");

        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(CostCenter costCenter)
        {
            var problems = new List<string>();
            if (!CodePattern.IsMatch(costCenter.Code)) problems.Add("Code must look like AB-12.");
            if (string.IsNullOrWhiteSpace(costCenter.Name)) problems.Add("Name is needed.");
            if (costCenter.Name.Length > 60) problems.Add("Name has at most 60 characters.");
            if (string.IsNullOrWhiteSpace(costCenter.ManagerId)) problems.Add("Manager id is needed.");
            if (costCenter.YearBudget < 0) problems.Add("Year budget must be at least 0.");
            return problems;
        }
    }
}
