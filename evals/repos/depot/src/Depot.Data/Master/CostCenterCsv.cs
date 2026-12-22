using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for costcenters.</summary>
    public static class CostCenterCsv
    {
        static readonly string[] Header = { "id", "code", "name", "managerId", "yearBudget", "closed", "active" };

        public static void Write(TextWriter writer, IEnumerable<CostCenter> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var costCenter in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    costCenter.Id,
                    costCenter.Code,
                    costCenter.Name,
                    costCenter.ManagerId,
                    Csv.Text(costCenter.YearBudget),
                    Csv.Text(costCenter.Closed),
                    Csv.Text(costCenter.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<CostCenter> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new CostCenter(row.Text("id"))
            {
                Code = row.Text("code"),
                Name = row.Text("name"),
                ManagerId = row.Text("managerId"),
                YearBudget = row.Amount("yearBudget"),
                Closed = row.Flag("closed"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
