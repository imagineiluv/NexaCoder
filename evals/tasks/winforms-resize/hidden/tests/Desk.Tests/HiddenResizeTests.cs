using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Desk.Core;
using Desk.WinForms;
using Xunit;

namespace Desk.Tests
{
    public class HiddenResizeTests
    {
        [Fact]
        public void The_grid_grows_and_the_rest_stays_at_the_edges() => Ui.Forms(() =>
        {
            using var form = Open(OrderBook.Sample());
            var names = new[] { "orderGrid", "totalLabel", "statusLabel", "refreshButton", "closeButton" };
            var before = names.ToDictionary(n => n, n => Place(form, n));
            form.ClientSize = new Size(form.ClientSize.Width + 240, form.ClientSize.Height + 160);
            Application.DoEvents();
            var after = names.ToDictionary(n => n, n => Place(form, n));

            Near(before["orderGrid"].Width + 240, after["orderGrid"].Width);
            Near(before["orderGrid"].Height + 160, after["orderGrid"].Height);
            foreach (var label in new[] { "totalLabel", "statusLabel" })
            {
                Near(before[label].Left, after[label].Left);
                Near(before[label].Top + 160, after[label].Top);
            }

            foreach (var button in new[] { "refreshButton", "closeButton" })
            {
                Near(before[button].Left + 240, after[button].Left);
                Near(before[button].Top + 160, after[button].Top);
                Near(before[button].Width, after[button].Width);
                Near(before[button].Height, after[button].Height);
            }
        });

        static void Near(int expected, int actual) => Assert.InRange(actual, expected - 4, expected + 4);

        static Rectangle Place(Form form, string name)
        {
            var control = Find<Control>(form, name);
            return form.RectangleToClient(control.Parent.RectangleToScreen(control.Bounds));
        }

        static T Find<T>(Form form, string name) where T : Control => form.Controls.Find(name, true).OfType<T>().Single();

        static MainForm Open(OrderBook book) => Ui.Show(new MainForm(book, new OrderFeed(book, Array.Empty<Order>)));
    }
}
