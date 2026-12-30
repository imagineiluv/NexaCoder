using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Desk.Core;
using Desk.WinForms;
using Xunit;

namespace Desk.Tests
{
    public class HiddenGridTests
    {
        [Fact]
        public void Numbers_are_on_the_right() => Ui.Forms(() =>
        {
            using var form = Open(OrderBook.Sample());
            var cells = Find<DataGridView>(form, "orderGrid").Rows[0].Cells;
            var right = new[] { DataGridViewContentAlignment.MiddleRight, DataGridViewContentAlignment.TopRight, DataGridViewContentAlignment.BottomRight };
            Assert.Contains(cells[2].InheritedStyle.Alignment, right);
            Assert.Contains(cells[3].InheritedStyle.Alignment, right);
            Assert.DoesNotContain(cells[1].InheritedStyle.Alignment, right);
        });

        [Fact]
        public void The_columns_fill_the_grid() => Ui.Forms(() =>
        {
            using var form = Open(OrderBook.Sample());
            var grid = Find<DataGridView>(form, "orderGrid");
            Assert.InRange(grid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible), grid.ClientSize.Width - 6, grid.ClientSize.Width);
        });

        [Fact]
        public void Only_large_orders_are_yellow() => Ui.Forms(() =>
        {
            var book = OrderBook.Sample();
            book.Add(new Order("A-004", "Nuri", 1, 40000m));
            book.Add(new Order("A-005", "Dasom", 1, 39999m));
            using var form = Open(book);
            var grid = Find<DataGridView>(form, "orderGrid");
            grid.ClearSelection();
            using var picture = new Bitmap(grid.Width, grid.Height);
            grid.DrawToBitmap(picture, new Rectangle(Point.Empty, grid.Size));
            var yellow = Enumerable.Range(0, grid.Rows.Count).Select(row =>
            {
                var cell = grid.GetCellDisplayRectangle(1, row, false);
                return picture.GetPixel(cell.Right - 6, cell.Top + 4).ToArgb() == Color.LightYellow.ToArgb();
            });
            Assert.Equal(new[] { false, true, false, true, false }, yellow);
        });

        static T Find<T>(Form form, string name) where T : Control => form.Controls.Find(name, true).OfType<T>().Single();

        static MainForm Open(OrderBook book) => Ui.Show(new MainForm(book, new OrderFeed(book, Array.Empty<Order>)));
    }
}
