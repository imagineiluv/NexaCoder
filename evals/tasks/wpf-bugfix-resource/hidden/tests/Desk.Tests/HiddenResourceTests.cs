using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenResourceTests
    {
        [Fact]
        public void The_window_opens_with_the_colors_of_the_file() => Ui.Wpf(() =>
        {
            var window = Ui.Show(new MainWindow(new OrdersViewModel(OrderBook.Sample())), 640, 480);
            Assert.Equal("#FFF3F6FA", ((System.Windows.Media.SolidColorBrush)window.Background).Color.ToString());
            var title = Ui.All<TextBlock>(window).First(t => t.Text == "주문 목록");
            Assert.Equal("#FF0B3D6E", ((System.Windows.Media.SolidColorBrush)title.Foreground).Color.ToString());
            Assert.Equal(18, title.FontSize);
            window.Close();
        });
    }
}
