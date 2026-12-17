namespace Shop
{
    /// <summary>Keeps track of what customers spend and of their grade.</summary>
    public sealed class CustomerService
    {
        public const decimal SilverFrom = 300000m;
        public const decimal GoldFrom = 1000000m;

        /// <summary>Adds a paid amount to the customer's total, then updates the grade.</summary>
        public void RecordPurchase(Customer customer, decimal amount)
        {
            customer.TotalSpent += amount;
            Promote(customer);
        }

        static void Promote(Customer customer)
        {
            if (customer.TotalSpent >= GoldFrom) customer.Grade = CustomerGrade.Gold;
            else if (customer.TotalSpent >= SilverFrom && customer.Grade == CustomerGrade.Basic) customer.Grade = CustomerGrade.Silver;
        }
    }
}
