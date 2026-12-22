using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires carriers.</summary>
    public sealed class CarrierService
    {
        readonly CarrierRepository _items;
        readonly IdGenerator _ids;

        public CarrierService(CarrierRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("CAR");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Carrier carrier)
        {
            var problems = CarrierValidator.Check(carrier);
            if (problems.Count > 0) throw new DomainException("CARRIER_INVALID", string.Join(" ", problems));
            if (_items.FindByName(carrier.Name) is { } other && other.Id != carrier.Id && other.Active)
            {
                throw new DomainException("CARRIER_EXISTS", $"{other.Id} already has the name {carrier.Name}.");
            }

            _items.Save(carrier);
        }

        public void Retire(string id)
        {
            var carrier = _items.Get(id);
            if (!carrier.Active) throw new DomainException("CARRIER_RETIRED", $"{carrier.Id} is already retired.");
            carrier.Active = false;
            _items.Save(carrier);
        }

        public void Restore(string id)
        {
            var carrier = _items.Get(id);
            carrier.Active = true;
            Save(carrier);
        }

        public string Export()
        {
            var writer = new StringWriter();
            CarrierCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = CarrierCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => CarrierValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("CARRIER_IMPORT", string.Join("\n", wrong));
            foreach (var carrier in read) Save(carrier);
            return read.Count;
        }
    }
}
