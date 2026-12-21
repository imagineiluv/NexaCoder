using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for equipments.</summary>
    public static class EquipmentCsv
    {
        static readonly string[] Header = { "id", "serial", "kind", "bought", "warrantyUntil", "price", "rented", "active" };

        public static void Write(TextWriter writer, IEnumerable<Equipment> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var equipment in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    equipment.Id,
                    equipment.Serial,
                    equipment.Kind,
                    Csv.Text(equipment.Bought),
                    Csv.Text(equipment.WarrantyUntil),
                    Csv.Text(equipment.Price),
                    Csv.Text(equipment.Rented),
                    Csv.Text(equipment.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Equipment> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Equipment(row.Text("id"))
            {
                Serial = row.Text("serial"),
                Kind = row.Text("kind"),
                Bought = row.Date("bought"),
                WarrantyUntil = row.Date("warrantyUntil"),
                Price = row.Amount("price"),
                Rented = row.Flag("rented"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
