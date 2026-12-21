using System;

namespace Depot.Core
{
    /// <summary>Somebody who drives a vehicle.</summary>
    public sealed class Driver : Entity
    {
        public Driver(string id) : base(id) { }

        public string Name { get; set; } = "";
        public string LicenseClass { get; set; } = "";
        public DateTime LicenseFrom { get; set; }
        public DateTime LicenseUntil { get; set; }
        public bool Forklift { get; set; }
    }
}
