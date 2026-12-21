using System;

namespace Depot.Core
{
    /// <summary>An action of the marketing team.</summary>
    public sealed class Campaign : Entity
    {
        public Campaign(string id) : base(id) { }

        public string Name { get; set; } = "";
        public DateTime Starts { get; set; }
        public DateTime Ends { get; set; }
        public decimal Budget { get; set; }
        /// <summary>Shown in the flyer; prices come from the discount rules.</summary>
        public decimal Percent { get; set; }
        public bool Public { get; set; }
    }
}
