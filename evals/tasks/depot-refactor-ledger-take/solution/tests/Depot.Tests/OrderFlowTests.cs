using System;
using System.IO;
using System.Linq;
using Depot.App;
using Depot.Core;
using Depot.Orders;
using Depot.Stock;
using Xunit;

namespace Depot.Tests
{
    public class OrderFlowTests
    {
        static DepotHost Host(int month = 3)
        {
            var host = new DepotHost(new FixedClock(new DateTime(2026, month, 2, 9, 0, 0)), new Settings(_ => null));
            SampleData.Fill(host);
            return host;
        }

        static Order Place(DepotHost host, string customer, string product, int quantity, PaymentMethod method = PaymentMethod.Card) =>
            host.Orders.Place(customer, new[] { new OrderRequestLine(product, quantity) }, method);

        [Fact]
        public void An_order_is_reserved_invoiced_and_paid_at_once()
        {
            var host = Host();
            var order = Place(host, "C1", "P2", 2);
            Assert.Equal(OrderStatus.Paid, order.Status);
            var invoice = host.Invoices.Get(order.InvoiceId!);
            // 64,000 of goods, 3,000 + 3 kilos x 400 for shipping, 10 % tax.
            Assert.Equal((64_000m, 0m, 4_200m, 6_820m), (invoice.Goods, invoice.Discount, invoice.Shipping, invoice.Tax));
            Assert.Equal(640, host.Customers.Get("C1").Points);
            Assert.Equal("[" + order.Id + "] Payment received", host.Outbox.Messages.Single().Subject);
        }

        [Fact]
        public void Discounts_are_added_up_to_the_maximum()
        {
            var host = Host(month: 7);
            var order = Place(host, "C3", "P1", 50);
            // 5 (gold) + 4 (volume) + 5 (July) = 14, at most 12 %; free shipping but the island surcharge.
            var invoice = host.Invoices.Get(order.InvoiceId!);
            Assert.Equal((250_000m, 30_000m, 5_000m, 22_500m), (invoice.Goods, invoice.Discount, invoice.Shipping, invoice.Tax));
        }

        [Fact]
        public void Tax_free_goods_only_pay_tax_on_shipping()
        {
            var host = Host();
            var invoice = host.Invoices.Get(Place(host, "C1", "P3", 1).InvoiceId!);
            Assert.Equal(700m, invoice.Tax);
        }

        [Fact]
        public void An_order_waits_for_stock_and_goes_on_when_it_arrives()
        {
            var host = Host();
            var order = Place(host, "C1", "P2", 25);
            Assert.Equal(OrderStatus.Waiting, order.Status);
            host.Ledger.Receive("P2", 10, "delivery");
            Assert.Equal(OrderStatus.Paid, order.Status);
        }

        [Fact]
        public void Credit_is_refused_over_the_limit()
        {
            var host = Host();
            Assert.Equal(OrderStatus.Paid, Place(host, "C1", "P2", 10, PaymentMethod.Credit).Status);
            Assert.Equal(OrderStatus.Reserved, Place(host, "C1", "P2", 9, PaymentMethod.Credit).Status);
            Assert.Contains(host.Outbox.Messages, m => m.To == "accounts@depot.example" && m.Subject.Contains("C1"));
        }

        [Fact]
        public void The_credit_limit_follows_the_grade_the_agreement_and_overdue_invoices()
        {
            var host = Host();
            var customer = host.Customers.Get("C2");
            Assert.Equal(2_000_000m, host.Credit.LimitFor(customer));
            customer.AgreedCreditLimit = 100m;
            Assert.Equal(100m, host.Credit.LimitFor(customer));
            customer.OldestDueDate = host.Clock.Now.AddDays(-31);
            Assert.Equal(0m, host.Credit.LimitFor(customer));
        }

        [Fact]
        public void Cancelling_gives_back_stock_points_and_credit()
        {
            var host = Host();
            var order = Place(host, "C1", "P2", 2, PaymentMethod.Credit);
            var customer = host.Customers.Get("C1");
            Assert.True(customer.Outstanding > 0);
            host.Orders.Cancel(order.Id, "changed mind");
            Assert.Equal((0m, 0, 20), (customer.Outstanding, customer.Points, host.Ledger.Available("P2")));
        }

        [Fact]
        public void Shipping_takes_the_goods_and_low_stock_is_ordered_once()
        {
            var host = Host();
            Place(host, "C1", "P2", 16);
            Assert.Single(host.Shipments.ShipPaid());
            Assert.Equal((4, 4), (host.Ledger.OnHand("P2"), host.Ledger.Available("P2")));
            Assert.Equal(new PurchaseRequested("P2", 6, "S2"), Assert.Single(host.Purchases.Requests));
            host.Ledger.Withdraw("P2", 1, "broken");
            Assert.Single(host.Purchases.Requests);
        }

        [Fact]
        public void Returns_cost_a_fee_unless_damaged()
        {
            var host = Host();
            var order = Place(host, "C1", "P2", 2);
            host.Shipments.ShipPaid();
            Assert.Equal(28_800m, host.Returns.Accept(order.Id, "P2", 1, damaged: false).Refund);
            Assert.Equal(32_000m, host.Returns.Accept(order.Id, "P2", 1, damaged: true).Refund);
            Assert.Equal(19, host.Ledger.OnHand("P2"));
        }

        [Fact]
        public void A_count_corrects_the_ledger()
        {
            var host = Host();
            Assert.Equal(new CountDifference("P2", 20, 18), Assert.Single(new StockCount(host.Ledger).Apply(new System.Collections.Generic.Dictionary<string, int> { ["P1"] = 200, ["P2"] = 18 })));
            Assert.Equal(18, host.Ledger.OnHand("P2"));
        }

        [Fact]
        public void The_grade_follows_a_year_of_payments()
        {
            var host = Host();
            for (int i = 0; i < 2; i++) Place(host, "C1", "P1", 100, PaymentMethod.Card);
            Assert.Equal(new[] { "C1", "C2", "C3" }, host.Grades.Run().ToArray());
            Assert.Equal(CustomerGrade.Silver, host.Customers.Get("C1").Grade);
        }

        [Fact]
        public void The_reports_show_sales_stock_and_debts()
        {
            var host = Host();
            Place(host, "C1", "P1", 3, PaymentMethod.Credit);
            var today = host.Clock.Now.Date;
            Assert.Equal("product,name,quantity,amount\nP1,Paper A4,3,15000\n", host.Sales.Csv(today, today));
            Assert.Contains("points 150", host.Statements.Text("C1"));
            Assert.Equal(3, host.Stock.Rows().Single(r => r.ProductId == "P1").Reserved);
        }

        [Fact]
        public void The_console_takes_orders()
        {
            var output = new StringWriter();
            var commands = new Commands(Host(), output);
            commands.Run("order C1 card P1=2 P2=1");
            commands.Run("order nobody card P1");
            Assert.False(commands.Run("quit"));
            Assert.Contains("ORD-20260302-0001: Paid", output.ToString());
            Assert.Contains("NOT_FOUND: Customer nobody does not exist.", output.ToString());
        }

        [Fact]
        public void Settings_come_from_the_environment_then_the_file_then_the_defaults()
        {
            var settings = new Settings(name => name == "DEPOT_TAX_PERCENT" ? "8" : null);
            settings.Load(new StringReader("# comment\n[shipping]\nbase = 2500\n[tax]\npercent = 9\n"));
            Assert.Equal((8m, 2500m, 400m), (settings.Number("tax.percent"), settings.Number("shipping.base"), settings.Number("shipping.perKilo")));
        }
    }
}
