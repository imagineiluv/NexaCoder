using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class ContractRepository : MemoryRepository<Contract>
    {
        public ContractRepository(IClock clock) : base(clock) { }

        public Contract? FindByNumber(string number) => All().FirstOrDefault(x => x.Number.Equals(number.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Active ones whose number contains the text, by number.</summary>
        public IReadOnlyList<Contract> Search(string text) =>
            All()
                .Where(x => x.Active && x.Number.IndexOf(text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Number, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Those valid on the day, both ends included.</summary>
        public IEnumerable<Contract> ValidOn(DateTime day) => All().Where(x => x.Active && x.Start.Date <= day.Date && day.Date <= x.End.Date);
    }
}
