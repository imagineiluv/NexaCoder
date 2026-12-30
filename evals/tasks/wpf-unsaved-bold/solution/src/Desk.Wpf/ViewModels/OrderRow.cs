using Desk.Core;

namespace Desk.Wpf.ViewModels
{
    /// <summary>One line of the list. What is typed goes to the order only with Save.</summary>
    public sealed class OrderRow : ObservableObject
    {
        readonly Order _order;
        int _quantity;

        public OrderRow(Order order)
        {
            _order = order;
            _quantity = order.Quantity;
        }

        public string Id => _order.Id;

        public string Customer => _order.Customer;

        public int Quantity
        {
            get => _quantity;
            set
            {
                if (_quantity == value) return;
                _quantity = value;
                Raise();
                Raise(nameof(Total));
                Raise(nameof(IsChanged));
            }
        }

        public decimal Total => _quantity * _order.UnitPrice;

        public bool IsChanged => _quantity != _order.Quantity;

        public void Save()
        {
            _order.Quantity = _quantity;
            Raise(nameof(IsChanged));
        }

        public void Reset() => Quantity = _order.Quantity;
    }
}
