using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for contracts.</summary>
    public static class ContractCsv
    {
        static readonly string[] Header = { "id", "number", "supplierId", "start", "end", "discountPercent", "exclusive", "active" };

        public static void Write(TextWriter writer, IEnumerable<Contract> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var contract in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    contract.Id,
                    contract.Number,
                    contract.SupplierId,
                    Csv.Text(contract.Start),
                    Csv.Text(contract.End),
                    Csv.Text(contract.DiscountPercent),
                    Csv.Text(contract.Exclusive),
                    Csv.Text(contract.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Contract> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Contract(row.Text("id"))
            {
                Number = row.Text("number"),
                SupplierId = row.Text("supplierId"),
                Start = row.Date("start"),
                End = row.Date("end"),
                DiscountPercent = row.Amount("discountPercent"),
                Exclusive = row.Flag("exclusive"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
