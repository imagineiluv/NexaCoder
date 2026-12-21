using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires packagings.</summary>
    public sealed class PackagingService
    {
        readonly PackagingRepository _items;
        readonly IdGenerator _ids;

        public PackagingService(PackagingRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("PAC");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Packaging packaging)
        {
            var problems = PackagingValidator.Check(packaging);
            if (problems.Count > 0) throw new DomainException("PACKAGING_INVALID", string.Join(" ", problems));
            if (_items.FindByName(packaging.Name) is { } other && other.Id != packaging.Id && other.Active)
            {
                throw new DomainException("PACKAGING_EXISTS", $"{other.Id} already has the name {packaging.Name}.");
            }

            _items.Save(packaging);
        }

        public void Retire(string id)
        {
            var packaging = _items.Get(id);
            if (!packaging.Active) throw new DomainException("PACKAGING_RETIRED", $"{packaging.Id} is already retired.");
            packaging.Active = false;
            _items.Save(packaging);
        }

        public void Restore(string id)
        {
            var packaging = _items.Get(id);
            packaging.Active = true;
            Save(packaging);
        }

        public string Export()
        {
            var writer = new StringWriter();
            PackagingCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = PackagingCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => PackagingValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("PACKAGING_IMPORT", string.Join("\n", wrong));
            foreach (var packaging in read) Save(packaging);
            return read.Count;
        }
    }
}
