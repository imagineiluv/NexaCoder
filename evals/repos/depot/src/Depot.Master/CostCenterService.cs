using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires costcenters.</summary>
    public sealed class CostCenterService
    {
        readonly CostCenterRepository _items;
        readonly IdGenerator _ids;

        public CostCenterService(CostCenterRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("COS");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(CostCenter costCenter)
        {
            var problems = CostCenterValidator.Check(costCenter);
            if (problems.Count > 0) throw new DomainException("COSTCENTER_INVALID", string.Join(" ", problems));
            if (_items.FindByCode(costCenter.Code) is { } other && other.Id != costCenter.Id && other.Active)
            {
                throw new DomainException("COSTCENTER_EXISTS", $"{other.Id} already has the code {costCenter.Code}.");
            }

            _items.Save(costCenter);
        }

        public void Retire(string id)
        {
            var costCenter = _items.Get(id);
            if (!costCenter.Active) throw new DomainException("COSTCENTER_RETIRED", $"{costCenter.Id} is already retired.");
            costCenter.Active = false;
            _items.Save(costCenter);
        }

        public void Restore(string id)
        {
            var costCenter = _items.Get(id);
            costCenter.Active = true;
            Save(costCenter);
        }

        public string Export()
        {
            var writer = new StringWriter();
            CostCenterCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = CostCenterCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => CostCenterValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("COSTCENTER_IMPORT", string.Join("\n", wrong));
            foreach (var costCenter in read) Save(costCenter);
            return read.Count;
        }
    }
}
