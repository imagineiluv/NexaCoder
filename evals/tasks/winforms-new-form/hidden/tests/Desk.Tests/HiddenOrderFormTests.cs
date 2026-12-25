using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Desk.Core;
using Desk.WinForms;
using Xunit;

namespace Desk.Tests
{
    public class HiddenOrderFormTests
    {
        [Fact]
        public void Ok_gives_the_order() => Ui.Forms(() =>
        {
            using var form = Ui.Show(new OrderForm("C-007", 1500m));
            var ok = Find<Button>(form, "okButton");
            Assert.False(ok.Enabled);
            Find<TextBox>(form, "customerBox").Text = "   ";
            Assert.False(ok.Enabled);
            Find<TextBox>(form, "customerBox").Text = " Dana ";
            Find<NumericUpDown>(form, "quantityBox").Value = 4;
            Assert.True(ok.Enabled);
            ok.PerformClick();
            Assert.Equal(DialogResult.OK, form.DialogResult);
            Assert.Equal("C-007 Dana 4 6000", form.Result is { } o ? $"{o.Id} {o.Customer} {o.Quantity} {o.Total:0}" : "nothing");
        });

        [Fact]
        public void Cancel_gives_nothing() => Ui.Forms(() =>
        {
            using var form = Ui.Show(new OrderForm("C-008", 1500m));
            Find<TextBox>(form, "customerBox").Text = "Dana";
            Find<Button>(form, "cancelButton").PerformClick();
            Assert.Equal(DialogResult.Cancel, form.DialogResult);
            Assert.Null(form.Result);
        });

        [Fact]
        public void The_controls_have_limits_and_labels_and_do_not_overlap() => Ui.Forms(() =>
        {
            using var form = Ui.Show(new OrderForm("C-009", 1500m));
            var quantity = Find<NumericUpDown>(form, "quantityBox");
            Assert.Equal((1m, 999m), (quantity.Minimum, quantity.Maximum));
            var controls = new Control[] { Find<TextBox>(form, "customerBox"), quantity, Find<Button>(form, "okButton"), Find<Button>(form, "cancelButton") }
                .Concat(form.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(c.Controls.Cast<Control>())).OfType<Label>()).ToList();
            Assert.True(controls.Count >= 6, "labels are missing");
            var places = controls.Select(c => form.RectangleToClient(c.Parent.RectangleToScreen(c.Bounds))).ToList();
            Assert.All(places, p => Assert.True(form.ClientRectangle.Contains(p), p + " is outside of the form"));
            for (int i = 0; i < places.Count; i++)
                for (int j = i + 1; j < places.Count; j++)
                    Assert.False(places[i].IntersectsWith(places[j]), controls[i].Name + " covers " + controls[j].Name);
        });

        static T Find<T>(Form form, string name) where T : Control => form.Controls.Find(name, true).OfType<T>().Single();
    }
}
