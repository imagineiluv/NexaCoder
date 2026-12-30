using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Shop
{
    /// <summary>Reads deliveries, one "product;quantity" on each line.</summary>
    public static class StockImport
    {
        /// <summary>Adds the deliveries to the stock. Returns the lines that it could not read.</summary>
        public static IReadOnlyList<string> Read(TextReader reader, Inventory inventory)
        {
            var errors = new List<string>();
            int number = 0;
            while (reader.ReadLine() is { } raw)
            {
                number++;
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var parts = line.Split(';');
                if (parts.Length == 2 && parts[0].Trim() is { Length: > 0 } product &&
                    int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int quantity) && quantity > 0)
                    inventory.Add(product, quantity);
                else errors.Add($"{number}: {line}");
            }

            return errors;
        }
    }
}
