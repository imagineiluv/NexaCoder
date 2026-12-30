using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenSearchTests
    {
        static string Shown(ListView list)
        {
            Ui.Settle();
            return string.Join(",", list.Items.OfType<OrderRow>().Select(o => o.Id));
        }

        [Fact]
        public void Typing_filters_the_list_at_once() => Ui.Wpf(() =>
        {
            var window = Ui.Show(new MainWindow(new OrdersViewModel(OrderBook.Sample())), 640, 480);
            var list = (ListView)window.FindName("OrderList");
            var box = (TextBox)window.FindName("SearchBox");
            Assert.Equal("A-001,A-002,A-003", Shown(list));
            box.Text = "han";
            Assert.Equal("A-001,A-003", Shown(list));
            box.Text = "HANG";
            Assert.Equal("A-003", Shown(list));
            box.Text = "zzz";
            Assert.Equal("", Shown(list));
            Assert.Equal("합계 84,000원", ((TextBlock)window.FindName("TotalText")).Text);
            box.Text = "";
            Assert.Equal("A-001,A-002,A-003", Shown(list));
            window.Close();
        });

        [Fact]
        public void Changes_of_orders_that_are_not_shown_are_saved_too() => Ui.Wpf(() =>
        {
            var book = OrderBook.Sample();
            var orders = new OrdersViewModel(book);
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            var row = ((ListView)window.FindName("OrderList")).Items.OfType<OrderRow>().Single(o => o.Id == "A-002");
            row.Quantity = 6;
            orders.SearchText = "han";
            Ui.Settle();
            Assert.Equal("han", ((TextBox)window.FindName("SearchBox")).Text);
            Assert.True(orders.SaveCommand.CanExecute(null));
            orders.SaveCommand.Execute(null);
            Assert.Equal(6, book.Orders[1].Quantity);
            window.Close();
        });
    }
}
