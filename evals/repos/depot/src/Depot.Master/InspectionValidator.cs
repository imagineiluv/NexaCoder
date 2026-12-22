using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class InspectionValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Inspection inspection)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(inspection.Number)) problems.Add("Number is needed.");
            if (inspection.Number.Length > 30) problems.Add("Number has at most 30 characters.");
            if (string.IsNullOrWhiteSpace(inspection.Subject)) problems.Add("Subject is needed.");
            if (inspection.Subject.Length > 80) problems.Add("Subject has at most 80 characters.");
            if (inspection.NextDue < inspection.Done) problems.Add("Next due cannot be before done.");
            if (inspection.Score < 0 || inspection.Score > 100) problems.Add("Score must be between 0 and 100.");
            return problems;
        }
    }
}
