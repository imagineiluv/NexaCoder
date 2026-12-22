using System;
using Depot.Core;
using Depot.Data;
using Depot.Notifications;
using Depot.Orders;
using Depot.Reports;
using Depot.Stock;

namespace Depot.App
{
    /// <summary>Creates every module and connects them. This is the only place that knows who listens to what.</summary>
    public sealed class DepotHost
    {
        public DepotHost(IClock clock, Settings settings)
        {
            Clock = clock;
            Settings = settings;
            Ids = new IdGenerator(clock);
            Customers = new CustomerRepository(clock);
            Products = new ProductRepository(clock);
            OrderList = new OrderRepository(clock);
            Invoices = new InvoiceRepository(clock);
            Ledger = new StockLedger(Bus, clock);
            Outbox = new Outbox(clock);

            Orders = new OrderService(Customers, Products, OrderList, Ids, Bus);
            Credit = new CreditPolicy(settings, clock);
            Prices = new PriceCalculator(
                new IDiscountRule[] { new GradeDiscount(settings), new VolumeDiscount(settings), new SeasonDiscount(clock) },
                new ShippingFee(Products, settings), new TaxCalculator(Products, settings), settings);
            Purchases = new PurchasePlanner(Products, settings, Bus);
            Refunds = new RefundService(Customers, Invoices);
            Returns = new ReturnService(OrderList, Ledger, settings, clock);
            Shipments = new ShipmentService(Ledger, OrderList, Ids, Bus);
            Grades = new GradeReview(Customers, OrderList, clock);
            Sales = new SalesReport(OrderList, Products);
            Stock = new StockReport(Ledger, Products);
            Statements = new CustomerStatement(Customers, Invoices, OrderList);
            Connect();
        }

        public EventBus Bus { get; } = new();
        public IClock Clock { get; }
        public Settings Settings { get; }
        public IdGenerator Ids { get; }
        public CustomerRepository Customers { get; }
        public ProductRepository Products { get; }
        public OrderRepository OrderList { get; }
        public InvoiceRepository Invoices { get; }
        public StockLedger Ledger { get; }
        public Outbox Outbox { get; }
        public OrderService Orders { get; }
        public CreditPolicy Credit { get; }
        public PriceCalculator Prices { get; }
        public PurchasePlanner Purchases { get; }
        public RefundService Refunds { get; }
        public ReturnService Returns { get; }
        public ShipmentService Shipments { get; }
        public GradeReview Grades { get; }
        public SalesReport Sales { get; }
        public StockReport Stock { get; }
        public CustomerStatement Statements { get; }

        void Connect()
        {
            var reserver = new StockReserver(Ledger, OrderList, Bus);
            var watcher = new ReorderWatcher(Products, Bus);
            var issuer = new InvoiceIssuer(Customers, OrderList, Invoices, Prices, Credit, Ids, Clock, Bus);
            var gateways = new GatewaySelector(new IPaymentGateway[] { new CardGateway(Settings), new TransferGateway(), new CreditGateway() });
            var payments = new PaymentProcessor(Customers, OrderList, Invoices, gateways, Clock, Bus);
            var points = new LoyaltyPoints(Customers, OrderList, Invoices, Settings);
            var customers = new CustomerNotifier(Customers, OrderList, Outbox);
            var staff = new StaffNotifier(Products, Settings, Outbox);

            Bus.Subscribe<OrderPlaced>(reserver.OnOrderPlaced);
            Bus.Subscribe<StockReserved>(issuer.OnStockReserved);
            Bus.Subscribe<InvoiceIssued>(payments.OnInvoiceIssued);
            Bus.Subscribe<PaymentCaptured>(points.OnPaymentCaptured);
            Bus.Subscribe<PaymentCaptured>(customers.OnPaymentCaptured);
            Bus.Subscribe<PaymentDeclined>(customers.OnPaymentDeclined);
            Bus.Subscribe<CreditRefused>(staff.OnCreditRefused);
            Bus.Subscribe<StockShortage>(customers.OnStockShortage);
            Bus.Subscribe<OrderShipped>(customers.OnOrderShipped);

            Bus.Subscribe<StockLevelChanged>(reserver.OnStockLevelChanged);
            Bus.Subscribe<StockLevelChanged>(watcher.OnStockLevelChanged);
            Bus.Subscribe<StockBelowReorderPoint>(Purchases.OnStockBelowReorderPoint);
            Bus.Subscribe<PurchaseRequested>(staff.OnPurchaseRequested);

            Bus.Subscribe<OrderCancelled>(reserver.OnOrderCancelled);
            Bus.Subscribe<OrderCancelled>(points.OnOrderCancelled);
            Bus.Subscribe<OrderCancelled>(Refunds.OnOrderCancelled);
            Bus.Subscribe<OrderCancelled>(customers.OnOrderCancelled);
        }
    }
}
