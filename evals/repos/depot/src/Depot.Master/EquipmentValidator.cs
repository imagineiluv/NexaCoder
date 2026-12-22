using System.Collections.Generic;
using Depot.Core;

namespace Depot.Master
{
    public static class EquipmentValidator
    {
        /// <summary>What is wrong, in words for the person who typed it; empty when all is well.</summary>
        public static IReadOnlyList<string> Check(Equipment equipment)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(equipment.Serial)) problems.Add("Serial is needed.");
            if (equipment.Serial.Length > 40) problems.Add("Serial has at most 40 characters.");
            if (string.IsNullOrWhiteSpace(equipment.Kind)) problems.Add("Kind is needed.");
            if (equipment.Kind.Length > 30) problems.Add("Kind has at most 30 characters.");
            if (equipment.WarrantyUntil < equipment.Bought) problems.Add("Warranty until cannot be before bought.");
            if (equipment.Price <= 0) problems.Add("Price must be more than zero.");
            return problems;
        }
    }
}
