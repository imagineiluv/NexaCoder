using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class SupplierRepository : MemoryRepository<Supplier>
    {
        public SupplierRepository(IClock clock) : base(clock) { }

        public Supplier? FindByName(string name) => All().FirstOrDefault(x => x.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Active ones whose name contains the text, by name.</summary>
        public IReadOnlyList<Supplier> Search(string text) =>
            All()
                .Where(x => x.Active && x.Name.IndexOf(text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }
}
