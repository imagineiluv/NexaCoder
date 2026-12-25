using System.Linq;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class MainWindowTests
    {
        [Fact]
        public void Shows_the_orders_and_their_total() => Ui.Wpf(() =>
        {
            var window = Ui.Show(new MainWindow(new OrdersViewModel(OrderBook.Sample())), 640, 480);
            Assert.Equal(3, ((ListView)window.FindName("OrderList")).Items.Count);
            Assert.Equal("합계 84,000원", ((TextBlock)window.FindName("TotalText")).Text);
            window.Close();
        });

        [Fact]
        public void The_quantity_box_shows_the_selected_order() => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            orders.Selected = orders.Orders[2];
            Ui.Settle();
            Assert.Equal("5", ((TextBox)window.FindName("QuantityBox")).Text);
            window.Close();
        });

        [Fact]
        public void Save_writes_the_quantity_to_the_order()
        {
            var book = OrderBook.Sample();
            var orders = new OrdersViewModel(book);
            Assert.False(orders.SaveCommand.CanExecute(null));
            orders.Orders[0].Quantity = 7;
            Assert.Equal(2, book.Orders[0].Quantity);
            Assert.True(orders.SaveCommand.CanExecute(null));
            orders.SaveCommand.Execute(null);
            Assert.Equal(7, book.Orders[0].Quantity);
        }

        [Fact]
        public void Reset_takes_back_what_was_typed()
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            orders.Orders[1].Quantity = 9;
            orders.ResetCommand.Execute(null);
            Assert.Equal(1, orders.Orders[1].Quantity);
            Assert.True(orders.Orders.All(o => !o.IsChanged));
        }
    }
}
