using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires inspections.</summary>
    public sealed class InspectionService
    {
        readonly InspectionRepository _items;
        readonly IdGenerator _ids;

        public InspectionService(InspectionRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("INS");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Inspection inspection)
        {
            var problems = InspectionValidator.Check(inspection);
            if (problems.Count > 0) throw new DomainException("INSPECTION_INVALID", string.Join(" ", problems));
            if (_items.FindByNumber(inspection.Number) is { } other && other.Id != inspection.Id && other.Active)
            {
                throw new DomainException("INSPECTION_EXISTS", $"{other.Id} already has the number {inspection.Number}.");
            }

            _items.Save(inspection);
        }

        public void Retire(string id)
        {
            var inspection = _items.Get(id);
            if (!inspection.Active) throw new DomainException("INSPECTION_RETIRED", $"{inspection.Id} is already retired.");
            inspection.Active = false;
            _items.Save(inspection);
        }

        public void Restore(string id)
        {
            var inspection = _items.Get(id);
            inspection.Active = true;
            Save(inspection);
        }

        public string Export()
        {
            var writer = new StringWriter();
            InspectionCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = InspectionCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => InspectionValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("INSPECTION_IMPORT", string.Join("\n", wrong));
            foreach (var inspection in read) Save(inspection);
            return read.Count;
        }
    }
}
