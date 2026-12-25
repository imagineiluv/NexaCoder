using System.Windows;
using Desk.Core;
using Desk.Wpf.ViewModels;

namespace Desk.Wpf
{
    public partial class App : Application
    {
        void OnStartup(object sender, StartupEventArgs e) => new MainWindow(new OrdersViewModel(OrderBook.Sample())).Show();
    }
}
