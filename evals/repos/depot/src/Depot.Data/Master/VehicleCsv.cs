using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;

namespace Depot.Data
{
    /// <summary>The exchange file for vehicles.</summary>
    public static class VehicleCsv
    {
        static readonly string[] Header = { "id", "plate", "loadKilos", "pallets", "inspectionFrom", "inspectionUntil", "electric", "active" };

        public static void Write(TextWriter writer, IEnumerable<Vehicle> items)
        {
            writer.Write(Csv.Line(Header) + "\n");
            foreach (var vehicle in items)
            {
                writer.Write(Csv.Line(new[]
                {
                    vehicle.Id,
                    vehicle.Plate,
                    Csv.Text(vehicle.LoadKilos),
                    Csv.Text(vehicle.Pallets),
                    Csv.Text(vehicle.InspectionFrom),
                    Csv.Text(vehicle.InspectionUntil),
                    Csv.Text(vehicle.Electric),
                    Csv.Text(vehicle.Active),
                }) + "\n");
            }
        }

        public static IReadOnlyList<Vehicle> Read(TextReader reader) =>
            Csv.Rows(reader).Select(row => new Vehicle(row.Text("id"))
            {
                Plate = row.Text("plate"),
                LoadKilos = row.Amount("loadKilos"),
                Pallets = row.Whole("pallets"),
                InspectionFrom = row.Date("inspectionFrom"),
                InspectionUntil = row.Date("inspectionUntil"),
                Electric = row.Flag("electric"),
                Active = row.Flag("active"),
            }).ToList();
    }
}
