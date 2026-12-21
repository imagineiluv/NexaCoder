using Depot.Core;

namespace Depot.Orders
{
    /// <summary>How much a customer may owe.</summary>
    public sealed class CreditPolicy
    {
        readonly Settings _settings;
        readonly IClock _clock;

        public CreditPolicy(Settings settings, IClock clock)
        {
            _settings = settings;
            _clock = clock;
        }

        /// <summary>Nothing while an invoice is overdue too long, else the agreed limit, else the limit of the grade.</summary>
        public decimal LimitFor(Customer customer)
        {
            if (customer.OldestDueDate is { } due && (_clock.Now.Date - due.Date).TotalDays > _settings.Whole("credit.overdueDays")) return 0;
            if (customer.AgreedCreditLimit is { } agreed) return agreed;
            var key = "credit.limit." + customer.Grade.ToString().ToLowerInvariant();
            return _settings.Number(_settings.Find(key) is null ? "credit.limit.default" : key);
        }

        public bool Allows(Customer customer, decimal amount) => customer.Outstanding + amount <= LimitFor(customer);
    }
}
