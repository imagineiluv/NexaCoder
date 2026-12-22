using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class SupplierValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Supplier supplier)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(supplier.Name)) problems.Add("Name is needed.");
            if (supplier.Name.Length > 60) problems.Add("Name has at most 60 characters.");
            if (supplier.Email.Length > 0 && supplier.Email.IndexOf('@') <= 0) problems.Add("Email is not an email address.");
            if (supplier.LeadDays < 0 || supplier.LeadDays > 120) problems.Add("Lead days must be between 0 and 120.");
            if (supplier.MinimumOrder < 0) problems.Add("Minimum order must be at least 0.");
            return problems;
        }
    }
}
