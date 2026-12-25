---
name: wpf
description: WPF windows: XAML with the C# behind it
words: WPF
files: *.xaml, *.xaml.cs
projects: PresentationFramework, <UseWPF>true
---
- The build does not find most mistakes in XAML: a binding to a name that does not exist shows nothing, and a missing resource key ends the program when the window opens. Check each {Binding Name} against a public property of the class behind it, and each key against an x:Key.
- Read the XAML and its view model before changing either, and do it the way the control next to it does.
- Data and commands belong in the view model. Code-behind is for what concerns only the window.

## Search and filter (찾는, 찾기, 검색, 필터, 걸러, search, filter)
- Filter the view, not the list: CollectionViewSource.GetDefaultView(Orders).Filter, and Refresh() when the text changes. Totals and saving still go over all items.
- Bind the search box with UpdateSourceTrigger=PropertyChanged.

## Input checks (입력 검사, 잘못 입력, 음수, 오류 표시, 유효, 빨간, validation, validate, invalid, IDataErrorInfo)
- Let the setter take the wrong value and report it with IDataErrorInfo on the item and ValidatesOnDataErrors=True in the binding: WPF then draws the red border. Do not throw in the setter.
- The save command looks at the same check in its CanExecute, over all items and not only the selected one.

## New window or UserControl (UserControl, 사용자 정의 컨트롤, 새 창, 새 컨트롤, 새 화면, 대화 상자, new window, dialog, new control)
- Two files: X.xaml with x:Class="Namespace.X", and X.xaml.cs with public partial class X : UserControl whose constructor calls InitializeComponent().
- Use it with xmlns:local="clr-namespace:Namespace" and <local:X />.
- A UserControl inherits the DataContext of the place it stands in: do not set DataContext = this. The window around it is Window.GetWindow(this).
- A dialog: set Owner, call ShowDialog(), and set DialogResult to close it.

## Threads and slow work (스레드, 멈추, 멈춰, 느려, 비동기, thread, freeze, freezes, async, Dispatcher)
- Controls and an ObservableCollection on the screen are changed on the UI thread only: await Task.Run(...) for the slow part and change them after the await, or Dispatcher.BeginInvoke from an event of another thread.
- Turn the command off while the work runs, and on again in finally.

## Layout (크기, 배치, 정렬, 맞춰, 맞추, 높이, 너비, 스크롤, 잘려, 밀려, 넘치, 간격, 여백, 레이아웃, layout, resize, scroll, margin, size)
- A StackPanel gives its children all the height they ask for: a list in it does not scroll and pushes what follows out of the window. Use a Grid with RowDefinition Height="*" for the list and "Auto" for the rest.
- Set Grid.Row on every child, and number the rows below again after inserting one.
- ListView and DataGrid scroll by themselves: no ScrollViewer around them.
- Margin and alignment instead of fixed sizes; MinWidth and MinHeight on the window.

## Styles and resources (스타일, 똑같이, 제각각, 색, 색상, 배경색, 글자색, 테마, 모양, 리소스, 브러시, style, styles, theme, resource, brush, color, StaticResource)
- A value on the element itself (Width="80") wins over its style and over triggers: remove it from the element, and put the default into a Setter of the style.
- A StaticResource has to be defined before it is used: earlier in the same file, or in a dictionary that App.xaml merges. A dictionary that uses the keys of another is merged after it.
- A Style without x:Key applies to every control of its TargetType. BasedOn keeps what an existing style sets.

## Triggers and visibility (숨기, 보이게, 사라지, 안내, 비어, 없을 때, 굵, 강조, 트리거, trigger, visible, visibility, hide, empty, bold, highlight)
- Show or hide with a Style and a DataTrigger: the default Visibility in a Setter of the style, the other one in the trigger. Not on the element itself, that would win.
- A trigger on the number of items binds to Orders.Count with Value="0"; it follows an ObservableCollection by itself.
- For the look of a row use ListView.ItemContainerStyle (TargetType ListViewItem) or DataGrid.RowStyle. A binding there sees the item, whose property has to raise PropertyChanged.

## Commands and buttons (버튼, 명령, 누를 수, 활성, 비활성, 삭제, button, buttons, command, enable, disable, delete)
- Bind Command to an ICommand property of the view model that is made like the others there. CanExecute turns the button off; do not bind IsEnabled as well.
- CanExecute is asked again only when CanExecuteChanged is raised: see how the existing command class does it.
- A command on the selected item: bind SelectedItem, return false from CanExecute when it is null, and remove the item from the list on the screen and from the data behind it.

## Change notification (바뀌, 바뀐, 바꾸면, 갱신, 합계, 안 보, update, updated, refresh, notify, binding, 바인딩, PropertyChanged)
- The setter of a shown property raises PropertyChanged. A computed property needs it too, wherever one of its values changes.
- ObservableCollection reports added and removed items, not changes inside an item. For a total over the items, listen to PropertyChanged of each item: subscribe when it is added, unsubscribe when it is removed.
- Fill or clear the ObservableCollection; do not replace it behind a property without notification.
- A TextBox writes back when it loses the focus; UpdateSourceTrigger=PropertyChanged does it with each key.
