using System;
using System.Linq;
using System.Windows.Forms;
using Desk.Core;
using Desk.WinForms;
using Xunit;

namespace Desk.Tests
{
    public class MainFormTests
    {
        [Fact]
        public void Shows_the_orders_and_their_total() => Ui.Forms(() =>
        {
            var book = OrderBook.Sample();
            using var form = Ui.Show(new MainForm(book, new OrderFeed(book, Array.Empty<Order>)));
            Assert.Equal(3, Find<DataGridView>(form, "orderGrid").Rows.Count);
            Assert.Equal("합계 84,000원", Find<Label>(form, "totalLabel").Text);
        });

        [Fact]
        public void Refresh_says_that_it_reads() => Ui.Forms(() =>
        {
            var book = OrderBook.Sample();
            using var form = Ui.Show(new MainForm(book, new OrderFeed(book, Array.Empty<Order>)));
            Find<Button>(form, "refreshButton").PerformClick();
            Assert.Equal("읽는 중...", Find<Label>(form, "statusLabel").Text);
        });

        static T Find<T>(Form form, string name) where T : Control => form.Controls.Find(name, true).OfType<T>().Single();
    }
}
