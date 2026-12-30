using System.Globalization;
using System.Threading;
using Xunit;

namespace Shop.Tests
{
    public class HiddenOrderCsvTests
    {
        static Order Of(string customer, params OrderLine[] lines)
        {
            var order = new Order(new Customer(customer));
            order.Lines.AddRange(lines);
            return order;
        }

        [Fact]
        public void One_line_for_each_order_line() => Assert.Equal(
            "Customer,Product,Price,Quantity\r\nKim,Pen,1000,3\r\nKim,Note,2500,2\r\nLee,Pen,1000,1\r\n",
            OrderCsv.Write(new[] { Of("Kim", new OrderLine("Pen", 1000m, 3), new OrderLine("Note", 2500m, 2)), Of("Park"), Of("Lee", new OrderLine("Pen", 1000m, 1)) }));

        [Fact]
        public void Special_characters_are_quoted() => Assert.Equal(
            "Customer,Product,Price,Quantity\r\n\"Kim, Inc.\",\"3\"\" \"\"round\"\" pipe\",10,1\r\nLee,\"two\nlines\",20,1\r\n",
            OrderCsv.Write(new[] { Of("Kim, Inc.", new OrderLine("3\" \"round\" pipe", 10m, 1)), Of("Lee", new OrderLine("two\nlines", 20m, 1)) }));

        [Fact]
        public void Prices_do_not_depend_on_the_culture()
        {
            var before = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
            try { Assert.EndsWith("\r\nKim,Pen,1.25,2\r\n", OrderCsv.Write(new[] { Of("Kim", new OrderLine("Pen", 1.25m, 2)) })); }
            finally { Thread.CurrentThread.CurrentCulture = before; }
        }
    }
}
