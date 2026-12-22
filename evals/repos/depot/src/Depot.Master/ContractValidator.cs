using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class ContractValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Contract contract)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(contract.Number)) problems.Add("Number is needed.");
            if (contract.Number.Length > 30) problems.Add("Number has at most 30 characters.");
            if (string.IsNullOrWhiteSpace(contract.SupplierId)) problems.Add("Supplier id is needed.");
            if (contract.End < contract.Start) problems.Add("End cannot be before start.");
            if (contract.DiscountPercent < 0 || contract.DiscountPercent > 40) problems.Add("Discount percent must be between 0 and 40.");
            return problems;
        }
    }
}
