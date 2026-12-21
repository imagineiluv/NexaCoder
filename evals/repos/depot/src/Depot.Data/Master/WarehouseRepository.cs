using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class WarehouseRepository : MemoryRepository<Warehouse>
    {
        public WarehouseRepository(IClock clock) : base(clock) { }

        public Warehouse? FindByCode(string code) => All().FirstOrDefault(x => x.Code.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Active ones whose code contains the text, by code.</summary>
        public IReadOnlyList<Warehouse> Search(string text) =>
            All()
                .Where(x => x.Active && x.Code.IndexOf(text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }
}
