using System.Collections.Generic;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Orders
{
    /// <summary>The yearly review: the grade follows what the customer paid in the last 365 days.</summary>
    public sealed class GradeReview
    {
        const decimal SilverFrom = 1_000_000m;
        const decimal GoldFrom = 5_000_000m;

        readonly CustomerRepository _customers;
        readonly OrderRepository _orders;
        readonly IClock _clock;

        public GradeReview(CustomerRepository customers, OrderRepository orders, IClock clock)
        {
            _customers = customers;
            _orders = orders;
            _clock = clock;
        }

        /// <summary>Returns the ids of the customers whose grade changed.</summary>
        public IReadOnlyList<string> Run()
        {
            var since = _clock.Now.AddDays(-365);
            var changed = new List<string>();
            foreach (var customer in _customers.All().Where(c => c.Active).ToList())
            {
                decimal spent = _orders.Of(customer.Id)
                    .Where(o => o.PaidAt >= since && o.Status != OrderStatus.Cancelled)
                    .Sum(o => o.Lines.Sum(l => l.Amount));
                var grade = spent >= GoldFrom ? CustomerGrade.Gold : spent >= SilverFrom ? CustomerGrade.Silver : CustomerGrade.Basic;
                if (grade == customer.Grade) continue;
                customer.Grade = grade;
                _customers.Save(customer);
                changed.Add(customer.Id);
            }

            return changed;
        }
    }
}
