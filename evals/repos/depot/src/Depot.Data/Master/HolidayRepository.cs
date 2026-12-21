using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class HolidayRepository : MemoryRepository<Holiday>
    {
        public HolidayRepository(IClock clock) : base(clock) { }

        public Holiday? FindByName(string name) => All().FirstOrDefault(x => x.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Active ones whose name contains the text, by name.</summary>
        public IReadOnlyList<Holiday> Search(string text) =>
            All()
                .Where(x => x.Active && x.Name.IndexOf(text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Those valid on the day, both ends included.</summary>
        public IEnumerable<Holiday> ValidOn(DateTime day) => All().Where(x => x.Active && x.First.Date <= day.Date && day.Date <= x.Last.Date);
    }
}
