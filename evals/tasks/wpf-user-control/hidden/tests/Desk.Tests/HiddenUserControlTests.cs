using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenUserControlTests
    {
        static Button Find(OrderButtons buttons, string text) => Ui.All<Button>(buttons).Single(b => b.Content as string == text);

        [Fact]
        public void The_control_has_the_three_buttons_with_their_commands() => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            var buttons = Ui.All<OrderButtons>(window).Single();
            Assert.IsAssignableFrom<UserControl>(buttons);
            Assert.Same(orders.SaveCommand, Find(buttons, "저장").Command);
            Assert.Same(orders.ResetCommand, Find(buttons, "되돌리기").Command);
            Assert.Equal(3, Ui.All<Button>(buttons).Count());
            window.Close();
        });

        [Fact]
        public void Close_closes_the_window() => Ui.Wpf(() =>
        {
            var window = Ui.Show(new MainWindow(new OrdersViewModel(OrderBook.Sample())), 640, 480);
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            var button = Find(Ui.All<OrderButtons>(window).Single(), "닫기");
            typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(button, null);
            Ui.Settle();
            Assert.True(closed);
        });
    }
}
