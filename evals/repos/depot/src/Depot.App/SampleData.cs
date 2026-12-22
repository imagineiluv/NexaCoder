using Depot.Core;

namespace Depot.App
{
    /// <summary>A few customers and products to try the program with.</summary>
    public static class SampleData
    {
        public static void Fill(DepotHost host)
        {
            host.Customers.Save(new Customer("C1", "Hana Books") { Email = "hana@example.com", Region = "Seoul" });
            host.Customers.Save(new Customer("C2", "Duri Market") { Email = "duri@example.com", Region = "Busan", Grade = CustomerGrade.Silver });
            host.Customers.Save(new Customer("C3", "Sera Hotel") { Email = "sera@example.com", Region = "Jeju", Grade = CustomerGrade.Gold });
            host.Products.Save(new Product("P1", "Paper A4", 5_000) { Category = "office", WeightKg = 2.5m, ReorderPoint = 40, SupplierId = "S1" });
            host.Products.Save(new Product("P2", "Desk lamp", 32_000) { Category = "office", WeightKg = 1.2m, ReorderPoint = 5, SupplierId = "S2" });
            host.Products.Save(new Product("P3", "Rice 10 kg", 38_000) { Category = "food", WeightKg = 10m, ReorderPoint = 10, SupplierId = "S3", TaxFree = true });
            host.Ledger.Receive("P1", 200, "start");
            host.Ledger.Receive("P2", 20, "start");
            host.Ledger.Receive("P3", 30, "start");
        }
    }
}
