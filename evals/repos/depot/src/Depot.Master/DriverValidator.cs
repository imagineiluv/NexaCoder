using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class DriverValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Driver driver)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(driver.Name)) problems.Add("Name is needed.");
            if (driver.Name.Length > 60) problems.Add("Name has at most 60 characters.");
            if (string.IsNullOrWhiteSpace(driver.LicenseClass)) problems.Add("License class is needed.");
            if (driver.LicenseClass.Length > 20) problems.Add("License class has at most 20 characters.");
            if (driver.LicenseUntil < driver.LicenseFrom) problems.Add("License until cannot be before licensefrom.");
            return problems;
        }
    }
}
