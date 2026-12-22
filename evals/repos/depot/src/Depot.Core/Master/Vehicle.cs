using System;

namespace Depot.Core
{
    /// <summary>A truck or van of the depot.</summary>
    public sealed class Vehicle : Entity
    {
        public Vehicle(string id) : base(id) { }

        public string Plate { get; set; } = "";
        public decimal LoadKilos { get; set; }
        public int Pallets { get; set; }
        /// <summary>Day of the last inspection.</summary>
        public DateTime InspectionFrom { get; set; }
        public DateTime InspectionUntil { get; set; }
        public bool Electric { get; set; }
    }
}
