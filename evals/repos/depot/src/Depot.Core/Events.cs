namespace Depot.Core
{
    public sealed record OrderPlaced(string OrderId);
    public sealed record StockReserved(string OrderId);
    public sealed record StockShortage(string OrderId, string ProductId, int Missing);
    public sealed record InvoiceIssued(string OrderId, string InvoiceId, decimal Amount);
    public sealed record CreditRefused(string OrderId, string CustomerId, decimal Limit);
    public sealed record PaymentCaptured(string OrderId, string InvoiceId, decimal Amount);
    public sealed record PaymentDeclined(string OrderId, string InvoiceId, string Reason);
    public sealed record OrderCancelled(string OrderId, string Reason);
    public sealed record OrderShipped(string OrderId, string TrackingNumber);
    public sealed record StockLevelChanged(string ProductId, int OnHand);
    public sealed record StockBelowReorderPoint(string ProductId, int OnHand, int ReorderPoint);
    public sealed record PurchaseRequested(string ProductId, int Quantity, string SupplierId);
}
