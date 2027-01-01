using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NexaCoder.Desktop.Controls;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;
using NexaCoder.Desktop.ViewModels;
using NexaFramework.Design;
using NexaFramework.Design.ViewModels;
using NexaFramework.Design.Wpf;

namespace NexaCoder.Desktop
{
    /// <summary>The window: keyboard handling, focus, scrolling and the busy animation. Everything else is in <see cref="MainViewModel"/>.</summary>
    public partial class MainWindow : Window
    {
        readonly MainViewModel _vm;
        readonly string? _startFolder;
        readonly bool _continueLatest;

        /// <summary>The view stays at the end of the conversation.</summary>
        bool StickToBottom
        {
            get => ChatPanel.GetFollowsEnd(FeedScroll);
            set => ChatPanel.SetFollowsEnd(FeedScroll, value);
        }

        public MainWindow(string? folder, bool continueLatest)
        {
            InitializeComponent();
            _startFolder = folder;
            _continueLatest = continueLatest;

            _settingsPath = DesktopSettings.DefaultPath;
            _settings = DesktopSettings.Load(_settingsPath);
            // Agent events at Background priority: a fast stream of them never holds up typing or painting.
            _vm = new MainViewModel(action => Dispatcher.BeginInvoke(action, DispatcherPriority.Background), _settings, _settingsPath)
            {
                PickFolder = () => NativeMethods.PickFolder(this, _vm!.HasFolder ? _vm.Root : null),
                PickFiles = PickFiles,
                Confirm = (title, message) => title == "Goal" ? Ask(title, message, "Start", false) : Ask(title, message, title),
                CloseWindow = Close,
            };
            DataObject.AddPastingHandler(PromptBox, PromptBox_Pasting);
            _vm.PromptReplaced += () => Dispatcher.BeginInvoke(new Action(() => PromptBox.CaretIndex = PromptBox.Text.Length), DispatcherPriority.Input);
            _vm.PromptCaretRequested += caret => Dispatcher.BeginInvoke(new Action(() =>
            {
                PromptBox.CaretIndex = Math.Min(caret, PromptBox.Text.Length);
                PromptBox.Focus();
            }), DispatcherPriority.Input);
            _vm.PropertyChanged += OnViewModelChanged;
            _vm.Feed.PermissionAdded += OnPermissionAdded;
            _vm.Feed.ChoiceAdded += OnChoiceAdded;
            _vm.RequestFinished += () =>
            {
                if (!IsActive) NativeMethods.FlashTaskbar(this);
            };
            // A click on a diff line number, a changed file or an @ file (EditorCommands.Open, from anywhere in the window).
            CommandBindings.Add(new CommandBinding(EditorCommands.Open, (_, e) =>
            {
                if (e.Parameter is FileLocation location) _vm.OpenInEditor(location);
                e.Handled = true;
            }));
            DataContext = _vm;

            AllowDrop = true;
            RestorePlacement(_settings);
            SourceInitialized += (_, _) => NativeMethods.UseDarkTitleBar(this);
            Loaded += OnLoaded;
            Closing += OnClosing;
            Closed += (_, _) => _vm.Dispose();
            SizeChanged += (_, _) => UpdateNarrow();
            BusyTrack.SizeChanged += (_, _) => UpdateBusyBar();
        }

        readonly DesktopSettings _settings;
        readonly string _settingsPath;

        /// <summary>Below this width (at zoom 1) the sidebar hides; ctrl+b still shows it.</summary>
        const double NarrowWidth = 960;

        void UpdateNarrow() => _vm.IsNarrow = ActualWidth / _vm.Zoom < NarrowWidth;

        // ---- size and place, remembered ------------------------------------------------------

        void RestorePlacement(DesktopSettings settings)
        {
            if (settings.WindowBounds is { } b)
            {
                // Only when the saved place is still on a screen: a monitor may have been unplugged since.
                var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
                var saved = new Rect(b[0], b[1], b[2], b[3]);
                if (screen.IntersectsWith(saved) && Rect.Intersect(screen, saved) is { Width: >= 200, Height: >= 120 })
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = saved.Left;
                    Top = saved.Top;
                    Width = Math.Max(MinWidth, saved.Width);
                    Height = Math.Max(MinHeight, saved.Height);
                }
            }

            if (settings.Maximized) WindowState = WindowState.Maximized;
        }

        /// <summary>
        /// Asks first: the button says what it does. When the answer can lose work, the button is red and enter answers Cancel
        /// until the user moves to it.
        /// </summary>
        bool Ask(string title, string text, string accept, bool canLoseWork = true) =>
            MessageDialog.Show(this, new DialogQuestion(title, text) { AcceptText = accept, IsDestructive = canLoseWork }) == DialogAnswer.Accept;

        /// <summary>Set once the user agreed to stop the agent and quit; a second close while it stops closes at once.</summary>
        bool _quitting;

        async void OnClosing(object? sender, CancelEventArgs e)
        {
            if (_vm.IsBusy && !_quitting)
            {
                // Closing at once would skip what stopping does: end the commands the agent started (builds, tests) and
                // save the last step, so /undo still works after -c. So stop first, wait for it, then close.
                e.Cancel = true;
                if (!Ask("Stop the agent and quit?", "The agent is still working. The session is saved; what it already changed stays changed.", "Stop and quit"))
                {
                    return;
                }

                _quitting = true;
                _vm.Stop();
                await _vm.WaitIdleAsync(TimeSpan.FromSeconds(15));
                Close();
                return;
            }

            // The same settings object the view model keeps up to date (recent folders, sidebar, zoom).
            var settings = _settings;
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            if (!bounds.IsEmpty && bounds.Width > 0) settings.WindowBounds = new[] { bounds.Left, bounds.Top, bounds.Width, bounds.Height };
            settings.Maximized = WindowState == WindowState.Maximized;
            settings.Save(_settingsPath);
        }

        async void OnLoaded(object sender, RoutedEventArgs e)
        {
            PromptBox.Focus();
            await _vm.StartAsync(_startFolder, _continueLatest);
            PromptBox.Focus();
        }

        void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.IsBusy):
                    UpdateBusyBar();
                    if (!_vm.IsBusy) FocusPrompt();
                    break;
                case nameof(MainViewModel.Picker):
                    if (_vm.Picker is not null) Dispatcher.BeginInvoke(new Action(() => PickerSearch.Focus()), DispatcherPriority.Input);
                    else FocusPrompt();
                    break;
                case nameof(MainViewModel.IsHome):
                    if (_vm.IsHome) StickToBottom = true;
                    break;
                case nameof(MainViewModel.ShownFeed):
                    // Another conversation: its end, as with a new one.
                    StickToBottom = true;
                    FocusPrompt();
                    break;
                case nameof(MainViewModel.Zoom):
                    UpdateNarrow();
                    break;
            }
        }

        void FocusPrompt()
        {
            if (_vm.Feed.PendingPermission is not null || _vm.Feed.PendingChoice is not null || _vm.Picker is not null) return;
            Dispatcher.BeginInvoke(new Action(() => PromptBox.Focus()), DispatcherPriority.Input);
        }

        // ---- approvals --------------------------------------------------------------------

        void OnPermissionAdded(PermissionItem item)
        {
            StickToBottom = true;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PermissionItem.IsPending) && !item.IsPending) FocusPrompt();
            };
        }

        void OnChoiceAdded(WorkPlaceItem item)
        {
            StickToBottom = true;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(WorkPlaceItem.IsPending)) FocusPrompt();
            };
        }

        /// <summary>The first button of the question where to work, in the same way as for an approval.</summary>
        void ChoiceButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: WorkPlaceItem { IsPending: true } } button) FocusUnlessTyping(button);
        }

        /// <summary>
        /// The Allow button of a new approval card takes the focus, so Enter answers it, but not while the user is typing:
        /// a card that appears mid-word would otherwise take the next space or enter as "allow".
        /// </summary>
        void PermissionButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: PermissionItem { IsPending: true } } button) FocusUnlessTyping(button);
        }

        void FocusUnlessTyping(Button button)
        {
            var typing = PromptBox.IsKeyboardFocused && (PromptBox.Text.Length > 0 || DateTime.UtcNow - _lastPromptKey < TypingPause);
            if (_vm.Picker is null && !typing && !IsReasonBox(Keyboard.FocusedElement)) Dispatcher.BeginInvoke(new Action(() => Keyboard.Focus(button)), DispatcherPriority.Input);
        }

        static bool IsReasonBox(object? element) => element is TextBox { Tag: "reason" };

        // ---- keys -------------------------------------------------------------------------

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (e.Handled) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var ctrl = Keyboard.Modifiers == ModifierKeys.Control;

            if (ctrl)
            {
                switch (key)
                {
                    case Key.P:
                        if (_vm.Picker is null) _vm.ShowCommands();
                        else _vm.ClosePicker();
                        e.Handled = true;
                        return;
                    case Key.N:
                        _vm.ClosePicker();
                        _vm.NewSession();
                        e.Handled = true;
                        return;
                    case Key.O:
                        _vm.ClosePicker();
                        _vm.RunSafely(_vm.PickAndOpenFolderAsync);
                        e.Handled = true;
                        return;
                    case Key.U:
                        _vm.ClosePicker();
                        _vm.PickAndAttach();
                        e.Handled = true;
                        return;
                    case Key.L:
                        if (_vm.Picker is null) _vm.ShowSessions();
                        else _vm.ClosePicker();
                        e.Handled = true;
                        return;
                    case Key.B:
                        _vm.ToggleSidebar();
                        e.Handled = true;
                        return;
                    case Key.OemPlus:
                    case Key.Add:
                        _vm.Zoom += 0.1;
                        e.Handled = true;
                        return;
                    case Key.OemMinus:
                    case Key.Subtract:
                        _vm.Zoom -= 0.1;
                        e.Handled = true;
                        return;
                    case Key.D0:
                    case Key.NumPad0:
                        _vm.Zoom = 1.0;
                        e.Handled = true;
                        return;
                }
            }

            if (_vm.Picker is not null) return;

            // Before anything else esc could mean: a question that waits, then the way back from a subagent's conversation.
            if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && _vm.Feed.PendingPermission is null && _vm.Suggestions.Count == 0)
            {
                if (_vm.Feed.PendingChoice is { } choice)
                {
                    choice.HereCommand.Execute(null);
                    e.Handled = true;
                    return;
                }

                if (_vm.ShownSubagent is not null)
                {
                    _vm.CloseSubagent();
                    e.Handled = true;
                    return;
                }
            }

            // Esc stops the agent wherever the focus is (the prompt handles it itself, to close suggestions first).
            if (key == Key.Escape && _vm.IsBusy && _vm.Feed.PendingPermission is null && !ReferenceEquals(Keyboard.FocusedElement, PromptBox))
            {
                _vm.Stop();
                e.Handled = true;
                return;
            }

            // An approval waits: esc rejects (with the reason typed, if any) wherever the focus is. Allowing takes a key on the
            // card itself: enter on its focused button, or a. Keys typed anywhere else (the prompt, an answer) never allow.
            var pending = _vm.Feed.PendingPermission;
            if (pending is null || Keyboard.Modifiers != ModifierKeys.None) return;
            var focused = Keyboard.FocusedElement;
            if (key == Key.Escape || (key == Key.Enter && IsReasonBox(focused)))
            {
                pending.RejectCommand.Execute(null);
                e.Handled = true;
            }
            else if (key == Key.A && focused is not TextBoxBase && focused is FrameworkElement { DataContext: var item } && ReferenceEquals(item, pending))
            {
                pending.AlwaysCommand.Execute(null);
                e.Handled = true;
            }
        }

        /// <summary>Typing while the focus is on a button or on read-only text (after a click) goes to the prompt.</summary>
        protected override void OnPreviewTextInput(TextCompositionEventArgs e)
        {
            base.OnPreviewTextInput(e);
            if (e.Handled || e.Text.Length == 0 || char.IsControl(e.Text[0]) || _vm.Picker is not null) return;
            if (Keyboard.FocusedElement is TextBoxBase { IsReadOnly: false }) return;
            PromptBox.Focus();
            PromptBox.SelectedText = e.Text;
            PromptBox.CaretIndex = PromptBox.SelectionStart + PromptBox.SelectionLength;
            e.Handled = true;
        }

        /// <summary>Ctrl+wheel changes the text size.</summary>
        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            base.OnPreviewMouseWheel(e);
            if (e.Handled || Keyboard.Modifiers != ModifierKeys.Control) return;
            _vm.Zoom += e.Delta > 0 ? 0.1 : -0.1;
            e.Handled = true;
        }

        /// <summary>The view model completes the @ the caret is in.</summary>
        void PromptBox_SelectionChanged(object sender, RoutedEventArgs e) => _vm.PromptCaret = PromptBox.CaretIndex;

        /// <summary>When a key was last pressed in the prompt: an approval card that appears soon after does not take the focus.</summary>
        DateTime _lastPromptKey = DateTime.MinValue;

        static readonly TimeSpan TypingPause = TimeSpan.FromSeconds(2);

        bool _tablePastePending;

        // Normal WPF paste (including its context menu), before the large selection enters the bound TextBox.
        async void PromptBox_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (_tablePastePending || e.IsDragDrop) return;
            string? raw;
            try { raw = e.SourceDataObject.GetData(DataFormats.UnicodeText, false) as string; }
            catch (System.Runtime.InteropServices.ExternalException) { return; }
            if (raw is null || !NexaCoder.Core.Text.ClipboardTable.IsLargeCandidate(raw)) return;

            e.CancelCommand();
            var draft = PromptBox.Text;
            var start = PromptBox.SelectionStart;
            var length = PromptBox.SelectionLength;
            _tablePastePending = true;
            bool wasReadOnly = PromptBox.IsReadOnly;
            PromptBox.IsReadOnly = true;
            try
            {
                var marker = await _vm.PrepareClipboardTableAsync(raw);
                if (marker is null && raw.Length > 250_000)
                {
                    _vm.Feed.AddNotice("The large clipboard text is not a supported rectangular table. Paste smaller ranges or use Ctrl+Shift+V for raw text.", NoticeLevel.Warning);
                    return;
                }
                if (!IsLoaded) return;
                PromptBox.IsReadOnly = wasReadOnly;
                if (PromptBox.Text == draft) PromptBox.Select(start, length);
                else PromptBox.Select(PromptBox.Text.Length, 0);
                PromptBox.SelectedText = marker is null ? raw : "\n" + marker + "\n";
                PromptBox.CaretIndex = PromptBox.SelectionStart + PromptBox.SelectionLength;
                if (marker is not null)
                    _vm.Feed.AddNotice("Spreadsheet cells attached in session memory. Only requested row ranges are sent to the configured model; Ctrl+Shift+V pastes raw text.", NoticeLevel.Info);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _vm.Feed.AddNotice("Table paste: " + ex.Message, NoticeLevel.Warning);
            }
            finally
            {
                PromptBox.IsReadOnly = wasReadOnly;
                _tablePastePending = false;
            }
        }

        void PromptBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            _lastPromptKey = DateTime.UtcNow;
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            var plain = Keyboard.Modifiers == ModifierKeys.None;

            // Explicit bypass for tabular-looking code/text, without the automatic table attachment.
            if (e.Key == Key.V && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                e.Handled = true;
                if (_tablePastePending) return;
                try { if (Clipboard.ContainsText(TextDataFormat.UnicodeText)) PromptBox.SelectedText = Clipboard.GetText(TextDataFormat.UnicodeText); }
                catch (System.Runtime.InteropServices.ExternalException) { _vm.Feed.AddNotice("Clipboard is busy. Try again.", NoticeLevel.Warning); }
                return;
            }
            // Files copied in Explorer and pictures (a screenshot): attached. Text is left to the text box.
            if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (CopiedFiles() is { } copied)
                {
                    e.Handled = true;
                    _vm.RunSafely(() => _vm.AttachFilesAsync(copied));
                    return;
                }

                if (ClipboardPicture.Read() is { } picture)
                {
                    e.Handled = true;
                    _vm.RunSafely(() => _vm.AttachPictureAsync(picture));
                    return;
                }
            }

            // Enter while an IME (Korean, Japanese, Chinese) composes arrives as ImeProcessed: it still means send.
            if (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Enter && !shift && Keyboard.Modifiers != ModifierKeys.Control && _vm.Suggestions.Count == 0)
            {
                e.Handled = true;
                Submit();
                return;
            }

            // The same with a list open ("/ㅡ체", "@주문"): it takes the choice, once the syllable is in the text.
            if (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Enter && plain)
            {
                e.Handled = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _vm.FinishSuggestions();
                    if (_vm.Suggestions.Count == 0 || !_vm.AcceptSuggestion(run: true)) Submit();
                }), DispatcherPriority.Background);
                return;
            }

            if (e.Key is Key.Enter or Key.Tab or Key.Up or Key.Down) _vm.FinishSuggestions();
            if (_vm.Suggestions.Count > 0 && (plain || e.Key == Key.Tab))
            {
                switch (e.Key)
                {
                    case Key.Up:
                        _vm.MoveSuggestion(-1);
                        e.Handled = true;
                        return;
                    case Key.Down:
                        _vm.MoveSuggestion(1);
                        e.Handled = true;
                        return;
                    case Key.Tab:
                        e.Handled = _vm.AcceptSuggestion(run: false);
                        return;
                    case Key.Enter:
                        e.Handled = _vm.AcceptSuggestion(run: true);
                        return;
                    case Key.Escape:
                        _vm.DismissSuggestions();
                        e.Handled = true;
                        return;
                }
            }

            switch (e.Key)
            {
                case Key.Enter when !shift && Keyboard.Modifiers != ModifierKeys.Control:
                    e.Handled = true;
                    Submit();
                    break;
                case Key.Tab when plain:
                    e.Handled = true;
                    _vm.ToggleMode();
                    break;
                case Key.Escape:
                    e.Handled = true;
                    _vm.Stop();
                    break;
                case Key.Up when plain && OnFirstLine() && (_vm.Prompt.Length == 0 || _vm.IsBrowsingHistory):
                    e.Handled = _vm.BrowseHistory(-1);
                    break;
                case Key.Down when plain && OnLastLine() && _vm.IsBrowsingHistory:
                    e.Handled = _vm.BrowseHistory(1);
                    break;
            }
        }

        /// <summary>
        /// Sends the prompt once input already queued has been handled: with an IME, the last character being composed (a Korean
        /// syllable, say) is committed to the text after this key; sending at once would leave it behind in the prompt.
        /// </summary>
        void Submit()
        {
            if (_tablePastePending) return;
            StickToBottom = true;
            Dispatcher.BeginInvoke(new Action(() => _vm.RunSafely(_vm.SubmitAsync)), DispatcherPriority.Background);
        }

        void Send_Click(object sender, RoutedEventArgs e)
        {
            PromptBox.Focus();
            Submit();
        }

        bool OnFirstLine() => PromptBox.GetLineIndexFromCharacterIndex(PromptBox.CaretIndex) <= 0;

        bool OnLastLine()
        {
            var lines = PromptBox.LineCount;
            return lines <= 1 || PromptBox.GetLineIndexFromCharacterIndex(PromptBox.CaretIndex) >= lines - 1;
        }

        // ---- picker and suggestions ---------------------------------------------------------

        void PickerSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var picker = _vm.Picker;
            if (picker is null) return;
            switch (e.Key)
            {
                case Key.Up:
                    picker.Move(-1);
                    e.Handled = true;
                    break;
                case Key.Down:
                    picker.Move(1);
                    e.Handled = true;
                    break;
                case Key.PageUp:
                    picker.Move(-8);
                    e.Handled = true;
                    break;
                case Key.PageDown:
                    picker.Move(8);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    picker.Choose();
                    e.Handled = true;
                    break;
                case Key.Escape:
                    _vm.ClosePicker();
                    e.Handled = true;
                    break;
                case Key.Tab:
                    e.Handled = true;
                    break;
            }
        }

        void PickerList_Click(object sender, MouseButtonEventArgs e)
        {
            if (ItemUnder(e.OriginalSource) is PickerEntry entry) _vm.Picker?.Choose(entry);
        }

        void SuggestionList_Click(object sender, MouseButtonEventArgs e)
        {
            if (ItemUnder(e.OriginalSource) is Commands.PromptSuggestion suggestion)
            {
                _vm.SelectedSuggestion = suggestion;
                _vm.AcceptSuggestion(run: true);
                PromptBox.Focus();
            }
        }

        static object? ItemUnder(object source)
        {
            for (var element = source as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            {
                if (element is ListBoxItem item) return item.DataContext;
            }

            return null;
        }

        void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ListBox { SelectedItem: { } selected } list) list.ScrollIntoView(selected);
        }

        void Overlay_MouseDown(object sender, MouseButtonEventArgs e) => _vm.ClosePicker();

        void Dialog_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

        // ---- feed scrolling -----------------------------------------------------------------

        /// <summary>Follows new output while the view is at the bottom; scrolling up stops that until the bottom is reached again.</summary>
        void FeedScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
            {
                // New output, or less room (a taller prompt, the / list, a smaller window): stay at the bottom if there before.
                if (StickToBottom) FeedScroll.ScrollToEnd();
            }
            else if (e.VerticalChange != 0)
            {
                StickToBottom = FeedScroll.VerticalOffset >= FeedScroll.ScrollableHeight - 4;
            }
        }

        /// <summary>
        /// The wheel scrolls the conversation, also over messages, notices and diffs: their text boxes would otherwise take it.
        /// A box that can still scroll itself in that direction (a long tool output) scrolls first.
        /// </summary>
        void FeedScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
            for (var element = e.OriginalSource as DependencyObject; element is not null && !ReferenceEquals(element, FeedScroll); element = ParentOf(element))
            {
                if (element is ScrollViewer inner && inner.ScrollableHeight > 0 &&
                    (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight))
                {
                    return;
                }
            }

            FeedScroll.ScrollToVerticalOffset(FeedScroll.VerticalOffset - e.Delta / 120.0 * SystemParameters.WheelScrollLines * 16);
            e.Handled = true;
        }

        static DependencyObject? ParentOf(DependencyObject element) =>
            element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

        // ---- busy bar -----------------------------------------------------------------------

        void UpdateBusyBar()
        {
            if (!_vm.IsBusy || BusyTrack.ActualWidth <= 0)
            {
                BusyShift.BeginAnimation(TranslateTransform.XProperty, null);
                BusyBar.Visibility = Visibility.Hidden;
                return;
            }

            BusyBar.Visibility = Visibility.Visible;
            var sweep = new DoubleAnimation(-BusyBar.Width, BusyTrack.ActualWidth, TimeSpan.FromSeconds(1.4))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            BusyShift.BeginAnimation(TranslateTransform.XProperty, sweep);
        }

        // ---- files: dropped, pasted or chosen -------------------------------------------------------

        // Before the text boxes see it (Preview): they take a drag over them for themselves and refuse files.
        protected override void OnPreviewDragEnter(DragEventArgs e) => ShowDropEffect(e);

        protected override void OnPreviewDragOver(DragEventArgs e) => ShowDropEffect(e);

        void ShowDropEffect(DragEventArgs e)
        {
            if (DroppedPaths(e) is not { } paths) return;
            e.Effects = (_vm.OpensFolder(paths) ? DragDropEffects.Link : DragDropEffects.Copy) & e.AllowedEffects;
            if (e.Effects == DragDropEffects.None) e.Effects = e.AllowedEffects & (DragDropEffects.Copy | DragDropEffects.Link);
            e.Handled = true;
        }

        protected override void OnPreviewDrop(DragEventArgs e)
        {
            if (DroppedPaths(e) is not { } paths) return;
            ShowDropEffect(e); // the answer to Explorer: never "moved", which would let it remove the files
            Activate();

            // Explorer waits until this returns: opening a project or showing a message comes after it.
            Dispatcher.BeginInvoke(new Action(() => _vm.RunSafely(() => _vm.DropAsync(paths))), DispatcherPriority.Input);
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        static string[]? DroppedPaths(DragEventArgs e) =>
            e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths ? paths : null;

        /// <summary>The files copied in Explorer; null when the clipboard holds something else or another program has it open.</summary>
        static string[]? CopiedFiles()
        {
            try
            {
                return Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().Cast<string>().ToArray() : null;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                return null;
            }
        }

        string[]? PickFiles()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Attach files to the request",
                Multiselect = true,
                InitialDirectory = _vm.Root,
                Filter = "Files and pictures|*.*|Pictures|*.png;*.jpg;*.jpeg;*.jfif;*.gif;*.bmp;*.tif;*.tiff;*.webp;*.heic;*.avif|Excel workbooks|*.xlsx;*.xlsm;*.xltx;*.xltm|Word documents|*.docx;*.doc;*.docm;*.dotx;*.dot;*.odt|SQLite databases|*.db;*.db3;*.sqlite;*.sqlite3",
            };
            return dialog.ShowDialog(this) == true ? dialog.FileNames : null;
        }
    }
}
