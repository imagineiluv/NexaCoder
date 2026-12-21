using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for shelfs.</summary>
    public static class ShelfCsv
    {
        static readonly string[] Header = { "id", "code", "zoneId", "level", "maxKilos", "blocked", "active" };

        public static void Write(TextWriter writer, IEnumerable<Shelf> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var shelf in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    shelf.Id,
                    shelf.Code,
                    shelf.ZoneId,
                    Csv.Text(shelf.Level),
                    Csv.Text(shelf.MaxKilos),
                    Csv.Text(shelf.Blocked),
                    Csv.Text(shelf.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Shelf> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Shelf(row.Text("id"))
            {
                Code = row.Text("code"),
                ZoneId = row.Text("zoneId"),
                Level = row.Whole("level"),
                MaxKilos = row.Amount("maxKilos"),
                Blocked = row.Flag("blocked"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
