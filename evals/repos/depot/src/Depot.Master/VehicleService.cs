using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires vehicles.</summary>
    public sealed class VehicleService
    {
        readonly VehicleRepository _items;
        readonly IdGenerator _ids;

        public VehicleService(VehicleRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("VEH");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Vehicle vehicle)
        {
            var problems = VehicleValidator.Check(vehicle);
            if (problems.Count > 0) throw new DomainException("VEHICLE_INVALID", string.Join(" ", problems));
            if (_items.FindByPlate(vehicle.Plate) is { } other && other.Id != vehicle.Id && other.Active)
            {
                throw new DomainException("VEHICLE_EXISTS", $"{other.Id} already has the plate {vehicle.Plate}.");
            }

            _items.Save(vehicle);
        }

        public void Retire(string id)
        {
            var vehicle = _items.Get(id);
            if (!vehicle.Active) throw new DomainException("VEHICLE_RETIRED", $"{vehicle.Id} is already retired.");
            vehicle.Active = false;
            _items.Save(vehicle);
        }

        public void Restore(string id)
        {
            var vehicle = _items.Get(id);
            vehicle.Active = true;
            Save(vehicle);
        }

        public string Export()
        {
            var writer = new StringWriter();
            VehicleCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = VehicleCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => VehicleValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("VEHICLE_IMPORT", string.Join("\n", wrong));
            foreach (var vehicle in read) Save(vehicle);
            return read.Count;
        }
    }
}
