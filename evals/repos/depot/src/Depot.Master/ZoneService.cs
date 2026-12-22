using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires zones.</summary>
    public sealed class ZoneService
    {
        readonly ZoneRepository _items;
        readonly IdGenerator _ids;

        public ZoneService(ZoneRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("ZON");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Zone zone)
        {
            var problems = ZoneValidator.Check(zone);
            if (problems.Count > 0) throw new DomainException("ZONE_INVALID", string.Join(" ", problems));
            if (_items.FindByCode(zone.Code) is { } other && other.Id != zone.Id && other.Active)
            {
                throw new DomainException("ZONE_EXISTS", $"{other.Id} already has the code {zone.Code}.");
            }

            _items.Save(zone);
        }

        public void Retire(string id)
        {
            var zone = _items.Get(id);
            if (!zone.Active) throw new DomainException("ZONE_RETIRED", $"{zone.Id} is already retired.");
            zone.Active = false;
            _items.Save(zone);
        }

        public void Restore(string id)
        {
            var zone = _items.Get(id);
            zone.Active = true;
            Save(zone);
        }

        public string Export()
        {
            var writer = new StringWriter();
            ZoneCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = ZoneCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => ZoneValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("ZONE_IMPORT", string.Join("\n", wrong));
            foreach (var zone in read) Save(zone);
            return read.Count;
        }
    }
}
