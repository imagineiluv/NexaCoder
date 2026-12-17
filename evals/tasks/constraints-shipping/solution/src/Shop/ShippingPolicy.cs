namespace Shop
{
    /// <summary>Shipping fees.</summary>
    public sealed class ShippingPolicy
    {
        public const decimal FreeFrom = 50000m;
        public const decimal BaseFee = 3000m;
        public const decimal RemoteAreaFee = 5000m;

        public decimal Fee(decimal orderTotal, bool remoteArea)
        {
            decimal fee = orderTotal >= FreeFrom ? 0m : BaseFee;
            return remoteArea ? fee + RemoteAreaFee : fee;
        }
    }
}
