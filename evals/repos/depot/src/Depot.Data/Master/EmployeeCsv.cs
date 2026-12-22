using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for employees.</summary>
    public static class EmployeeCsv
    {
        static readonly string[] Header = { "id", "name", "email", "shift", "hourlyWage", "firstAid", "active" };

        public static void Write(TextWriter writer, IEnumerable<Employee> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var employee in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    employee.Id,
                    employee.Name,
                    employee.Email,
                    Csv.Text(employee.Shift),
                    Csv.Text(employee.HourlyWage),
                    Csv.Text(employee.FirstAid),
                    Csv.Text(employee.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Employee> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Employee(row.Text("id"))
            {
                Name = row.Text("name"),
                Email = row.Text("email"),
                Shift = row.Whole("shift"),
                HourlyWage = row.Amount("hourlyWage"),
                FirstAid = row.Flag("firstAid"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
