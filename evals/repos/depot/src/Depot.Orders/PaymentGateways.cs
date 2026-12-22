using System.Collections.Generic;
using System.Linq;
using Depot.Core;

namespace Depot.Orders
{
    public sealed record PaymentResult(bool Accepted, string Reference, string Reason = "");

    public interface IPaymentGateway
    {
        PaymentMethod Method { get; }
        PaymentResult Charge(Customer customer, Invoice invoice);
    }

    public sealed class CardGateway : IPaymentGateway
    {
        readonly Settings _settings;

        public CardGateway(Settings settings) => _settings = settings;

        public PaymentMethod Method => PaymentMethod.Card;

        public PaymentResult Charge(Customer customer, Invoice invoice) =>
            invoice.Total > _settings.Number("payment.cardMaximum")
                ? new PaymentResult(false, "", "over the card maximum")
                : new PaymentResult(true, "CARD-" + invoice.Id);
    }

    /// <summary>Bank transfers are taken as paid when the customer has an email address to send the bank details to.</summary>
    public sealed class TransferGateway : IPaymentGateway
    {
        public PaymentMethod Method => PaymentMethod.Transfer;

        public PaymentResult Charge(Customer customer, Invoice invoice) =>
            customer.Email.Length == 0 ? new PaymentResult(false, "", "no email address for the bank details") : new PaymentResult(true, "BANK-" + invoice.Id);
    }

    /// <summary>Nothing is charged now: the amount is added to what the customer owes.</summary>
    public sealed class CreditGateway : IPaymentGateway
    {
        public PaymentMethod Method => PaymentMethod.Credit;

        public PaymentResult Charge(Customer customer, Invoice invoice)
        {
            customer.Outstanding += invoice.Total;
            customer.OldestDueDate ??= invoice.DueDate;
            return new PaymentResult(true, "CREDIT-" + invoice.Id);
        }
    }

    public sealed class GatewaySelector
    {
        readonly IReadOnlyList<IPaymentGateway> _gateways;

        public GatewaySelector(IEnumerable<IPaymentGateway> gateways) => _gateways = gateways.ToList();

        public IPaymentGateway For(PaymentMethod method) =>
            _gateways.FirstOrDefault(g => g.Method == method) ?? throw new DomainException("PAYMENT_METHOD", $"No gateway for {method}.");
    }
}
