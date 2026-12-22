using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for warehouses.</summary>
    public static class WarehouseCsv
    {
        static readonly string[] Header = { "id", "code", "city", "doors", "squareMeters", "cooled", "active" };

        public static void Write(TextWriter writer, IEnumerable<Warehouse> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var warehouse in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    warehouse.Id,
                    warehouse.Code,
                    warehouse.City,
                    Csv.Text(warehouse.Doors),
                    Csv.Text(warehouse.SquareMeters),
                    Csv.Text(warehouse.Cooled),
                    Csv.Text(warehouse.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Warehouse> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Warehouse(row.Text("id"))
            {
                Code = row.Text("code"),
                City = row.Text("city"),
                Doors = row.Whole("doors"),
                SquareMeters = row.Amount("squareMeters"),
                Cooled = row.Flag("cooled"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
