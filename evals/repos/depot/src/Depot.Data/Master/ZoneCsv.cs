using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for zones.</summary>
    public static class ZoneCsv
    {
        static readonly string[] Header = { "id", "code", "warehouseId", "aisles", "celsius", "restricted", "active" };

        public static void Write(TextWriter writer, IEnumerable<Zone> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var zone in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    zone.Id,
                    zone.Code,
                    zone.WarehouseId,
                    Csv.Text(zone.Aisles),
                    Csv.Text(zone.Celsius),
                    Csv.Text(zone.Restricted),
                    Csv.Text(zone.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Zone> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Zone(row.Text("id"))
            {
                Code = row.Text("code"),
                WarehouseId = row.Text("warehouseId"),
                Aisles = row.Whole("aisles"),
                Celsius = row.Amount("celsius"),
                Restricted = row.Flag("restricted"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
