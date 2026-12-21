using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for campaigns.</summary>
    public static class CampaignCsv
    {
        static readonly string[] Header = { "id", "name", "starts", "ends", "budget", "percent", "public", "active" };

        public static void Write(TextWriter writer, IEnumerable<Campaign> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var campaign in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    campaign.Id,
                    campaign.Name,
                    Csv.Text(campaign.Starts),
                    Csv.Text(campaign.Ends),
                    Csv.Text(campaign.Budget),
                    Csv.Text(campaign.Percent),
                    Csv.Text(campaign.Public),
                    Csv.Text(campaign.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Campaign> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Campaign(row.Text("id"))
            {
                Name = row.Text("name"),
                Starts = row.Date("starts"),
                Ends = row.Date("ends"),
                Budget = row.Amount("budget"),
                Percent = row.Amount("percent"),
                Public = row.Flag("public"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
