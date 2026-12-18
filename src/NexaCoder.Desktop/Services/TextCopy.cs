using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace NexaCoder.Desktop.Services
{
    /// <summary>
    /// Copies text without WPF's Clipboard, which stalls the window for a second and then fails when another program watches
    /// the clipboard (see <see cref="NativeMethods.CopyText"/>). After <see cref="Register"/>, copy and cut in every text box
    /// (Ctrl+C, Ctrl+X, the context menu) come here. Only the text is copied: WPF also added rich text, which took this
    /// window's light-on-dark colors into Word.
    /// </summary>
    internal static class TextCopy
    {
        /// <summary>Puts text on the clipboard for the window with this handle; tests put a fake here.</summary>
        internal static Func<IntPtr, string, bool> Put = NativeMethods.CopyText;

        static bool _registered;

        /// <summary>Makes copy and cut in every text box of the app use <see cref="Copy"/>.</summary>
        public static void Register()
        {
            if (_registered) return;
            _registered = true;
            EventManager.RegisterClassHandler(typeof(TextBoxBase), CommandManager.PreviewExecutedEvent, new ExecutedRoutedEventHandler(OnPreviewExecuted));
        }

        /// <summary>Puts <paramref name="text"/> on the clipboard with Windows line endings; false when the clipboard stayed busy.</summary>
        public static bool Copy(Visual from, string text)
        {
            var owner = PresentationSource.FromVisual(from) is HwndSource source ? source.Handle : IntPtr.Zero;
            return Put(owner, WindowsLines(text));
        }

        internal static string WindowsLines(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

        static void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            bool cut = e.Command == ApplicationCommands.Cut;
            if (!cut && e.Command != ApplicationCommands.Copy) return;

            // Only in the box the command was sent to: on its way there the event also passes the boxes around it.
            // Cut in a read-only box does nothing, as WPF does.
            if (!ReferenceEquals(sender, e.OriginalSource) || (cut && ((TextBoxBase)sender).IsReadOnly)) return;
            string? text = sender switch
            {
                TextBox box => box.SelectedText,
                RichTextBox box => box.Selection.Text,
                _ => null,
            };
            if (text is null) return; // a kind of box this does not know: WPF copies

            e.Handled = true;
            if (text.Length == 0 || !Copy((Visual)sender, text)) return; // nothing selected, or not copied: cut keeps the text
            if (!cut) return;
            if (sender is TextBox textBox) textBox.SelectedText = "";
            else ((RichTextBox)sender).Selection.Text = "";
        }
    }
}
