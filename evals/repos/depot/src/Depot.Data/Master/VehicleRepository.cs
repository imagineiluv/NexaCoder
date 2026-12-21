using System;
using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    public sealed class VehicleRepository : MemoryRepository<Vehicle>
    {
        public VehicleRepository(IClock clock) : base(clock) { }

        public Vehicle? FindByPlate(string plate) => All().FirstOrDefault(x => x.Plate.Equals(plate.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>Active ones whose plate contains the text, by plate.</summary>
        public IReadOnlyList<Vehicle> Search(string text) =>
            All()
                .Where(x => x.Active && x.Plate.IndexOf(text.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Plate, StringComparer.OrdinalIgnoreCase)
                .ToList();

        /// <summary>Those valid on the day, both ends included.</summary>
        public IEnumerable<Vehicle> ValidOn(DateTime day) => All().Where(x => x.Active && x.InspectionFrom.Date <= day.Date && day.Date <= x.InspectionUntil.Date);
    }
}
