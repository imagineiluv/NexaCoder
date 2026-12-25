using System;
using System.Windows.Forms;
using Desk.Core;

namespace Desk.WinForms
{
    /// <summary>Asks for a new order.</summary>
    public partial class OrderForm : Form
    {
        readonly string _id;
        readonly decimal _unitPrice;

        public OrderForm(string id, decimal unitPrice)
        {
            InitializeComponent();
            _id = id;
            _unitPrice = unitPrice;
        }

        /// <summary>What was typed; null until OK is pressed.</summary>
        public Order? Result { get; private set; }

        void customerBox_TextChanged(object sender, EventArgs e) => okButton.Enabled = customerBox.Text.Trim().Length > 0;

        void okButton_Click(object sender, EventArgs e)
        {
            Result = new Order(_id, customerBox.Text.Trim(), (int)quantityBox.Value, _unitPrice);
            DialogResult = DialogResult.OK;
            Close();
        }

        void cancelButton_Click(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }
    }
}
