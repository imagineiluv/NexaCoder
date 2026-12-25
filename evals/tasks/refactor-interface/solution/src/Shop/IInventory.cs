namespace Shop
{
    /// <summary>Stock per product.</summary>
    public interface IInventory
    {
        int Count { get; }

        int StockOf(string product);

        void Add(string product, int quantity);

        void Remove(string product, int quantity);
    }
}
