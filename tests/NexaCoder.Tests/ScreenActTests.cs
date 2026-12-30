using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Screen;
using Xunit;
using Forms = System.Windows.Forms;
using Wpf = System.Windows.Controls;

namespace NexaCoder.Tests
{
    public class ScreenActTests
    {
        static string[] Told(string steps) => ScreenSteps.Parse(JsonValue.Create(steps)).Select(s => s.Do + "|" + (s.Element?.ToString() ?? s.Name) + "|" + s.Text).ToArray();

        [Fact]
        public void Steps_are_read_as_models_write_them()
        {
            Assert.Equal(new[] { "type|4|302", "press|Save|", "choose|9|RCP-B", "check|6|", "uncheck|6|", "open|12|", "wait||2" },
                Told("type 4 = 302\npress \"Save\"\n\nchoose 9 = \"RCP-B\"\ncheck 6\nuncheck [6]\nopen 12\nwait 2"));
            Assert.Equal(new[] { "press|5|", "press|5|", "press|Save as|", "type|4|a = b", "type|Temp 1|301", "press|14|", "type|4|" },
                Told("1. click [5]\n- press the button #5\npress Save as\nset 4 to a = b\nfill \"Temp 1\" with 301\nselect 14\ntype 4 = "));
            Assert.Equal(new[] { "press|5|", "wait||0.5", "wait||5" }, Told("[\"press 5\", \"wait 0.5\", \"wait 600\"]"));
            Assert.Equal(new[] { "press", "type" }, ScreenSteps.Parse(new JsonArray("press 5", "type 4 = 1")).Select(s => s.Do));

            Assert.Contains("Write one step per line", Assert.Throws<ScreenException>(() => Told("do something")).Message);
            Assert.Contains("does not say what to type", Assert.Throws<ScreenException>(() => Told("type 4")).Message);
            Assert.Contains("too many", Assert.Throws<ScreenException>(() => Told(string.Join("\n", Enumerable.Repeat("press 5", 9)))).Message);
            Assert.Contains("steps is empty", Assert.Throws<ScreenException>(() => ScreenSteps.Parse(null)).Message);
        }

        [Theory]
        [InlineData("press", "Start", "", true)]
        [InlineData("press", "", "btnStartProcess", true)]
        [InlineData("press", "레시피 삭제", "", true)]
        [InlineData("press", "예", "", true)]
        [InlineData("press", "Restart later", "", true)]
        [InlineData("press", "Search", "btnSearch", false)]
        [InlineData("press", "Started lots", "", false)]
        [InlineData("press", "예약 목록", "", false)]
        [InlineData("type", "Start", "", false)]
        public void Buttons_that_cannot_be_taken_back_are_known_by_their_words(string what, string name, string id, bool risky) =>
            Assert.Equal(risky, new ScreenStep(what, 5, "", "") { Known = new JsonObject { ["kind"] = "button", ["name"] = name, ["id"] = id } }.Risky);

        [Fact]
        public void Only_what_is_different_is_told()
        {
            JsonArray Nodes(string text) => (JsonArray)JsonNode.Parse(text)!;
            var before = Nodes(ScreenToolsTests.Main);
            Assert.Equal("", ScreenText.Changes(before, Nodes(ScreenToolsTests.Main), 1000));

            var after = Nodes(ScreenToolsTests.Main.Replace("\"value\":\"301\"", "\"value\":\"302\"").Replace("\"name\":\"IDLE\"", "\"name\":\"RUN\"").Replace("{\"kind\":\"checkbox\",\"name\":\"Auto\",\"checked\":\"on\",\"n\":6},", ""));
            Assert.Equal("[4] edit \"Temp 1\" #txtTemp1 = 302\ntext \"RUN\" #lblState\nNo longer there: [6] \"Auto\"", ScreenText.Changes(before, after, 1000));
            Assert.Equal("[4] edit \"Temp 1\" #txtTemp1 = 302\ntext \"RUN\" #lblState", ScreenText.Changes(before, after, 1000, whole: false));
        }

        [Fact]
        public async Task What_could_not_be_read_in_time_is_not_told_to_be_gone()
        {
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            var screen = new ScreenToolsTests.FakeScreen { Nodes = ScreenToolsTests.Main };
            using var tools = new ScreenTools(config, screen);
            var context = repo.Context(autoApprove: true, prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);
            var act = ScreenToolsTests.Tool(tools, "screen_act");
            await ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = "1" });
            const string partly = "Not all of the window could be read after this: it was too slow, or has too much. What else is different is not known, so read it again before the next step.";

            screen.Work = "{\"done\":[\"pressed\"],\"after\":{\"cut\":true}}";
            Assert.Equal("1. press \"Alarm\": pressed\n" + partly, (await act.Run(context, new { window = "1", steps = "press 2" })).Output);

            // The numbers of the reading before still hold, also after a part of the window was read.
            screen.Work = "{\"done\":[\"pressed\"],\"after\":{\"nodes\":[{\"kind\":\"text\",\"name\":\"RUN\"}],\"cut\":true}}";
            var part = (await act.Run(context, new { window = "1", steps = "press 2" })).Output;
            Assert.StartsWith("1. press \"Alarm\": pressed\nDifferent in the window now:\n", part);
            Assert.Contains("\ntext \"RUN\"\n", part);
            Assert.DoesNotContain("No longer there", part);
            Assert.EndsWith("\n" + partly, part);

            screen.Work = "{\"done\":[\"filled in\"],\"after\":{\"nodes\":" + ScreenToolsTests.Main.Replace("\"value\":\"301\"", "\"value\":\"302\"") + "}}";
            var whole = (await act.Run(context, new { window = "1", steps = "type 4 = 302" })).Output;
            Assert.Contains("\n[4] edit \"Temp 1\" #txtTemp1 = 302", whole);
            Assert.DoesNotContain(partly, whole);
        }

        [Fact]
        public async Task Steps_without_an_answer_may_have_been_done()
        {
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            var screen = new ScreenToolsTests.FakeScreen { Nodes = ScreenToolsTests.Main, Fails = new ScreenException("The window did not answer within 35 seconds: its program is busy or hangs.") { Unanswered = true } };
            using var tools = new ScreenTools(config, screen);
            var context = repo.Context(autoApprove: true, prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);
            var act = ScreenToolsTests.Tool(tools, "screen_act");
            await ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = "1" });

            var late = await act.Run(context, new { window = "1", steps = "press 2" });

            Assert.True(late.IsError);
            Assert.Contains("may have been done all the same: read the window before you do any of them again", late.Output);
            Assert.Contains("Read the window first", (await act.Run(context, new { window = "1", steps = "press 2" })).Output);

            screen.Fails = new ScreenException("The window is not there any more.");
            await ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = "1" });
            Assert.DoesNotContain("may have been done", (await act.Run(context, new { window = "1", steps = "press 2" })).Output);
        }

        [Fact]
        public async Task A_program_that_is_busy_after_a_press_is_told_as_that()
        {
            var title = "nexacoder test " + Guid.NewGuid().ToString("N").Substring(0, 8);
            using var over = new ManualResetEventSlim();
            using var window = ScreenToolsTests.TestWindow.Wpf(title, () =>
            {
                var panel = new Wpf.StackPanel();
                var state = new Wpf.TextBlock { Text = "IDLE" };
                var start = new Wpf.Button { Name = "Load", Content = "Load" };
                start.Click += (_, _) =>
                {
                    over.Wait(TimeSpan.FromSeconds(60));
                    state.Text = "LOADED";
                };
                panel.Children.Add(state);
                panel.Children.Add(start);
                return panel;
            });
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            using var tools = new ScreenTools(config);
            var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);
            var read = ScreenToolsTests.Tool(tools, "screen_read");
            var number = Regex.Match((await read.Run(context, new { window = title })).Output, @"\[(\d+)\][^\n]*#Load\b").Groups[1].Value;

            config.Computer.TimeoutSeconds = 3;
            var result = await ScreenToolsTests.Tool(tools, "screen_act").Run(context, new { window = title, steps = "press " + number });
            over.Set();

            Assert.StartsWith("1. press \"Load\" #Load: pressed\nNot all of the window could be read after this", result.Output);
            Assert.DoesNotContain("No longer there", result.Output);
            config.Computer.TimeoutSeconds = 60;
            var now = "";
            for (int i = 0; i < 40 && !now.Contains("LOADED"); i++) // for a moment Windows still calls it hung
            {
                await Task.Delay(100);
                now = (await read.Run(context, new { window = title })).Output;
            }

            Assert.Contains("LOADED", now);
        }

        [Fact]
        public async Task The_user_sees_each_step_and_the_model_what_changed()
        {
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            var screen = new ScreenToolsTests.FakeScreen { EqpPath = repo.Path_("bin/EqpControl.exe"), Nodes = ScreenToolsTests.Main };
            using var tools = new ScreenTools(config, screen);
            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var context = repo.Context(prompt: prompt, config: config);
            var act = ScreenToolsTests.Tool(tools, "screen_act");

            var early = await act.Run(context, new { window = "1", steps = "type 4 = 302" });
            Assert.Contains("Read the window first", early.Output);
            await ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = "1" });
            prompt.Requests.Clear();

            screen.Work = "{\"done\":[\"filled in\"],\"problem\":\"It is disabled at the moment.\",\"after\":{\"nodes\":" + ScreenToolsTests.Main.Replace("\"value\":\"301\"", "\"value\":\"302\"") + "}}";
            var result = await act.Run(context, new { window = "1", steps = "type 4 = 302\npress 2\npress \"Later\"" });

            Assert.False(result.IsError, result.Output);
            Assert.Equal("1. type \"302\" into \"Temp 1\" #txtTemp1: filled in\n2. press \"Alarm\": NOT done. It is disabled at the moment.\nThe other step was not done either.\n" +
                         "Different in the window now:\n[4] edit \"Temp 1\" #txtTemp1 = 302", result.Output);
            Assert.Contains("work {\"window\":11,\"steps\":[{\"do\":\"type\",\"element\":4,\"name\":\"Temp 1\",\"text\":\"302\"},{\"do\":\"press\",\"element\":2,\"name\":\"Alarm\"},{\"do\":\"press\",\"name\":\"Later\"}]}", screen.Asked);
            var asked = prompt.Requests.Single();
            Assert.Equal(("screen_act", "EqpControl.exe", "Do 3 steps in \"Equipment\" of EqpControl.exe"), (asked.Action, asked.Resource, asked.Title));
            Assert.StartsWith("1. type \"302\" into \"Temp 1\" #txtTemp1\n2. press \"Alarm\"\n3. press \"Later\"\n", asked.Preview);
            Assert.Equal("working in this program", Approval.Subject(asked));

            // "Always" holds for the user's own program, but not for a button such as Start.
            await act.Run(context, new { window = "1", steps = "press 2" });
            Assert.Single(prompt.Requests);
            await act.Run(context, new { window = "1", steps = "press 5" });
            Assert.Equal(2, prompt.Requests.Count);
            Assert.Equal("In \"Equipment\" of EqpControl.exe: press \"Start\" #btnStart", prompt.Requests[1].Title);
            Assert.Equal(RememberApproval.Never, prompt.Requests[1].Remember);

            Assert.Contains("password field", (await act.Run(context, new { window = "1", steps = "type 7 = 1234" })).Output);
            Assert.Contains("no number 99", (await act.Run(context, new { window = "1", steps = "press 99" })).Output);
        }

        [Fact]
        public async Task Another_program_is_asked_about_every_time_and_shells_are_left_alone()
        {
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            var screen = new ScreenToolsTests.FakeScreen { Nodes = ScreenToolsTests.Main, Work = "{\"done\":[\"pressed\"],\"closed\":true}" };
            using var tools = new ScreenTools(config, screen);
            var prompt = new FixedApproval(ApprovalAnswer.Always);
            var context = repo.Context(autoApprove: true, prompt: prompt, config: config, rules: new[] { new PermissionRule("screen_act", "*", PermissionEffect.Allow) });
            await ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = "1" });
            prompt.Requests.Clear();
            var act = ScreenToolsTests.Tool(tools, "screen_act");

            var result = await act.Run(context, new { window = "1", steps = "press \"Alarm\"" });
            await act.Run(context, new { window = "1", steps = "press \"Alarm\"" });

            Assert.Contains("The window is closed now.", result.Output);
            Assert.Equal(2, prompt.Requests.Count);

            screen.Program = "powershell.exe";
            var shell = await act.Run(context, new { window = "1", steps = "press \"Alarm\"" });
            Assert.True(shell.IsError);
            Assert.Contains("Commands go through run_command", shell.Output);
            Assert.Equal(2, prompt.Requests.Count);
        }

        [Fact]
        public async Task Works_in_a_real_Windows_Forms_window()
        {
            var title = "nexacoder test " + Guid.NewGuid().ToString("N").Substring(0, 8);
            var heard = new List<string>();
            using var window = ScreenToolsTests.TestWindow.Forms(title, form =>
            {
                var state = new Forms.Label { Name = "lblState", Text = "IDLE", Left = 200, Top = 5 };
                var temp = new Forms.TextBox { Name = "txtTemp", AccessibleName = "Temp", Text = "301", Top = 5 };
                temp.Validated += (_, _) => heard.Add("temp " + temp.Text);
                var save = new Forms.Button { Name = "btnApply", Text = "&Apply", Top = 35 };
                save.Click += (_, _) => state.Text = "APPLIED " + temp.Text;
                var recipe = new Forms.ComboBox { Name = "cboRecipe", DropDownStyle = Forms.ComboBoxStyle.DropDownList, Top = 65 };
                recipe.Items.AddRange(new object[] { "RCP-A", "RCP-B" });
                recipe.SelectedIndexChanged += (_, _) => heard.Add("recipe " + recipe.Text);
                var auto = new Forms.CheckBox { Name = "chkAuto", Text = "Auto", Top = 95 };
                auto.CheckedChanged += (_, _) => heard.Add("auto " + auto.Checked);
                var ask = new Forms.Button { Name = "btnAsk", Text = "Ask", Top = 125 };
                ask.Click += (_, _) =>
                {
                    using var dialog = new Forms.Form { Text = "Question", StartPosition = Forms.FormStartPosition.Manual, Location = new System.Drawing.Point(-4000, 50), Size = new System.Drawing.Size(200, 120), ShowInTaskbar = false };
                    dialog.Controls.Add(new Forms.Button { Text = "Later", DialogResult = Forms.DialogResult.No, Top = 10 });
                    heard.Add("answer " + dialog.ShowDialog(form));
                };
                form.Controls.AddRange(new Forms.Control[] { state, temp, save, recipe, auto, ask });
            });
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            using var tools = new ScreenTools(config);
            var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);
            var read = await ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = title });
            int Number(string id) => int.Parse(Regex.Match(read.Output, @"\[(\d+)\][^\n]*#" + id + @"\b").Groups[1].Value);
            var act = ScreenToolsTests.Tool(tools, "screen_act");

            var result = await act.Run(context, new { window = title, steps = $"type {Number("txtTemp")} = 302\npress {Number("btnApply")}\nchoose {Number("cboRecipe")} = rcp-b\ncheck {Number("chkAuto")}" });

            Assert.False(result.IsError, result.Output);
            Assert.DoesNotContain("NOT done", result.Output);
            Assert.Contains("APPLIED 302", result.Output);
            Assert.Contains("#cboRecipe = RCP-B", result.Output);
            Assert.Equal(new[] { "temp 302", "recipe RCP-B", "auto True" }, heard);

            // A button that opens a dialog does not hold up the rest.
            var asked = await act.Run(context, new { window = title, steps = $"press {Number("btnAsk")}\npress \"Later\"" });
            Assert.DoesNotContain("NOT done", asked.Output);
            Assert.Equal("answer No", heard.Last());

            var wrong = await act.Run(context, new { window = title, steps = $"choose {Number("cboRecipe")} = RCP-X" });
            Assert.True(wrong.IsError);
            Assert.Contains("only: \"RCP-A\", \"RCP-B\"", wrong.Output);
        }

        /// <summary>UI Automation only draws a tab as the open one, and calls a field after the label that was made last.</summary>
        [Fact]
        public async Task Changes_the_page_of_a_Windows_Forms_tab_and_calls_fields_after_the_label_beside_them()
        {
            var title = "nexacoder test " + Guid.NewGuid().ToString("N").Substring(0, 8);
            var heard = new List<string>();
            using var window = ScreenToolsTests.TestWindow.Forms(title, form =>
            {
                Forms.TabPage Page(string text, params Forms.Control[] controls)
                {
                    var page = new Forms.TabPage(text);
                    page.Controls.AddRange(controls);
                    return page;
                }

                Forms.Label Label(string text, int left, int top, int width = 60) => new() { Text = text, Left = left, Top = top, Width = width, Height = 16 };
                var tabs = new Forms.TabControl { Width = 380, Height = 190 };
                var recipe = new Forms.ComboBox { Name = "cboRecipe", DropDownStyle = Forms.ComboBoxStyle.DropDownList, Left = 85, Top = 62, Width = 80 };
                recipe.Items.AddRange(new object[] { "RCP-A", "RCP-B" });
                recipe.SelectedIndex = 0;
                tabs.TabPages.Add(Page("Main", Label("Temp 1", 10, 8), Label("Temp 2", 10, 38), Label("°C", 170, 8, 25), Label("Remark", 10, 92), Label("Recipe", 10, 66),
                    new Forms.TextBox { Name = "txtA", Text = "301", Left = 85, Top = 5, Width = 80 }, new Forms.TextBox { Name = "txtB", Text = "298", Left = 85, Top = 35, Width = 80 }, recipe,
                    new Forms.TextBox { Name = "txtNoLabel", Text = "7", Left = 230, Top = 5, Width = 50 }, new Forms.TextBox { Name = "txtNote", Text = "ok", Left = 10, Top = 110, Width = 150 }));
                var alarms = new Forms.ListBox { Name = "lstAlarms", Dock = Forms.DockStyle.Fill };
                alarms.Items.Add("Door open");
                tabs.TabPages.Add(Page("Alarm", alarms));
                tabs.TabPages.Add(Page("Locked"));
                tabs.Selecting += (_, e) => e.Cancel = e.TabPage.Text == "Locked";
                tabs.SelectedIndexChanged += (_, _) => heard.Add(tabs.SelectedTab.Text);
                var flat = new Forms.TabControl { Top = 195, Width = 380, Height = 70, Appearance = Forms.TabAppearance.Buttons };
                flat.TabPages.Add(Page("Left", Label("first", 5, 5)));
                flat.TabPages.Add(Page("Right", Label("second", 5, 5)));
                form.Controls.AddRange(new Forms.Control[] { tabs, flat });
            });
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            using var tools = new ScreenTools(config);
            var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);
            Task<ToolResult> ReadAsync() => ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = title });
            Task<ToolResult> ActAsync(string steps) => ScreenToolsTests.Tool(tools, "screen_act").Run(context, new { window = title, steps });

            var read = (await ReadAsync()).Output;
            Assert.Contains("edit \"Temp 1\" #txtA = 301", read);
            Assert.Contains("edit \"Temp 2\" #txtB = 298", read);
            Assert.Contains("combobox \"Recipe\" #cboRecipe = RCP-A", read);
            Assert.Contains("edit \"Remark\" #txtNote = ok", read); // the label above it
            Assert.Contains("edit #txtNoLabel = 7", read); // the text before it is the unit of another field
            Assert.Equal(read, (await ReadAsync()).Output); // with the same numbers

            var typed = (await ActAsync("type \"Temp 2\" = 305\nchoose \"Recipe\" = RCP-B")).Output;
            Assert.Contains("edit \"Temp 2\" #txtB = 305", typed);
            Assert.Contains("= RCP-B", typed);
            Assert.DoesNotContain("#txtA", typed);

            var alarm = (await ActAsync("open " + Regex.Match(read, @"\[(\d+)\] ""Alarm""").Groups[1].Value)).Output;
            Assert.Contains("\"Alarm\" (open)", alarm);
            Assert.Contains("] Door open", alarm);
            Assert.Matches(@"list #lstAlarms: 1 row", alarm); // not "Recipe", a label of the other page
            Assert.Contains("second", (await ActAsync("press \"Right\"")).Output); // tabs that look like buttons

            var locked = await ActAsync("press \"Locked\"");
            Assert.True(locked.IsError);
            Assert.Contains("did not change to this tab", locked.Output);
            Assert.Contains("edit \"Temp 1\" #txtA = 301", (await ActAsync("press \"Main\"")).Output);
            Assert.Equal(new[] { "Alarm", "Main" }, heard);
        }

        /// <summary>Nothing is typed here: WPF would bring the window to the front for it, and take the keyboard from who works on this PC.</summary>
        [Fact]
        public async Task Works_in_a_real_WPF_window()
        {
            var title = "nexacoder test " + Guid.NewGuid().ToString("N").Substring(0, 8);
            var heard = new List<string>();
            using var window = ScreenToolsTests.TestWindow.Wpf(title, () =>
            {
                var panel = new Wpf.StackPanel();
                var state = new Wpf.TextBlock { Name = "State", Text = "IDLE" };
                var apply = new Wpf.Button { Name = "Apply", Content = "Apply" };
                apply.Click += (_, _) => state.Text = "APPLIED";
                var recipe = new Wpf.ComboBox { Name = "Recipe", ItemsSource = new[] { "RCP-A", "RCP-B" }, SelectedIndex = 0 };
                recipe.SelectionChanged += (_, _) => heard.Add("recipe " + recipe.SelectedItem);
                var auto = new Wpf.CheckBox { Name = "Auto", Content = "Auto", IsChecked = true };
                auto.Unchecked += (_, _) => heard.Add("auto off");
                var lots = new Wpf.ListBox { Name = "Lots", Height = 80, ItemsSource = Enumerable.Range(0, 30).Select(i => "LOT" + i).ToList() };
                lots.SelectionChanged += (_, _) => heard.Add("lot " + lots.SelectedItem);
                foreach (var control in new System.Windows.UIElement[] { state, apply, recipe, auto, lots }) panel.Children.Add(control);
                return panel;
            });
            using var repo = new TempRepo();
            var config = ScreenToolsTests.On();
            using var tools = new ScreenTools(config);
            var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);
            var read = await ScreenToolsTests.Tool(tools, "screen_read").Run(context, new { window = title });
            int Number(string id) => int.Parse(Regex.Match(read.Output, @"\[(\d+)\][^\n]*#" + id + @"\b").Groups[1].Value);

            var result = await ScreenToolsTests.Tool(tools, "screen_act").Run(context,
                new { window = title, steps = $"press \"Apply\"\nchoose {Number("Recipe")} = RCP-B\nuncheck {Number("Auto")}\nchoose {Number("Lots")} = LOT25" });

            Assert.False(result.IsError, result.Output);
            Assert.DoesNotContain("NOT done", result.Output);
            Assert.Contains("APPLIED", result.Output);
            Assert.Equal(new[] { "recipe RCP-B", "auto off", "lot LOT25" }, heard);
        }
    }
}
