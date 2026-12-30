using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenEmptyMessageTests
    {
        static bool Says(MainWindow window)
        {
            Ui.Settle();
            return Ui.All<TextBlock>(window).Any(t => t.Text.Trim() == "주문이 없습니다." && t.IsVisible && t.ActualHeight > 0 && t.Opacity > 0);
        }

        [Fact]
        public void The_message_shows_only_without_orders() => Ui.Wpf(() =>
        {
            var full = Ui.Show(new MainWindow(new OrdersViewModel(OrderBook.Sample())), 640, 480);
            Assert.False(Says(full));
            full.Close();
            var empty = Ui.Show(new MainWindow(new OrdersViewModel(new OrderBook())), 640, 480);
            Assert.True(Says(empty));
            empty.Close();
        });

        [Fact]
        public void The_message_follows_the_list() => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(new OrderBook());
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            orders.Orders.Add(new OrderRow(new Order("X-1", "Dana", 1, 100m)));
            Assert.False(Says(window));
            orders.Orders.Clear();
            Assert.True(Says(window));
            window.Close();
        });
    }
}
