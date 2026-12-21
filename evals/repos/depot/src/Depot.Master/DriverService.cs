using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires drivers.</summary>
    public sealed class DriverService
    {
        readonly DriverRepository _items;
        readonly IdGenerator _ids;

        public DriverService(DriverRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("DRI");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Driver driver)
        {
            var problems = DriverValidator.Check(driver);
            if (problems.Count > 0) throw new DomainException("DRIVER_INVALID", string.Join(" ", problems));
            if (_items.FindByName(driver.Name) is { } other && other.Id != driver.Id && other.Active)
            {
                throw new DomainException("DRIVER_EXISTS", $"{other.Id} already has the name {driver.Name}.");
            }

            _items.Save(driver);
        }

        public void Retire(string id)
        {
            var driver = _items.Get(id);
            if (!driver.Active) throw new DomainException("DRIVER_RETIRED", $"{driver.Id} is already retired.");
            driver.Active = false;
            _items.Save(driver);
        }

        public void Restore(string id)
        {
            var driver = _items.Get(id);
            driver.Active = true;
            Save(driver);
        }

        public string Export()
        {
            var writer = new StringWriter();
            DriverCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = DriverCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => DriverValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("DRIVER_IMPORT", string.Join("\n", wrong));
            foreach (var driver in read) Save(driver);
            return read.Count;
        }
    }
}
