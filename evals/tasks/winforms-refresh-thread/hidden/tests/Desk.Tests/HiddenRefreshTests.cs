using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Desk.Core;
using Desk.WinForms;
using Xunit;

namespace Desk.Tests
{
    public class HiddenRefreshTests
    {
        [Fact]
        public void New_orders_come_into_the_grid_while_the_form_keeps_working() => Ui.Forms(() =>
        {
            var book = OrderBook.Sample();
            using var go = new System.Threading.ManualResetEventSlim();
            using var form = Ui.Show(new MainForm(book, new OrderFeed(book, () =>
            {
                go.Wait(5000);
                return new[] { new Order("B-001", "Nuri", 2, 8000m) };
            })));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Find<Button>(form, "refreshButton").PerformClick();
            Assert.True(watch.ElapsedMilliseconds < 3000, "the form waits for the server");
            Assert.Equal("읽는 중...", Find<Label>(form, "statusLabel").Text);
            go.Set();
            while (watch.ElapsedMilliseconds < 12000 && Find<Label>(form, "statusLabel").Text == "읽는 중...")
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(20);
            }

            Assert.Equal("새 주문 1건을 읽었습니다.", Find<Label>(form, "statusLabel").Text);
            Assert.Equal(4, Find<DataGridView>(form, "orderGrid").Rows.Count);
            Assert.Equal("합계 100,000원", Find<Label>(form, "totalLabel").Text);
        });

        static T Find<T>(Form form, string name) where T : Control => form.Controls.Find(name, true).OfType<T>().Single();
    }
}
