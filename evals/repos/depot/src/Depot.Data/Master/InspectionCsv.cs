using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for inspections.</summary>
    public static class InspectionCsv
    {
        static readonly string[] Header = { "id", "number", "subject", "done", "nextDue", "score", "passed", "active" };

        public static void Write(TextWriter writer, IEnumerable<Inspection> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var inspection in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    inspection.Id,
                    inspection.Number,
                    inspection.Subject,
                    Csv.Text(inspection.Done),
                    Csv.Text(inspection.NextDue),
                    Csv.Text(inspection.Score),
                    Csv.Text(inspection.Passed),
                    Csv.Text(inspection.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Inspection> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Inspection(row.Text("id"))
            {
                Number = row.Text("number"),
                Subject = row.Text("subject"),
                Done = row.Date("done"),
                NextDue = row.Date("nextDue"),
                Score = row.Whole("score"),
                Passed = row.Flag("passed"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
