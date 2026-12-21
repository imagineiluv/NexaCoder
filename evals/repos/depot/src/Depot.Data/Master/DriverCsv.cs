using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for drivers.</summary>
    public static class DriverCsv
    {
        static readonly string[] Header = { "id", "name", "licenseClass", "licenseFrom", "licenseUntil", "forklift", "active" };

        public static void Write(TextWriter writer, IEnumerable<Driver> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var driver in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    driver.Id,
                    driver.Name,
                    driver.LicenseClass,
                    Csv.Text(driver.LicenseFrom),
                    Csv.Text(driver.LicenseUntil),
                    Csv.Text(driver.Forklift),
                    Csv.Text(driver.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Driver> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Driver(row.Text("id"))
            {
                Name = row.Text("name"),
                LicenseClass = row.Text("licenseClass"),
                LicenseFrom = row.Date("licenseFrom"),
                LicenseUntil = row.Date("licenseUntil"),
                Forklift = row.Flag("forklift"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
