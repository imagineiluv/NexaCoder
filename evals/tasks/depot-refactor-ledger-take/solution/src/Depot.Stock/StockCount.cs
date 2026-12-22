using System.Collections.Generic;
using Depot.Core;

namespace Depot.Stock
{
    public sealed record CountDifference(string ProductId, int Expected, int Counted);

    /// <summary>Corrects the ledger after counting the shelves.</summary>
    public sealed class StockCount
    {
        readonly StockLedger _ledger;

        public StockCount(StockLedger ledger) => _ledger = ledger;

        public IReadOnlyList<CountDifference> Apply(IReadOnlyDictionary<string, int> counted)
        {
            var differences = new List<CountDifference>();
            foreach (var pair in counted)
            {
                int expected = _ledger.OnHand(pair.Key);
                if (pair.Value == expected) continue;
                if (pair.Value < 0) throw new DomainException("QUANTITY", $"{pair.Key}: a count cannot be negative.");
                if (pair.Value > expected) _ledger.Receive(pair.Key, pair.Value - expected, "count");
                else _ledger.Withdraw(pair.Key, expected - pair.Value, "count");
                differences.Add(new CountDifference(pair.Key, expected, pair.Value));
            }

            return differences;
        }
    }
}
