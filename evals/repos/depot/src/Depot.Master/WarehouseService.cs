using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires warehouses.</summary>
    public sealed class WarehouseService
    {
        readonly WarehouseRepository _items;
        readonly IdGenerator _ids;

        public WarehouseService(WarehouseRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("WAR");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Warehouse warehouse)
        {
            var problems = WarehouseValidator.Check(warehouse);
            if (problems.Count > 0) throw new DomainException("WAREHOUSE_INVALID", string.Join(" ", problems));
            if (_items.FindByCode(warehouse.Code) is { } other && other.Id != warehouse.Id && other.Active)
            {
                throw new DomainException("WAREHOUSE_EXISTS", $"{other.Id} already has the code {warehouse.Code}.");
            }

            _items.Save(warehouse);
        }

        public void Retire(string id)
        {
            var warehouse = _items.Get(id);
            if (!warehouse.Active) throw new DomainException("WAREHOUSE_RETIRED", $"{warehouse.Id} is already retired.");
            warehouse.Active = false;
            _items.Save(warehouse);
        }

        public void Restore(string id)
        {
            var warehouse = _items.Get(id);
            warehouse.Active = true;
            Save(warehouse);
        }

        public string Export()
        {
            var writer = new StringWriter();
            WarehouseCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = WarehouseCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => WarehouseValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("WAREHOUSE_IMPORT", string.Join("\n", wrong));
            foreach (var warehouse in read) Save(warehouse);
            return read.Count;
        }
    }
}
