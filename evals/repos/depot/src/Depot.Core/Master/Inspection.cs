using System;

namespace Depot.Core
{
    /// <summary>A check of a building or a machine.</summary>
    public sealed class Inspection : Entity
    {
        public Inspection(string id) : base(id) { }

        public string Number { get; set; } = "";
        public string Subject { get; set; } = "";
        public DateTime Done { get; set; }
        public DateTime NextDue { get; set; }
        public int Score { get; set; }
        public bool Passed { get; set; }
    }
}
