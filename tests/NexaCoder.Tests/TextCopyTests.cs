using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using NexaCoder.Desktop.Services;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Copy and cut in the desktop app's text boxes. The clipboard is a fake: running the tests leaves the user's alone.</summary>
    public class TextCopyTests
    {
        [Fact]
        public void Copy_takes_the_selection_with_windows_line_endings()
        {
            var copied = OnUiThread(() =>
            {
                var box = new TextBox { Text = "one\ntwo\nthree", IsReadOnly = true };
                box.Select(0, 7);
                ApplicationCommands.Copy.Execute(null, box);
                Assert.Equal("one\ntwo\nthree", box.Text);
            });

            Assert.Equal(new[] { "one\r\ntwo" }, copied);
        }

        [Fact]
        public void Cut_removes_the_selection_and_undo_brings_it_back()
        {
            var copied = OnUiThread(() =>
            {
                // A text box keeps undo history only in a shown window: one off screen that does not take the focus.
                var box = new TextBox { Text = "hello world" };
                var window = new Window
                {
                    Content = box, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                    Left = -10000, Top = -10000, Width = 200, Height = 50,
                };
                window.Show();
                try
                {
                    box.Select(5, 6);
                    ApplicationCommands.Cut.Execute(null, box);
                    Assert.Equal("hello", box.Text);
                    Assert.True(box.Undo());
                    Assert.Equal("hello world", box.Text);
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.Equal(new[] { " world" }, copied);
        }

        [Fact]
        public void Cut_keeps_the_text_when_the_clipboard_stays_busy()
        {
            OnUiThread(() =>
            {
                var box = new TextBox { Text = "hello world" };
                box.Select(5, 6);
                ApplicationCommands.Cut.Execute(null, box);
                Assert.Equal("hello world", box.Text);
            }, clipboardWorks: false);
        }

        [Fact]
        public void Nothing_is_copied_without_a_selection_and_read_only_text_is_not_cut()
        {
            var copied = OnUiThread(() =>
            {
                var box = new TextBox { Text = "hello" };
                ApplicationCommands.Copy.Execute(null, box);
                ApplicationCommands.Cut.Execute(null, box);
                Assert.Equal("hello", box.Text);

                var readOnly = new TextBox { Text = "hello world", IsReadOnly = true };
                readOnly.Select(5, 6);
                ApplicationCommands.Cut.Execute(null, readOnly);
                Assert.Equal("hello world", readOnly.Text);
            });

            Assert.Empty(copied);
        }

        [Fact]
        public void Rich_text_is_copied_as_plain_text()
        {
            var copied = OnUiThread(() =>
            {
                var heading = new Paragraph(new Run("Plain "));
                heading.Inlines.Add(new Bold(new Run("bold")));
                var code = new Paragraph(new Run("var x = 1;"));
                code.Inlines.Add(new LineBreak());
                code.Inlines.Add(new Run("return x;"));
                var box = new RichTextBox(new FlowDocument()) { IsReadOnly = true };
                box.Document.Blocks.Add(heading);
                box.Document.Blocks.Add(code);
                box.SelectAll();
                ApplicationCommands.Copy.Execute(null, box);
            });

            Assert.Equal(new[] { "Plain bold\r\nvar x = 1;\r\nreturn x;\r\n" }, copied);
        }

        /// <summary>Runs <paramref name="test"/> on a thread WPF controls can live on; returns what was put on the fake clipboard.</summary>
        static List<string> OnUiThread(Action test, bool clipboardWorks = true)
        {
            var copied = new List<string>();
            Exception? error = null;
            var thread = new Thread(() =>
            {
                var put = TextCopy.Put;
                TextCopy.Put = (_, text) =>
                {
                    copied.Add(text);
                    return clipboardWorks;
                };
                try
                {
                    TextCopy.Register();
                    test();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    TextCopy.Put = put;
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
            return copied;
        }
    }
}
