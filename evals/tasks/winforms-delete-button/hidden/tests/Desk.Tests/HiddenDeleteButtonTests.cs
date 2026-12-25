using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Desk.Core;
using Desk.WinForms;
using Xunit;

namespace Desk.Tests
{
    public class HiddenDeleteButtonTests
    {
        [Fact]
        public void Deletes_the_selected_order() => Ui.Forms(() =>
        {
            var book = OrderBook.Sample();
            using var form = Open(book);
            var grid = Find<DataGridView>(form, "orderGrid");
            grid.CurrentCell = grid.Rows[1].Cells[0];
            Find<Button>(form, "deleteButton").PerformClick();
            Assert.Equal(new[] { "A-001", "A-003" }, book.Orders.Select(o => o.Id));
            Assert.Equal(2, grid.Rows.Count);
            Assert.Equal("합계 39,000원", Find<Label>(form, "totalLabel").Text);
        });

        [Fact]
        public void Does_nothing_without_orders() => Ui.Forms(() =>
        {
            using var form = Open(new OrderBook());
            Find<Button>(form, "deleteButton").PerformClick();
            Assert.Empty(Find<DataGridView>(form, "orderGrid").Rows);
        });

        [Fact]
        public void Stands_left_of_refresh_without_covering_anything() => Ui.Forms(() =>
        {
            using var form = Open(OrderBook.Sample());
            var delete = Find<Button>(form, "deleteButton");
            var refresh = Find<Button>(form, "refreshButton");
            Assert.Equal("삭제", delete.Text);
            Assert.Equal(refresh.Size, delete.Size);
            Assert.Equal(refresh.Top, delete.Top);
            Assert.True(delete.Right <= refresh.Left, "not left of refresh");
            Assert.True(delete.Visible && delete.Left >= 0);
            Assert.DoesNotContain(delete.Parent.Controls.Cast<Control>(), c => c != delete && c.Bounds.IntersectsWith(delete.Bounds));
        });

        static T Find<T>(Form form, string name) where T : Control => form.Controls.Find(name, true).OfType<T>().Single();

        static MainForm Open(OrderBook book) => Ui.Show(new MainForm(book, new OrderFeed(book, Array.Empty<Order>)));
    }
}
