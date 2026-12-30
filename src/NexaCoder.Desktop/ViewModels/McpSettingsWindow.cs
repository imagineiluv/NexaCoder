using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NexaCoder.Core.Config;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>Server-specific, local settings. Saving does not touch the live connection.</summary>
    internal sealed class McpSettingsWindow : Window
    {
        readonly Func<bool, McpSettingsEditor> _open;
        readonly StackPanel _fields = new();
        readonly TextBlock _source = new() { TextWrapping = TextWrapping.Wrap };
        readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
        readonly CheckBox _project = new() { Content = "Project-specific YAML only", Margin = new Thickness(0, 8, 0, 8) };
        readonly Button _save = new() { Content = "Save settings", MinWidth = 110, Padding = new Thickness(12, 6, 12, 6) };
        readonly Button _reload = new() { Content = "Reload project (all MCP)", MinWidth = 165, Padding = new Thickness(12, 6, 12, 6), IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
        readonly Dictionary<string, Func<string>> _read = new(StringComparer.Ordinal);
        McpSettingsEditor _editor;
        bool _loading, _saved;
        public bool Saved => _saved;
        public bool ReloadRequested { get; private set; }

        public McpSettingsWindow(McpEntry entry, string root, Func<bool, McpSettingsEditor> open, bool pending = false)
        {
            _open = open;
            _reload.IsEnabled = pending;
            _editor = open(false);
            Title = "MCP settings — " + entry.Name;
            Width = 650; Height = 710; MinWidth = 430; MinHeight = 360;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            SetResourceReference(BackgroundProperty, "PanelBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");
            var layout = new DockPanel { Margin = new Thickness(20) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var close = new Button { Content = "Close", MinWidth = 65, Margin = new Thickness(6, 0, 0, 0) };
            close.Click += (_, _) => Close();
            buttons.Children.Add(_save); buttons.Children.Add(_reload); buttons.Children.Add(close);
            DockPanel.SetDock(buttons, Dock.Bottom); layout.Children.Add(buttons);
            DockPanel.SetDock(_status, Dock.Bottom); layout.Children.Add(_status);
            var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            layout.Children.Add(scroller);
            var body = new StackPanel();
            scroller.Content = body;
            body.Children.Add(new TextBlock { Text = entry.Name + "   •   " + entry.SidebarState, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
            body.Children.Add(new TextBlock { Text = "Current target: " + (entry.Target.Length == 0 ? root : entry.Target), TextWrapping = TextWrapping.Wrap });
            body.Children.Add(_project);
            body.Children.Add(_source);
            body.Children.Add(_fields);
            body.Children.Add(new TextBlock { Text = "Save affects only the configuration file. Formatting and comments may be normalized; unrelated setting values are preserved and the original file is backed up. The current connection does not change until you explicitly reload the project.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
            Content = layout;
            _project.Visibility = _editor.CanChooseProject ? Visibility.Visible : Visibility.Collapsed;
            _project.Checked += ScopeChanged; _project.Unchecked += ScopeChanged;
            _save.Click += (_, _) => Save();
            _reload.Click += (_, _) =>
            {
                if (MessageBox.Show(this, "Reloading will reopen the project and may stop or start other MCP servers, including configured simulators. Unsaved edits will not be applied. Continue?", "Reload project", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                ReloadRequested = true; Close();
            };
            Display();
        }

        bool Dirty() => _editor.Fields.Any(f => _read.TryGetValue(f.Key, out var read) && read() != f.Value);

        void ScopeChanged(object sender, RoutedEventArgs args)
        {
            if (_loading) return;
            try
            {
                if (Dirty() && MessageBox.Show(this, "Discard unsaved changes in this scope?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                { ResetScope(); return; }
                _editor = _open(_project.IsChecked == true);
                Display();
                ResetScope();
            }
            catch (Exception ex) { Error(ex.Message); ResetScope(); }
        }

        void ResetScope()
        {
            _loading = true;
            _project.IsChecked = _editor.ProjectScope;
            _loading = false;
        }

        void Display()
        {
            _fields.Children.Clear(); _read.Clear();
            _source.Text = "Save to: " + _editor.TargetPath + Environment.NewLine + "Effective transport: " + _editor.EffectiveMode +
                Environment.NewLine + "Settings layers:" + Environment.NewLine + _editor.Sources;
            foreach (var field in _editor.Fields)
            {
                _fields.Children.Add(new TextBlock { Text = field.Label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 3) });
                if (field.Key == "enabled" || field.Key == "allowLocalRun" || field.Key == "allowDraftWrite")
                {
                    var check = new CheckBox { Content = field.Key == "enabled" ? "Enabled" : "Explicitly allow", IsChecked = field.Value == "true" };
                    _fields.Children.Add(check);
                    _read[field.Key] = () => check.IsChecked == true ? "true" : "false";
                }
                else
                {
                    var box = new TextBox { Text = field.Value, Padding = new Thickness(6), MinHeight = 28 };
                    System.Windows.Automation.AutomationProperties.SetName(box, field.Label);
                    if (field.Key == "args") { box.AcceptsReturn = true; box.TextWrapping = TextWrapping.Wrap; box.MinHeight = 55; }
                    if (field.Key == "executable" || field.Key == "folder" || field.Key == "cwd" || field.Key.EndsWith("Settings", StringComparison.Ordinal))
                    {
                        var line = new DockPanel();
                        var browse = new Button { Content = "Browse…", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(5, 0, 0, 0) };
                        DockPanel.SetDock(browse, Dock.Right); line.Children.Add(browse); line.Children.Add(box);
                        browse.Click += (_, _) =>
                        {
                            if (field.Key == "folder" || field.Key == "cwd")
                            {
                                var selected = NexaCoder.Desktop.Services.NativeMethods.PickFolder(this, System.IO.Directory.Exists(box.Text) ? box.Text : null);
                                if (selected is not null) box.Text = selected;
                                return;
                            }
                            var picker = new Microsoft.Win32.OpenFileDialog { CheckFileExists = true,
                                Filter = field.Key == "executable" ? "Local executable|*.exe" : "YAML files|*.yaml;*.yml" };
                            if (picker.ShowDialog(this) == true) box.Text = picker.FileName;
                        };
                        _fields.Children.Add(line);
                    }
                    else _fields.Children.Add(box);
                    _read[field.Key] = () => box.Text;
                }
                var hint = new TextBlock { Text = field.Hint, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                _fields.Children.Add(hint);
            }
            _fields.IsEnabled = true; _save.IsEnabled = true; _status.Text = "";
        }

        void Save()
        {
            try
            {
                if (!_editor.Save(_read.ToDictionary(p => p.Key, p => p.Value()))) { _status.Text = "No changes to save."; return; }
                _saved = true; _reload.IsEnabled = true;
                _save.IsEnabled = false; _fields.IsEnabled = false; _project.IsEnabled = false;
                _status.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
                _status.Text = "Validated and saved. Live MCP connections are unchanged. Reload to apply." +
                    (_editor.BackupPath is { } backup ? Environment.NewLine + "Original backup: " + backup : "");
            }
            catch (Exception ex) { Error(ex.Message); }
        }

        void Error(string message)
        {
            _status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
            _status.Text = message;
        }
    }
}