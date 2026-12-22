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
    public class HiddenCancelReasonTests
    {
        static DepotHost Host()
        {
            var host = new DepotHost(new FixedClock(new DateTime(2026, 3, 2)), new Settings(_ => null));
            SampleData.Fill(host);
            return host;
        }

        static Order Place(DepotHost host, string customer) => host.Orders.Place(customer, new[] { new OrderRequestLine("P1", 1) }, PaymentMethod.Card);

        [Fact]
        public void The_order_keeps_the_reason()
        {
            var host = Host();
            var order = Place(host, "C1");
            Assert.Equal("", order.CancelReason);
            host.Orders.Cancel(order.Id, "too slow");
            Assert.Equal("too slow", order.CancelReason);
        }

        [Fact]
        public void The_statement_lists_the_cancelled_orders_of_the_customer()
        {
            var host = Host();
            var a = Place(host, "C1");
            var b = Place(host, "C1");
            Place(host, "C1");
            var other = Place(host, "C2");
            host.Orders.Cancel(b.Id, "second");
            host.Orders.Cancel(a.Id, "first");
            host.Orders.Cancel(other.Id, "not mine");
            var lines = host.Statements.Text("C1").Replace("\r", "").TrimEnd('\n').Split('\n');
            Assert.Equal(new[] { $"Cancelled {a.Id}: first", $"Cancelled {b.Id}: second" }, lines.Skip(1).Take(lines.Length - 2));
            Assert.StartsWith("Outstanding", lines.Last());
        }
    }
}
