using System;
using System.IO;
using System.Linq;
using Depot.App;
using Depot.Core;
using Depot.Data;
using Depot.Master;
using Depot.Orders;
using Xunit;

namespace Depot.Tests
{
    public class HiddenDueDateTests
    {
        static DepotHost Host()
        {
            var host = new DepotHost(new FixedClock(new DateTime(2026, 3, 2)), new Settings(_ => null));
            SampleData.Fill(host);
            return host;
        }

        static Order Credit(DepotHost host) => host.Orders.Place("C2", new[] { new OrderRequestLine("P1", 2) }, PaymentMethod.Credit);

        [Fact]
        public void The_due_date_of_the_order_that_is_left_counts()
        {
            var host = Host();
            var first = Credit(host);
            ((FixedClock)host.Clock).Advance(TimeSpan.FromDays(10));
            var second = Credit(host);
            host.Orders.Cancel(first.Id, "test");
            var customer = host.Customers.Get("C2");
            Assert.Equal(host.Invoices.Get(second.InvoiceId!).DueDate, customer.OldestDueDate);
            ((FixedClock)host.Clock).Advance(TimeSpan.FromDays(40));
            Assert.Equal(2_000_000m, host.Credit.LimitFor(customer));
        }

        [Fact]
        public void Cancelling_the_later_order_keeps_the_first_date()
        {
            var host = Host();
            var first = Credit(host);
            ((FixedClock)host.Clock).Advance(TimeSpan.FromDays(10));
            host.Orders.Cancel(Credit(host).Id, "test");
            Assert.Equal(host.Invoices.Get(first.InvoiceId!).DueDate, host.Customers.Get("C2").OldestDueDate);
        }
    }
}
