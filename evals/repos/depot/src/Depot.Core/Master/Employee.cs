namespace Depot.Core
{
    /// <summary>Somebody who works in the depot.</summary>
    public sealed class Employee : Entity
    {
        public Employee(string id) : base(id) { }

        public string Name { get; set; } = "";
        public string Email { get; set; } = "";
        public int Shift { get; set; }
        public decimal HourlyWage { get; set; }
        public bool FirstAid { get; set; }
    }
}
