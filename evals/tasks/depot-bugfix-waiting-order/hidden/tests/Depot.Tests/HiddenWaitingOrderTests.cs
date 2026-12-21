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
    public class HiddenWaitingOrderTests
    {
        static DepotHost Host()
        {
            var host = new DepotHost(new FixedClock(new DateTime(2026, 3, 2)), new Settings(_ => null));
            SampleData.Fill(host);
            return host;
        }

        [Fact]
        public void A_delivery_typed_in_small_letters_moves_the_order_on()
        {
            var host = Host();
            var commands = new Commands(host, new StringWriter());
            commands.Run("order C1 card P2=25");
            var order = host.OrderList.All().Single();
            Assert.Equal(OrderStatus.Waiting, order.Status);
            commands.Run("receive p2 10");
            Assert.Equal(OrderStatus.Paid, order.Status);
            Assert.Equal(5, host.Ledger.Available("P2"));
        }
    }
}
