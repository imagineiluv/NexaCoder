namespace Depot.Core
{
    /// <summary>A company the depot buys from.</summary>
    public sealed class Supplier : Entity
    {
        public Supplier(string id) : base(id) { }

        public string Name { get; set; } = "";
        public string Email { get; set; } = "";
        /// <summary>Days between ordering and arrival.</summary>
        public int LeadDays { get; set; }
        public decimal MinimumOrder { get; set; }
        public bool Preferred { get; set; }
    }
}
