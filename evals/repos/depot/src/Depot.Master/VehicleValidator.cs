using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class VehicleValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Vehicle vehicle)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(vehicle.Plate)) problems.Add("Plate is needed.");
            if (vehicle.Plate.Length > 12) problems.Add("Plate has at most 12 characters.");
            if (vehicle.LoadKilos <= 0) problems.Add("Load kilos must be more than zero.");
            if (vehicle.Pallets < 0 || vehicle.Pallets > 40) problems.Add("Pallets must be between 0 and 40.");
            if (vehicle.InspectionUntil < vehicle.InspectionFrom) problems.Add("Inspection until cannot be before inspectionfrom.");
            return problems;
        }
    }
}
