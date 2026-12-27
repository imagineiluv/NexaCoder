using System.Collections.ObjectModel;
using System.Linq;
using Desk.Core;

namespace Desk.Wpf.ViewModels
{
    public sealed class OrdersViewModel : ObservableObject
    {
        readonly OrderBook _book;
        OrderRow? _selected;

        public OrdersViewModel(OrderBook book)
        {
            _book = book;
            Orders = new ObservableCollection<OrderRow>(book.Orders.Select(o => new OrderRow(o)));
            SaveCommand = new RelayCommand(Save, HasChanges);
            ResetCommand = new RelayCommand(Reset, HasChanges);
            DeleteCommand = new RelayCommand(Delete, () => Selected is not null);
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

        public RelayCommand DeleteCommand { get; }

        bool HasChanges() => Orders.Any(o => o.IsChanged);

        void Save()
        {
            foreach (var row in Orders) row.Save();
        }

        void Reset()
        {
            foreach (var row in Orders) row.Reset();
        }

        void Delete()
        {
            if (Selected is not { } row) return;
            _book.Remove(row.Id);
            Orders.Remove(row);
            Selected = null;
            Raise(nameof(Total));
        }
    }
}
