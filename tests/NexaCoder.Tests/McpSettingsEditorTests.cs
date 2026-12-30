using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NexaCoder.Core.Config;
using Xunit;

namespace NexaCoder.Tests
{
    public class McpSettingsEditorTests
    {
        [Fact]
        public void Personal_yaml_stays_yaml_and_only_selected_simulator_changes()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.yaml", "simulators:\n  plcSettings: old.yaml\n  secsSettings: keep.yaml\nagent:\n  maxSteps: 42\n");
            var editor = McpSettingsEditor.Open(repo.Root, null, "plc", true, false, Path.ChangeExtension(user, ".json"));
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            values["plcSettings"] = "new.yaml";
            Assert.True(editor.Save(values));
            Assert.False(File.Exists(Path.ChangeExtension(user, ".json")));
            var yaml = YamlConfig.Read(user);
            Assert.Equal("new.yaml", (string?)yaml["simulators"]!["plcSettings"]);
            Assert.Equal("keep.yaml", (string?)yaml["simulators"]!["secsSettings"]);
            Assert.Equal(42, (int?)yaml["agent"]!["maxSteps"]);
        }

        [Fact]
        public void Personal_override_is_rejected_when_project_owns_value()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.json", "{}");
            repo.Write("nexacoder.json", "{\"simulators\":{\"plcSettings\":\"project.yaml\"}}");
            var editor = McpSettingsEditor.Open(repo.Root, null, "plc", true, false, user);
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            values["plcSettings"] = "different.yaml";
            Assert.Throws<InvalidDataException>(() => editor.Save(values));
            Assert.Equal("{}", File.ReadAllText(user));
            var project = McpSettingsEditor.Open(repo.Root, null, "plc", true, true, user);
            Assert.Single(project.Fields);
            Assert.True(project.Save(new Dictionary<string,string> { ["plcSettings"] = "different.yaml" }));
            Assert.Contains("different.yaml", repo.Read("nexacoder.json"));
        }

        [Fact]
        public void Generic_switch_clears_inherited_url_and_leaves_unrelated_fields()
        {
            using var repo = new TempRepo();
            var app = repo.Write("app/nexacoder.json", "{\"mcpServers\":{\"test\":{\"url\":\"http://localhost:1234/mcp\",\"tools\":[\"one\"]}}}");
            var user = repo.Write("personal/config.json", "{\"agent\":{\"maxSteps\":22}}");
            var editor = McpSettingsEditor.Open(repo.Root, app, "test", false, false, user);
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            values["url"] = "";
            values["command"] = "server.exe";
            values["args"] = "[\"hello world\"]";
            Assert.True(editor.Save(values));
            var loaded = NexaConfig.LoadDraft(repo.Root, app, user, null, null);
            Assert.Null(loaded.McpServers["test"].Url);
            Assert.Equal("server.exe", loaded.McpServers["test"].Command);
            Assert.Equal(new[] { "hello world" }, loaded.McpServers["test"].Args);
            Assert.Equal(new[] { "one" }, loaded.McpServers["test"].Tools);
            Assert.Equal(22, loaded.Agent.MaxSteps);
        }

        [Fact]
        public void Concurrent_edit_and_invalid_timeout_leave_file_untouched()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.json", "{\"mcpServers\":{\"test\":{\"command\":\"server.exe\"}}}");
            var editor = McpSettingsEditor.Open(repo.Root, null, "test", false, false, user);
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            values["timeoutSeconds"] = "0";
            var original = File.ReadAllText(user);
            Assert.Throws<InvalidDataException>(() => editor.Save(values));
            Assert.Equal(original, File.ReadAllText(user));
            values["timeoutSeconds"] = "10";
            File.WriteAllText(user, original + " ");
            Assert.Throws<InvalidDataException>(() => editor.Save(values));
            Assert.Equal(original + " ", File.ReadAllText(user));
        }

        [Fact]
        public void Cannot_redirect_configured_secret_to_another_endpoint()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.json", "{\"mcpServers\":{\"test\":{\"url\":\"http://localhost:1234/mcp\",\"headers\":{\"Authorization\":\"Bearer ${TOKEN}\"}}}}");
            var editor = McpSettingsEditor.Open(repo.Root, null, "test", false, false, user);
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            values["url"] = "http://localhost:4321/mcp";
            var original = File.ReadAllText(user);
            Assert.Throws<InvalidDataException>(() => editor.Save(values));
            Assert.Equal(original, File.ReadAllText(user));
        }

        [Fact]
        public void Existing_config_is_backed_up_and_noop_does_not_write()
        {
            using var repo = new TempRepo();
            var original = "{ // a useful comment\n \"mcpServers\":{\"test\":{\"command\":\"server.exe\"}} }";
            var user = repo.Write("personal/config.json", original);
            var editor = McpSettingsEditor.Open(repo.Root, null, "test", false, false, user);
            var values = editor.Fields.ToDictionary(f => f.Key, f => f.Value);
            Assert.False(editor.Save(values));
            Assert.Null(editor.BackupPath);
            Assert.Equal(original, File.ReadAllText(user));
            values["timeoutSeconds"] = "20";
            Assert.True(editor.Save(values));
            Assert.NotNull(editor.BackupPath);
            Assert.Equal(original, File.ReadAllText(editor.BackupPath!));
        }

        [Fact]
        public void Sidebar_placeholder_has_settings_action_but_no_start()
        {
            NexaCoder.Desktop.ViewModels.McpEntry? opened = null;
            var entry = new NexaCoder.Desktop.ViewModels.McpEntry("svn", "not applicable", "No SVN", e => opened = e);
            Assert.True(entry.EditSettingsCommand.CanExecute(null));
            Assert.False(entry.StartCommand.CanExecute(null));
            entry.EditSettingsCommand.Execute(null);
            Assert.Same(entry, opened);
        }

        [Fact]
        public void Window_save_button_edits_only_file_and_does_not_request_reload()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.json", "{}");
            Exception? error = null;
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    var entry = new NexaCoder.Desktop.ViewModels.McpEntry("plc", "not applicable", "No installation");
                    var window = new NexaCoder.Desktop.ViewModels.McpSettingsWindow(entry, repo.Root,
                        project => McpSettingsEditor.Open(repo.Root, null, "plc", true, project, user));
                    IEnumerable<System.Windows.DependencyObject> Walk(System.Windows.DependencyObject node)
                    {
                        yield return node;
                        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(node).OfType<System.Windows.DependencyObject>())
                            foreach (var item in Walk(child)) yield return item;
                    }
                    var controls = Walk(window).ToArray();
                    var settings = Assert.Single(controls.OfType<System.Windows.Controls.TextBox>().Where(b =>
                        System.Windows.Automation.AutomationProperties.GetName(b) == "Settings YAML"));
                    settings.Text = "fixture.yaml";
                    var save = Assert.Single(controls.OfType<System.Windows.Controls.Button>().Where(b => Equals(b.Content, "Save settings")));
                    save.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Assert.True(window.Saved);
                    Assert.False(window.ReloadRequested);
                    Assert.Contains("fixture.yaml", File.ReadAllText(user));
                    window.Close();
                }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            Assert.Null(error);
        }

    }
}