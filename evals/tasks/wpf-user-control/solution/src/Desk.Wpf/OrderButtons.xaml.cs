using System.Windows;
using System.Windows.Controls;

namespace Desk.Wpf
{
    public partial class OrderButtons : UserControl
    {
        public OrderButtons() => InitializeComponent();

        void OnClose(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();
    }
}
