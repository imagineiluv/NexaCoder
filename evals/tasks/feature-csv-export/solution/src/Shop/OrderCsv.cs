using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shop
{
    /// <summary>Writes orders as CSV (RFC 4180).</summary>
    public static class OrderCsv
    {
        public static string Write(IEnumerable<Order> orders)
        {
            var text = new StringBuilder("Customer,Product,Price,Quantity\r\n");
            foreach (var order in orders)
            {
                foreach (var line in order.Lines)
                {
                    text.Append(Quote(order.Customer.Name)).Append(',').Append(Quote(line.Product)).Append(',')
                        .Append(line.Price.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(line.Quantity.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                }
            }

            return text.ToString();
        }

        static string Quote(string value) =>
            value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
