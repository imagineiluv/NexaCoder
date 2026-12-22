using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class EmployeeValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Employee employee)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(employee.Name)) problems.Add("Name is needed.");
            if (employee.Name.Length > 60) problems.Add("Name has at most 60 characters.");
            if (employee.Email.Length > 0 && employee.Email.IndexOf('@') <= 0) problems.Add("Email is not an email address.");
            if (employee.Shift < 1 || employee.Shift > 3) problems.Add("Shift must be between 1 and 3.");
            if (employee.HourlyWage <= 0) problems.Add("Hourly wage must be more than zero.");
            return problems;
        }
    }
}
