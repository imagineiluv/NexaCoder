using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class CampaignValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Campaign campaign)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(campaign.Name)) problems.Add("Name is needed.");
            if (campaign.Name.Length > 60) problems.Add("Name has at most 60 characters.");
            if (campaign.Ends < campaign.Starts) problems.Add("Ends cannot be before starts.");
            if (campaign.Budget < 0) problems.Add("Budget must be at least 0.");
            if (campaign.Percent < 0 || campaign.Percent > 50) problems.Add("Percent must be between 0 and 50.");
            return problems;
        }
    }
}
