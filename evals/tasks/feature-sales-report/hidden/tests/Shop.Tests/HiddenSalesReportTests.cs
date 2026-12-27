using System.Linq;
using Xunit;

namespace Shop.Tests
{
    public class HiddenSalesReportTests
    {
        static Order Of(OrderStatus status, params OrderLine[] lines)
        {
            var order = new Order(new Customer("Kim")) { Status = status };
            order.Lines.AddRange(lines);
            return order;
        }

        [Fact]
        public void Adds_up_paid_orders_by_product()
        {
            var report = SalesReport.ByProduct(new[]
            {
                Of(OrderStatus.Open, new OrderLine("Pen", 1000m, 100)),
                Of(OrderStatus.Paid, new OrderLine("Pen", 1000m, 3), new OrderLine("Note", 2500m, 2)),
                Of(OrderStatus.Cancelled, new OrderLine("Ink", 9000m, 5)),
                Of(OrderStatus.Paid, new OrderLine("PEN", 900m, 5), new OrderLine("ruler", 500m, 10), new OrderLine("Clip", 50m, 100)),
            });
            Assert.Equal(new[] { "Pen 8 7500", "Clip 100 5000", "Note 2 5000", "ruler 10 5000" }, report.Select(p => $"{p.Product} {p.Quantity} {p.Amount:0}"));
        }

        [Fact]
        public void Is_empty_without_paid_orders() => Assert.Empty(SalesReport.ByProduct(new[] { Of(OrderStatus.Open, new OrderLine("Pen", 1m, 1)) }));
    }
}
