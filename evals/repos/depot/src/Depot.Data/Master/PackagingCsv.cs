using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for packagings.</summary>
    public static class PackagingCsv
    {
        static readonly string[] Header = { "id", "name", "lengthCm", "widthCm", "heightCm", "cost", "reusable", "active" };

        public static void Write(TextWriter writer, IEnumerable<Packaging> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var packaging in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    packaging.Id,
                    packaging.Name,
                    Csv.Text(packaging.LengthCm),
                    Csv.Text(packaging.WidthCm),
                    Csv.Text(packaging.HeightCm),
                    Csv.Text(packaging.Cost),
                    Csv.Text(packaging.Reusable),
                    Csv.Text(packaging.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Packaging> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Packaging(row.Text("id"))
            {
                Name = row.Text("name"),
                LengthCm = row.Amount("lengthCm"),
                WidthCm = row.Amount("widthCm"),
                HeightCm = row.Amount("heightCm"),
                Cost = row.Amount("cost"),
                Reusable = row.Flag("reusable"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
