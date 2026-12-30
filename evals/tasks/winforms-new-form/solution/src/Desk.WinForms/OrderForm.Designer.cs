namespace Desk.WinForms
{
    partial class OrderForm
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        private void InitializeComponent()
        {
            this.customerLabel = new System.Windows.Forms.Label();
            this.customerBox = new System.Windows.Forms.TextBox();
            this.quantityLabel = new System.Windows.Forms.Label();
            this.quantityBox = new System.Windows.Forms.NumericUpDown();
            this.okButton = new System.Windows.Forms.Button();
            this.cancelButton = new System.Windows.Forms.Button();
            ((System.ComponentModel.ISupportInitialize)(this.quantityBox)).BeginInit();
            this.SuspendLayout();
            // 
            // customerLabel
            // 
            this.customerLabel.AutoSize = true;
            this.customerLabel.Location = new System.Drawing.Point(12, 18);
            this.customerLabel.Name = "customerLabel";
            this.customerLabel.TabIndex = 0;
            this.customerLabel.Text = "고객";
            // 
            // customerBox
            // 
            this.customerBox.Location = new System.Drawing.Point(80, 15);
            this.customerBox.Name = "customerBox";
            this.customerBox.Size = new System.Drawing.Size(200, 20);
            this.customerBox.TabIndex = 1;
            this.customerBox.TextChanged += new System.EventHandler(this.customerBox_TextChanged);
            // 
            // quantityLabel
            // 
            this.quantityLabel.AutoSize = true;
            this.quantityLabel.Location = new System.Drawing.Point(12, 52);
            this.quantityLabel.Name = "quantityLabel";
            this.quantityLabel.TabIndex = 2;
            this.quantityLabel.Text = "수량";
            // 
            // quantityBox
            // 
            this.quantityBox.Location = new System.Drawing.Point(80, 49);
            this.quantityBox.Maximum = 999;
            this.quantityBox.Minimum = 1;
            this.quantityBox.Name = "quantityBox";
            this.quantityBox.Size = new System.Drawing.Size(80, 20);
            this.quantityBox.TabIndex = 3;
            this.quantityBox.Value = 1;
            // 
            // okButton
            // 
            this.okButton.Enabled = false;
            this.okButton.Location = new System.Drawing.Point(104, 90);
            this.okButton.Name = "okButton";
            this.okButton.Size = new System.Drawing.Size(85, 28);
            this.okButton.TabIndex = 4;
            this.okButton.Text = "확인";
            this.okButton.UseVisualStyleBackColor = true;
            this.okButton.Click += new System.EventHandler(this.okButton_Click);
            // 
            // cancelButton
            // 
            this.cancelButton.Location = new System.Drawing.Point(195, 90);
            this.cancelButton.Name = "cancelButton";
            this.cancelButton.Size = new System.Drawing.Size(85, 28);
            this.cancelButton.TabIndex = 5;
            this.cancelButton.Text = "취소";
            this.cancelButton.UseVisualStyleBackColor = true;
            this.cancelButton.Click += new System.EventHandler(this.cancelButton_Click);
            // 
            // OrderForm
            // 
            this.AcceptButton = this.okButton;
            this.AutoScaleDimensions = new System.Drawing.SizeF(6F, 13F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            this.CancelButton = this.cancelButton;
            this.ClientSize = new System.Drawing.Size(294, 130);
            this.Controls.Add(this.cancelButton);
            this.Controls.Add(this.okButton);
            this.Controls.Add(this.quantityBox);
            this.Controls.Add(this.quantityLabel);
            this.Controls.Add(this.customerBox);
            this.Controls.Add(this.customerLabel);
            this.Name = "OrderForm";
            this.Text = "새 주문";
            ((System.ComponentModel.ISupportInitialize)(this.quantityBox)).EndInit();
            this.ResumeLayout(false);
            this.PerformLayout();
        }

        #endregion

        private System.Windows.Forms.Label customerLabel;
        private System.Windows.Forms.TextBox customerBox;
        private System.Windows.Forms.Label quantityLabel;
        private System.Windows.Forms.NumericUpDown quantityBox;
        private System.Windows.Forms.Button okButton;
        private System.Windows.Forms.Button cancelButton;
    }
}
