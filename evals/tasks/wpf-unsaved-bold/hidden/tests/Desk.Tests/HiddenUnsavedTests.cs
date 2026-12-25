using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenUnsavedTests
    {
        static bool Bold(MainWindow window, int row)
        {
            Ui.Settle();
            var line = (ListViewItem)((ListView)window.FindName("OrderList")).ItemContainerGenerator.ContainerFromIndex(row);
            return Ui.All<TextBlock>(line).Where(t => t.Text.Length > 0).All(t => t.FontWeight == FontWeights.Bold);
        }

        [Fact]
        public void Changed_orders_are_bold_until_they_are_saved_or_reset() => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            Assert.False(Bold(window, 0));
            orders.Orders[0].Quantity = 9;
            Assert.True(Bold(window, 0));
            Assert.False(Bold(window, 1));
            orders.SaveCommand.Execute(null);
            Assert.False(Bold(window, 0));
            orders.Orders[1].Quantity = 9;
            Assert.True(Bold(window, 1));
            orders.ResetCommand.Execute(null);
            Assert.False(Bold(window, 1));
            window.Close();
        });
    }
}
