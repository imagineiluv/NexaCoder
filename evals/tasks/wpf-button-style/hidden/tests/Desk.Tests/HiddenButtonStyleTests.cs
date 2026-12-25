using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Desk.Core;
using Desk.Wpf;
using Desk.Wpf.ViewModels;
using Xunit;

namespace Desk.Tests
{
    public class HiddenButtonStyleTests
    {
        static readonly string[] Names = { "SaveButton", "ResetButton", "CloseButton" };

        [Fact]
        public void The_buttons_are_equally_large_with_equal_gaps() => Ui.Wpf(() =>
        {
            var window = Ui.Show(new MainWindow(new OrdersViewModel(OrderBook.Sample())), 640, 480);
            var places = Names.Select(n => (FrameworkElement)window.FindName(n))
                .Select(b => new Rect(b.TranslatePoint(new Point(), window), b.RenderSize)).ToList();
            Assert.All(places, p => Assert.Equal(places[0].Width, p.Width, 1));
            Assert.All(places, p => Assert.Equal(places[0].Height, p.Height, 1));
            Assert.True(places[0].Width >= 50 && places[0].Height >= 20, "too small: " + places[0]);
            Assert.Equal(8, places[1].Left - places[0].Right, 1);
            Assert.Equal(8, places[2].Left - places[1].Right, 1);
            window.Close();
        });

        [Fact]
        public void One_style_of_the_theme_makes_them_so() => Ui.Wpf(() =>
        {
            var window = Ui.Show(new MainWindow(new OrdersViewModel(OrderBook.Sample())), 640, 480);
            var buttons = Names.Select(n => (Button)window.FindName(n)).ToList();
            var styles = Application.Current.Resources.MergedDictionaries.SelectMany(d => d.Values.OfType<Style>()).ToList();
            Assert.All(buttons, b => Assert.Contains(b.Style, styles));
            Assert.Single(buttons.Select(b => b.Style).Distinct());
            foreach (var property in new[] { FrameworkElement.WidthProperty, FrameworkElement.HeightProperty, FrameworkElement.MarginProperty, Control.PaddingProperty, Control.BackgroundProperty, Control.ForegroundProperty })
                Assert.All(buttons, b => Assert.Equal(DependencyProperty.UnsetValue, b.ReadLocalValue(property)));
            window.Close();
        });
    }
}
