using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires suppliers.</summary>
    public sealed class SupplierService
    {
        readonly SupplierRepository _items;
        readonly IdGenerator _ids;

        public SupplierService(SupplierRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("SUP");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Supplier supplier)
        {
            var problems = SupplierValidator.Check(supplier);
            if (problems.Count > 0) throw new DomainException("SUPPLIER_INVALID", string.Join(" ", problems));
            if (_items.FindByName(supplier.Name) is { } other && other.Id != supplier.Id && other.Active)
            {
                throw new DomainException("SUPPLIER_EXISTS", $"{other.Id} already has the name {supplier.Name}.");
            }

            _items.Save(supplier);
        }

        public void Retire(string id)
        {
            var supplier = _items.Get(id);
            if (!supplier.Active) throw new DomainException("SUPPLIER_RETIRED", $"{supplier.Id} is already retired.");
            supplier.Active = false;
            _items.Save(supplier);
        }

        public void Restore(string id)
        {
            var supplier = _items.Get(id);
            supplier.Active = true;
            Save(supplier);
        }

        public string Export()
        {
            var writer = new StringWriter();
            SupplierCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = SupplierCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => SupplierValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("SUPPLIER_IMPORT", string.Join("\n", wrong));
            foreach (var supplier in read) Save(supplier);
            return read.Count;
        }
    }
}
