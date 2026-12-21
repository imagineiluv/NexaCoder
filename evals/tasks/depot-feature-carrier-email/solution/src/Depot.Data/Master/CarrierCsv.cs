using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for carriers.</summary>
    public static class CarrierCsv
    {
        static readonly string[] Header = { "id", "name", "phone", "email", "maxKilos", "feePerParcel", "weekends", "active" };

        public static void Write(TextWriter writer, IEnumerable<Carrier> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var carrier in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    carrier.Id,
                    carrier.Name,
                    carrier.Phone,
                    carrier.Email,
                    Csv.Text(carrier.MaxKilos),
                    Csv.Text(carrier.FeePerParcel),
                    Csv.Text(carrier.Weekends),
                    Csv.Text(carrier.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Carrier> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Carrier(row.Text("id"))
            {
                Name = row.Text("name"),
                Phone = row.Text("phone"),
                Email = row.Text("email"),
                MaxKilos = row.Amount("maxKilos"),
                FeePerParcel = row.Amount("feePerParcel"),
                Weekends = row.Flag("weekends"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
