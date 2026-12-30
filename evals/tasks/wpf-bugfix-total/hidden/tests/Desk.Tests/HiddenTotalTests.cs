using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenTotalTests
    {
        [Fact]
        public void The_total_follows_the_quantities() => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            var total = (TextBlock)window.FindName("TotalText");
            orders.Selected = orders.Orders[0];
            Ui.Settle();
            ((TextBox)window.FindName("QuantityBox")).Text = "3";
            Ui.Settle();
            Assert.Equal("합계 96,000원", total.Text);
            orders.Orders[2].Quantity = 2;
            Ui.Settle();
            Assert.Equal("합계 87,000원", total.Text);
            orders.ResetCommand.Execute(null);
            Ui.Settle();
            Assert.Equal("합계 84,000원", total.Text);
            orders.Orders[1].Quantity = 2;
            Ui.Settle();
            Assert.Equal("합계 129,000원", total.Text);
            window.Close();
        });
    }
}
