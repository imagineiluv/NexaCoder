using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class EquipmentRepository : MemoryRepository<Equipment>
    {
        public EquipmentRepository(IClock clock) : base(clock) { }

        public Equipment? FindBySerial(string serial) => All().FirstOrDefault(x => x.Serial.Equals(serial.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Active ones whose serial contains the text, by serial.</summary>
        public IReadOnlyList<Equipment> Search(string text) =>
            All()
                .Where(x => x.Active && x.Serial.IndexOf(text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Serial, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Those valid on the day, both ends included.</summary>
        public IEnumerable<Equipment> ValidOn(DateTime day) => All().Where(x => x.Active && x.Bought.Date <= day.Date && day.Date <= x.WarrantyUntil.Date);
    }
}
