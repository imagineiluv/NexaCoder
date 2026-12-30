using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Desk.Core;

namespace Desk.WinForms
{
    public partial class MainForm : Form
    {
        readonly OrderBook _book;
        readonly OrderFeed _feed;

        public MainForm(OrderBook book, OrderFeed feed)
        {
            InitializeComponent();
            _book = book;
            _feed = feed;
            _feed.Loaded += OnLoaded;
            ShowOrders();
        }

        void ShowOrders()
        {
            orderGrid.Rows.Clear();
            foreach (var order in _book.Orders)
            {
                int row = orderGrid.Rows.Add(order.Id, order.Customer, order.Quantity, order.Total.ToString("N0"));
                if (order.Total >= 40000m) orderGrid.Rows[row].DefaultCellStyle.BackColor = Color.LightYellow;
            }

            totalLabel.Text = $"합계 {_book.Orders.Sum(o => o.Total):N0}원";
        }

        void refreshButton_Click(object sender, EventArgs e)
        {
            statusLabel.Text = "읽는 중...";
            _feed.LoadAsync();
        }

        void OnLoaded(object? sender, int count)
        {
            ShowOrders();
            statusLabel.Text = $"새 주문 {count}건을 읽었습니다.";
        }

        void closeButton_Click(object sender, EventArgs e) => Close();
    }
}
