using System.Windows.Input;

namespace NexaCoder.Desktop.Controls
{
    /// <summary>
    /// Commands any part of the window can raise without knowing the view model: the window handles them (MainWindow.xaml.cs).
    /// </summary>
    public static class EditorCommands
    {
        /// <summary>Opens the <see cref="Text.FileLocation"/> given as the parameter in the editor; a null parameter does nothing.</summary>
        public static RoutedUICommand Open { get; } = new("Open in editor", "OpenInEditor", typeof(EditorCommands));
    }
}
