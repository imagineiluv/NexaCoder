using System;
using System.Windows.Forms;
using Desk.Core;

namespace Desk.WinForms
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var book = OrderBook.Sample();
            Application.Run(new MainForm(book, new OrderFeed(book, () => new[] { new Order("B-001", "Nuri", 1, 8000m) })));
        }
    }
}
