using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenLayoutTests
    {
        static MainWindow Open(double width, double height)
        {
            var book = new OrderBook();
            for (int i = 1; i <= 80; i++) book.Add(new Order("N-" + i, "Customer " + i, 1, 1000m));
            return Ui.Show(new MainWindow(new OrdersViewModel(book)), width, height);
        }

        static Rect Place(MainWindow window, string name)
        {
            var element = (FrameworkElement)window.FindName(name);
            return element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
        }

        [Theory]
        [InlineData(640, 480)]
        [InlineData(400, 280)]
        public void The_lower_part_stays_inside_of_the_window(double width, double height) => Ui.Wpf(() =>
        {
            var window = Open(width, height);
            double inside = ((FrameworkElement)VisualTreeHelper.GetChild(window, 0)).ActualHeight; // without title and border
            foreach (var name in new[] { "QuantityBox", "TotalText", "SaveButton", "ResetButton", "CloseButton" })
            {
                var place = Place(window, name);
                Assert.True(place.Height > 8 && place.Bottom <= inside + 1, name + " is at " + place + " of " + inside);
            }

            window.Close();
        });

        [Fact]
        public void The_list_takes_the_height_that_is_left() => Ui.Wpf(() =>
        {
            var small = Open(640, 400);
            var before = ((ListView)small.FindName("OrderList")).ActualHeight;
            small.Close();
            var large = Open(640, 700);
            var list = (ListView)large.FindName("OrderList");
            Assert.InRange(list.ActualHeight - before, 280, 320);
            var scroll = Ui.All<ScrollViewer>(list).First();
            Assert.True(scroll.ScrollableHeight > 0, "the list does not scroll");
            large.Close();
        });
    }
}
