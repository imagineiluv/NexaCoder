using System.Windows;
using Desk.Wpf.ViewModels;

namespace Desk.Wpf
{
    public partial class MainWindow : Window
    {
        public MainWindow(OrdersViewModel orders)
        {
            InitializeComponent();
            DataContext = orders;
        }

        void OnClose(object sender, RoutedEventArgs e) => Close();
    }
}
