using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for holidaies.</summary>
    public static class HolidayCsv
    {
        static readonly string[] Header = { "id", "name", "first", "last", "region", "yearly", "active" };

        public static void Write(TextWriter writer, IEnumerable<Holiday> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var holiday in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    holiday.Id,
                    holiday.Name,
                    Csv.Text(holiday.First),
                    Csv.Text(holiday.Last),
                    holiday.Region,
                    Csv.Text(holiday.Yearly),
                    Csv.Text(holiday.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Holiday> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Holiday(row.Text("id"))
            {
                Name = row.Text("name"),
                First = row.Date("first"),
                Last = row.Date("last"),
                Region = row.Text("region"),
                Yearly = row.Flag("yearly"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
