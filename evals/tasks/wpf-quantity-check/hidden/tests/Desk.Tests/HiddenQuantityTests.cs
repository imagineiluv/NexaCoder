using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenQuantityTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(-3)]
        public void A_quantity_below_one_cannot_be_saved(int quantity) => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            orders.Orders[0].Quantity = 4;
            Assert.True(orders.SaveCommand.CanExecute(null));
            orders.Orders[1].Quantity = quantity;
            Assert.False(orders.SaveCommand.CanExecute(null));
            Assert.True(orders.ResetCommand.CanExecute(null));
            orders.Orders[1].Quantity = 1;
            Assert.True(orders.SaveCommand.CanExecute(null));
        });

        [Fact]
        public void The_window_says_it_in_red() => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            Assert.Null(Message(window));
            orders.Selected = orders.Orders[0];
            Assert.Null(Message(window));
            Ui.Settle();
            ((TextBox)window.FindName("QuantityBox")).Text = "0";
            var message = Message(window);
            Assert.NotNull(message);
            var color = ((System.Windows.Media.SolidColorBrush)message!.Foreground).Color;
            Assert.True(color.R > 120 && color.G < 100 && color.B < 100, "not red: " + color);
            orders.Selected = orders.Orders[1];
            Assert.Null(Message(window));
            orders.Selected = orders.Orders[0];
            orders.Orders[0].Quantity = 2;
            Assert.Null(Message(window));
            window.Close();
        });

        static TextBlock? Message(MainWindow window)
        {
            Ui.Settle();
            return Ui.All<TextBlock>(window).FirstOrDefault(t => t.Text.Trim() == "수량은 1 이상이어야 합니다." && t.IsVisible && t.ActualHeight > 0 && t.Opacity > 0);
        }
    }
}
