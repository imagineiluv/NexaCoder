namespace Shop
{
    public enum CustomerGrade
    {
        Basic,
        Silver,
        Gold,
    }

    public sealed class Customer
    {
        public Customer(string name, CustomerGrade grade = CustomerGrade.Basic)
        {
            Name = name;
            Grade = grade;
        }

        public string Name { get; }

        public CustomerGrade Grade { get; internal set; }

        /// <summary>Everything the customer has paid so far.</summary>
        public decimal TotalSpent { get; internal set; } = 0.0;
    }
}
