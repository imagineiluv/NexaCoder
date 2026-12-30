using System;
using System.IO;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using NexaCoder.Core.Config;
using NexaCoder.Desktop.ViewModels;
using Xunit;

namespace NexaCoder.Tests
{
    public class GeneralSettingsWindowTests
    {
        [Fact]
        public void Native_window_exposes_all_seven_tabs_without_starting_connection()
        {
            using var repo = new TempRepo();
            var user = repo.Write("personal/config.json", "{}");
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    var w = new GeneralSettingsWindow(
                        () => GeneralSettingsEditor.Open(repo.Root, null, user),
                        () => ModelPresetRegistry.Open(Path.Combine(Path.GetDirectoryName(user)!, "models.json")),
                        Array.Empty<McpEntry>(), false, () => 1.0, () => true, () => "auto", (_, _, _) => { }, _ => { });
                    var tabs = w.Tabs.Items.Cast<TabItem>().Select(t => t.Header.ToString()).ToArray();
                    Assert.Equal(new[] { "Models", "Model roles", "Agent & reasoning", "Build & limits", "MCP & integrations", "Permissions & network", "UI & files" }, tabs);
                                        Assert.Equal("{}", File.ReadAllText(user));
                    var modelPage=(DependencyObject)((TabItem)w.Tabs.Items[0]).Content;
                    var controls=Descendants(modelPage).ToList();
                    var name=controls.OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)=="Display name");
                    var model=controls.OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)=="Exact server model ID");
                    name.Text="Offline model";model.Text="local-oss";
                    var save=controls.OfType<Button>().Single(b=>Equals(b.Content,"Save model preset"));
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("local-oss",ModelPresetRegistry.Open(Path.Combine(Path.GetDirectoryName(user)!,"models.json")).Entries.Single().Model);
                    Assert.Equal("{}", File.ReadAllText(user));
                    w.Close();
                }
                catch (Exception e) { failure = e; }
            });
            thread.SetApartmentState(ApartmentState.STA); thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
            if (failure != null) throw failure;
        }
        static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            yield return root;
            foreach(var item in LogicalTreeHelper.GetChildren(root))
                if(item is DependencyObject child)
                    foreach(var descendant in Descendants(child))yield return descendant;
        }
    }
}
