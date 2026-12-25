using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Shop
{
    /// <summary>Prices by product, kept in a text file with one "product;price;valid from" line for each.</summary>
    public sealed class PriceList
    {
        readonly SortedDictionary<string, (decimal Price, DateTime From)> _prices = new(StringComparer.OrdinalIgnoreCase);

        public decimal PriceOf(string product) => _prices[product].Price;

        public DateTime ValidFrom(string product) => _prices[product].From;

        public void Set(string product, decimal price, DateTime from) => _prices[product] = (price, from.Date);

        public static PriceList Read(TextReader reader)
        {
            var list = new PriceList();
            while (reader.ReadLine() is { } line)
            {
                if (line.Trim().Length == 0) continue;
                var parts = line.Split(';').Select(p => p.Trim()).ToArray();
                list.Set(parts[0], decimal.Parse(parts[1], CultureInfo.InvariantCulture), DateTime.Parse(parts[2], CultureInfo.InvariantCulture));
            }

            return list;
        }

        public void Write(TextWriter writer)
        {
            foreach (var pair in _prices) writer.WriteLine(FormattableString.Invariant($"{pair.Key};{pair.Value.Price};{pair.Value.From:yyyy/MM/dd}"));
        }
    }
}
