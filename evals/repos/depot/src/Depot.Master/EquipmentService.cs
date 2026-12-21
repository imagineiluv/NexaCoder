using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires equipments.</summary>
    public sealed class EquipmentService
    {
        readonly EquipmentRepository _items;
        readonly IdGenerator _ids;

        public EquipmentService(EquipmentRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("EQU");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Equipment equipment)
        {
            var problems = EquipmentValidator.Check(equipment);
            if (problems.Count > 0) throw new DomainException("EQUIPMENT_INVALID", string.Join(" ", problems));
            if (_items.FindBySerial(equipment.Serial) is { } other && other.Id != equipment.Id && other.Active)
            {
                throw new DomainException("EQUIPMENT_EXISTS", $"{other.Id} already has the serial {equipment.Serial}.");
            }

            _items.Save(equipment);
        }

        public void Retire(string id)
        {
            var equipment = _items.Get(id);
            if (!equipment.Active) throw new DomainException("EQUIPMENT_RETIRED", $"{equipment.Id} is already retired.");
            equipment.Active = false;
            _items.Save(equipment);
        }

        public void Restore(string id)
        {
            var equipment = _items.Get(id);
            equipment.Active = true;
            Save(equipment);
        }

        public string Export()
        {
            var writer = new StringWriter();
            EquipmentCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = EquipmentCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => EquipmentValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("EQUIPMENT_IMPORT", string.Join("\n", wrong));
            foreach (var equipment in read) Save(equipment);
            return read.Count;
        }
    }
}
