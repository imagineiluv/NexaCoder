using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class CampaignRepository : MemoryRepository<Campaign>
    {
        public CampaignRepository(IClock clock) : base(clock) { }

        public Campaign? FindByName(string name) => All().FirstOrDefault(x => x.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Active ones whose name contains the text, by name.</summary>
        public IReadOnlyList<Campaign> Search(string text) =>
            All()
                .Where(x => x.Active && x.Name.IndexOf(text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Those valid on the day, both ends included.</summary>
        public IEnumerable<Campaign> ValidOn(DateTime day) => All().Where(x => x.Active && x.Starts.Date <= day.Date && day.Date <= x.Ends.Date);
    }
}
