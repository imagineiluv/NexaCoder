using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for suppliers.</summary>
    public static class SupplierCsv
    {
        static readonly string[] Header = { "id", "name", "email", "leadDays", "minimumOrder", "preferred", "active" };

        public static void Write(TextWriter writer, IEnumerable<Supplier> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var supplier in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    supplier.Id,
                    supplier.Name,
                    supplier.Email,
                    Csv.Text(supplier.LeadDays),
                    Csv.Text(supplier.MinimumOrder),
                    Csv.Text(supplier.Preferred),
                    Csv.Text(supplier.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Supplier> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Supplier(row.Text("id"))
            {
                Name = row.Text("name"),
                Email = row.Text("email"),
                LeadDays = row.Whole("leadDays"),
                MinimumOrder = row.Amount("minimumOrder"),
                Preferred = row.Flag("preferred"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
