using System.Collections.ObjectModel;
using System.Linq;
using Desk.Core;

namespace Desk.Wpf.ViewModels
{
    public sealed class OrdersViewModel : ObservableObject
    {
        OrderRow? _selected;

        public OrdersViewModel(OrderBook book)
        {
            Orders = new ObservableCollection<OrderRow>(book.Orders.Select(o => new OrderRow(o)));
            SaveCommand = new RelayCommand(Save, () => HasChanges() && !Orders.Any(o => o.IsTooSmall));
            ResetCommand = new RelayCommand(Reset, HasChanges);
        }

        public ObservableCollection<OrderRow> Orders { get; }

        public OrderRow? Selected
        {
            get => _selected;
            set
            {
                _selected = value;
                Raise();
            }
        }

        /// <summary>The amount of all orders together, shown under the list.</summary>
        public decimal Total => Orders.Sum(o => o.Total);

        public RelayCommand SaveCommand { get; }

        public RelayCommand ResetCommand { get; }

        bool HasChanges() => Orders.Any(o => o.IsChanged);

        void Save()
        {
            foreach (var row in Orders) row.Save();
        }

        void Reset()
        {
            foreach (var row in Orders) row.Reset();
        }
    }
}
