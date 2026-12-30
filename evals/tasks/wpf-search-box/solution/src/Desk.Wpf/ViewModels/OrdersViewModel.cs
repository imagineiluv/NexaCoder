using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows.Data;
using Desk.Core;

namespace Desk.Wpf.ViewModels
{
    public sealed class OrdersViewModel : ObservableObject
    {
        OrderRow? _selected;
        string _searchText = "";

        public OrdersViewModel(OrderBook book)
        {
            Orders = new ObservableCollection<OrderRow>(book.Orders.Select(o => new OrderRow(o)));
            Shown = new ListCollectionView(Orders) { Filter = Matches };
            SaveCommand = new RelayCommand(Save, HasChanges);
            ResetCommand = new RelayCommand(Reset, HasChanges);
        }

        public ObservableCollection<OrderRow> Orders { get; }

        /// <summary>The orders whose customer has the text of the search box.</summary>
        public ICollectionView Shown { get; }

        public string SearchText
        {
            get => _searchText;
            set
            {
                _searchText = value ?? "";
                Raise();
                Shown.Refresh();
            }
        }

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

        bool Matches(object row) => ((OrderRow)row).Customer.IndexOf(_searchText, StringComparison.OrdinalIgnoreCase) >= 0;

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
