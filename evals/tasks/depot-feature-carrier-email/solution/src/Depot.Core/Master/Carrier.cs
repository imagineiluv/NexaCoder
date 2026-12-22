namespace Depot.Core
{
    /// <summary>A company that delivers parcels.</summary>
    public sealed class Carrier : Entity
    {
        public Carrier(string id) : base(id) { }

        public string Name { get; set; } = "";
        public string Phone { get; set; } = "";
        public string Email { get; set; } = "";
        /// <summary>The heaviest parcel it accepts.</summary>
        public decimal MaxKilos { get; set; }
        public decimal FeePerParcel { get; set; }
        public bool Weekends { get; set; }
    }
}
