using System;

namespace Depot.Core
{
    /// <summary>A price agreement with a supplier.</summary>
    public sealed class Contract : Entity
    {
        public Contract(string id) : base(id) { }

        public string Number { get; set; } = "";
        public string SupplierId { get; set; } = "";
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public decimal DiscountPercent { get; set; }
        public bool Exclusive { get; set; }
    }
}
