using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for routes.</summary>
    public static class RouteCsv
    {
        static readonly string[] Header = { "id", "code", "weekday", "stops", "kilometers", "overnight", "active" };

        public static void Write(TextWriter writer, IEnumerable<Route> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var route in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    route.Id,
                    route.Code,
                    Csv.Text(route.Weekday),
                    Csv.Text(route.Stops),
                    Csv.Text(route.Kilometers),
                    Csv.Text(route.Overnight),
                    Csv.Text(route.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Route> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Route(row.Text("id"))
            {
                Code = row.Text("code"),
                Weekday = row.Whole("weekday"),
                Stops = row.Whole("stops"),
                Kilometers = row.Amount("kilometers"),
                Overnight = row.Flag("overnight"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
