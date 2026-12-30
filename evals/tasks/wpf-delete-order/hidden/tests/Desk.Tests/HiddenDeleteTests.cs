using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenDeleteTests
    {
        [Fact]
        public void Delete_takes_the_order_out_of_the_list_and_the_book() => Ui.Wpf(() =>
        {
            var book = OrderBook.Sample();
            var orders = new OrdersViewModel(book);
            orders.Selected = orders.Orders[1];
            Assert.True(orders.DeleteCommand.CanExecute(null));
            orders.DeleteCommand.Execute(null);
            Assert.Equal(new[] { "A-001", "A-003" }, orders.Orders.Select(o => o.Id));
            Assert.Equal(new[] { "A-001", "A-003" }, book.Orders.Select(o => o.Id));
        });

        [Fact]
        public void The_button_works_only_with_a_selected_order() => Ui.Wpf(() =>
        {
            var orders = new OrdersViewModel(OrderBook.Sample());
            var window = Ui.Show(new MainWindow(orders), 640, 480);
            var button = Ui.All<Button>(window).Single(b => b.Content as string == "삭제");
            Assert.Same(orders.DeleteCommand, button.Command);
            Assert.False(button.IsEnabled);
            ((ListView)window.FindName("OrderList")).SelectedIndex = 0;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            Ui.Settle();
            Assert.True(button.IsEnabled);
            window.Close();
        });
    }
}
