namespace Depot.Core
{
    /// <summary>Where costs are booked.</summary>
    public sealed class CostCenter : Entity
    {
        public CostCenter(string id) : base(id) { }

        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string ManagerId { get; set; } = "";
        public decimal YearBudget { get; set; }
        public bool Closed { get; set; }
    }
}
