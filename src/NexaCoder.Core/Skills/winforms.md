---
name: winforms
description: Windows Forms: the form, its designer file and its events
words: 윈폼, 윈도우 폼, WinForms, WinForm, Windows Forms
files: *.Designer.cs
projects: System.Windows.Forms, <UseWindowsForms>true
---
- Controls belong in X.Designer.cs, written as the designer writes them: a field at the end of the class, this.okButton = new System.Windows.Forms.Button() at the top of InitializeComponent, its properties in a block of its own, and this.Controls.Add(this.okButton).
- No conditions, loops, lambdas or calls to own methods in InitializeComponent, or the designer cannot open the form. Connect events there with this.okButton.Click += new System.EventHandler(this.OkButton_Click), and write the method in X.cs.

## New form or dialog (새 폼, 폼을 추가, 폼을 만들, 대화 상자, 입력 창, 확인 버튼, 취소 버튼, new form, dialog, DialogResult)
- Two files, both public partial class X: X.cs with : Form and a constructor that calls InitializeComponent(), and X.Designer.cs with components, Dispose(bool) and InitializeComponent().
- In a classic project file: <Compile Include="X.cs"><SubType>Form</SubType></Compile> and <Compile Include="X.Designer.cs"><DependentUpon>X.cs</DependentUpon></Compile>.
- AcceptButton and CancelButton are the buttons for Enter and Esc. Cancel has DialogResult.Cancel in the designer; OK checks the input first and sets DialogResult = DialogResult.OK only when it is right.
- NumericUpDown: set Minimum and Maximum before Value.

## Threads and slow work (스레드, 크로스 스레드, 멈추, 멈춰, 멈춥, 비동기, thread, cross-thread, freeze, freezes, async, InvokeRequired)
- Controls are used only on the thread that made them. A handler for an event of another thread starts with: if (InvokeRequired) { BeginInvoke(new Action(() => Handler(sender, e))); return; }
- Every control in that handler is behind it, not only the one in the exception. Never set CheckForIllegalCrossThreadCalls to false.
- Slow work: an async event handler with await Task.Run(...); turn the button off before it and on again in finally.
- The form may be closed by then: unsubscribe in FormClosed, and check IsDisposed.

## DataGridView (표를, 표의, 표에, 표가, 그리드, 열 너비, 줄 배경, DataGridView, grid, column, columns, row, rows)
- Numbers: give their column (priceColumn.DefaultCellStyle) Alignment = MiddleRight and Format = "N0". The DefaultCellStyle of the grid is for all columns. To use the whole width: grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, with FillWeight for each column. AutoResizeColumns does not do that.
- Colour rows by their value right after filling the grid (row.DefaultCellStyle.BackColor), each time it is filled, or in CellFormatting (e.CellStyle.BackColor). That runs for each cell: for the whole row read the value from grid.Rows[e.RowIndex] and do not test e.ColumnIndex.
- CurrentRow is null in an empty grid. DataBoundItem is null unless the grid has a DataSource: for rows from Rows.Add read the cell with the key, or keep the object in the Tag of the row.
- With a DataSource use BindingList<T>: a List<T> does not report changes.

## Layout (크기, 배치, 맞춰, 맞추, 키우, 키워, 커지, 늘리, 붙어, 왼쪽, 오른쪽, 아래, 레이아웃, layout, resize, anchor, dock, size)
- Anchor names the edges a control keeps its distance to: all four for the list that grows, Bottom and Right for buttons at the lower right, Bottom and Left for text at the lower left. Without it: Top and Left.
- The distances are those of the designer file: Location and Size have to fit into ClientSize there.
- With Dock the control added last is docked first; the one with Fill is added to Controls first.
- A button next to others: same Size and Location.Y, and the same gap as between them. Give it a TabIndex.
