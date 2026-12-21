using System.Collections.Generic;
using System.IO;
using System.Linq;
using Depot.Core;
using Depot.Data;

namespace Depot.Master
{
    /// <summary>Adds, changes and retires contracts.</summary>
    public sealed class ContractService
    {
        readonly ContractRepository _items;
        readonly IdGenerator _ids;

        public ContractService(ContractRepository items, IdGenerator ids)
        {
            _items = items;
            _ids = ids;
        }

        public string NewId() => _ids.Next("CON");

        /// <summary>Saves a new or changed one after checking it.</summary>
        public void Save(Contract contract)
        {
            var problems = ContractValidator.Check(contract);
            if (problems.Count > 0) throw new DomainException("CONTRACT_INVALID", string.Join(" ", problems));
            if (_items.FindByNumber(contract.Number) is { } other && other.Id != contract.Id && other.Active)
            {
                throw new DomainException("CONTRACT_EXISTS", $"{other.Id} already has the number {contract.Number}.");
            }

            _items.Save(contract);
        }

        public void Retire(string id)
        {
            var contract = _items.Get(id);
            if (!contract.Active) throw new DomainException("CONTRACT_RETIRED", $"{contract.Id} is already retired.");
            contract.Active = false;
            _items.Save(contract);
        }

        public void Restore(string id)
        {
            var contract = _items.Get(id);
            contract.Active = true;
            Save(contract);
        }

        public string Export()
        {
            var writer = new StringWriter();
            ContractCsv.Write(writer, _items.All());
            return writer.ToString();
        }

        /// <summary>Saves every row of an exchange file, or none when one of them is wrong.</summary>
        public int Import(string csv)
        {
            var read = ContractCsv.Read(new StringReader(csv));
            var wrong = read.SelectMany(x => ContractValidator.Check(x).Select(p => $"{x.Id}: {p}")).ToList();
            if (wrong.Count > 0) throw new DomainException("CONTRACT_IMPORT", string.Join("\n", wrong));
            foreach (var contract in read) Save(contract);
            return read.Count;
        }
    }
}
