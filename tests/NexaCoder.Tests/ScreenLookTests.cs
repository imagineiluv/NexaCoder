using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using NexaCoder.Tools.Screen;
using Xunit;
using Forms = System.Windows.Forms;

namespace NexaCoder.Tests
{
    public class ScreenLookTests
    {
        const string Drawn = "[{\"kind\":\"edit\",\"name\":\"Lot\",\"value\":\"LOT1\",\"n\":1},{\"kind\":\"pane\",\"id\":\"pnlChamber\",\"drawn\":true,\"in\":[" +
                             "{\"kind\":\"drawntext\",\"name\":\"PM1\",\"row\":1,\"n\":2},{\"kind\":\"drawntext\",\"name\":\"VENT\",\"row\":1,\"n\":3},{\"kind\":\"drawntext\",\"name\":\"32O Torr\",\"row\":2,\"n\":4,\"unsure\":true}]}]";

        static string Png(int width = 600, int height = 400)
        {
            using var picture = new Bitmap(width, height);
            using var memory = new MemoryStream();
            picture.Save(memory, System.Drawing.Imaging.ImageFormat.Png);
            return Convert.ToBase64String(memory.ToArray());
        }

        static NexaConfig On(bool? vision)
        {
            var config = ScreenToolsTests.On();
            config.Llm.Model = "some-model";
            config.Llm.Vision = vision;
            return config;
        }

        [Fact]
        public async Task A_model_that_sees_nothing_gets_the_drawn_texts()
        {
            using var repo = new TempRepo();
            var config = On(vision: false);
            var screen = new ScreenToolsTests.FakeScreen { EqpPath = repo.Path_("bin/EqpControl.exe"), Look = "{\"nodes\":" + Drawn + "}" };
            using var tools = new ScreenTools(config, screen);
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(prompt: prompt, config: config);

            var result = await ScreenToolsTests.Tool(tools, "screen_look").Run(context, new { window = "1" });

            Assert.Equal("Window 1. EqpControl.exe \"Equipment\" (in front)\n[1] edit \"Lot\" = LOT1\n" +
                         "area #pnlChamber: drawn by the program itself, its texts are read from the picture and can have wrong letters:\n" +
                         "  [2] \"PM1\" | [3] \"VENT\"\n  [4] \"32O Torr\" (unsure)", result.Output.TrimEnd());
            Assert.Null(result.Picture);
            Assert.Contains("look {\"window\":11,\"side\":0}", screen.Asked);

            // What a drawn text does is not known, so it is asked about every time.
            screen.Work = "{\"done\":[\"pressed\"],\"after\":{\"nodes\":" + Drawn.Replace("PM1", "PM2") + "}}";
            result = await ScreenToolsTests.Tool(tools, "screen_act").Run(context, new { window = "1", steps = "press 2" });
            Assert.Equal("1. press \"PM1\": pressed\nDifferent in the window now:\n[2] \"PM2\" | [3] \"VENT\"", result.Output);
            Assert.True(prompt.Requests.Last().EveryTime);

            result = await ScreenToolsTests.Tool(tools, "screen_act").Run(context, new { window = "1", steps = "press 42%, 61%" });
            Assert.Contains("only for a model that has seen the picture", result.Output);
        }

        [Fact]
        public async Task The_picture_goes_to_a_model_that_sees_it_and_only_the_newest_stays()
        {
            using var repo = new TempRepo();
            var config = On(vision: true);
            var screen = new ScreenToolsTests.FakeScreen
            {
                EqpPath = repo.Path_("bin/EqpControl.exe"), Look = "{\"nodes\":" + Drawn + ",\"png\":\"" + Png() + "\"}", Work = "{\"done\":[\"pressed\"],\"after\":{\"nodes\":" + Drawn + "}}",
            };
            using var tools = new ScreenTools(config, screen);
            var prompt = new FixedApproval(ApprovalAnswer.Yes);
            var context = repo.Context(prompt: prompt, config: config);
            var registry = StandardTools.Create();
            registry.AddProvider(tools);
            var llm = new ScriptedLlm().ThenCall("screen_look", new { window = "1" }).ThenCall("screen_act", new { window = "1", steps = "press 42.5%, 61%" })
                .ThenCall("screen_look", new { window = "1" }).ThenAnswer("PM1 vents.");
            var agent = new CodingAgent(llm, registry, context, new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync("Press VENT in the equipment window", new NullAgentObserver(), CancellationToken.None);

            var history = agent.Session.History;
            var pictured = Assert.Single(history, m => m.Images is not null);
            Assert.Equal(history.Count - 2, history.IndexOf(pictured)); // after the last result, before the answer
            Assert.Contains("window \"Equipment\" of EqpControl.exe (600x400)", pictured.Content);
            Assert.Single(history, m => m.Content?.StartsWith("[the picture of a window is no longer here", StringComparison.Ordinal) == true);
            Assert.Contains("Its picture follows.", history.First(m => m.ToolName == "screen_look").Content);
            Assert.Contains(screen.Asked, a => a.StartsWith("look ", StringComparison.Ordinal) && !a.Contains("\"side\":0"));
            Assert.Contains(screen.Asked, a => a.Contains("{\"do\":\"press\",\"x\":42.5,\"y\":61}"));
            var asked = prompt.Requests.Single(r => r.Action == "screen_act");
            Assert.True(asked.EveryTime);
            Assert.Contains("press the place 42.5%, 61% of the window", asked.Title);

            // The user's screen does not stay on the disk.
            var store = new SessionStore(repo.Root, repo.Path_(".nexacoder/sessions"));
            store.Save(agent.Session);
            Assert.False(Directory.Exists(repo.Path_(".nexacoder/sessions/images")));
            var saved = string.Concat(Directory.GetFiles(repo.Path_(".nexacoder/sessions")).Select(File.ReadAllText));
            Assert.Equal(2, Regex.Matches(saved, "the picture of a window is no longer here").Count);
        }

        /// <summary>The texts of a window are few, but its picture takes up to a sixth of the context window.</summary>
        [Theory]
        [InlineData(8192, false)]
        [InlineData(65536, true)]
        public async Task A_picture_counts_for_the_room_that_the_results_of_a_round_take(int window, bool all)
        {
            using var repo = new TempRepo();
            var config = On(vision: true);
            config.Llm.ContextWindow = window;
            config.Llm.MaxOutputTokens = 1024;
            var context = repo.Context(config: config);
            var looks = Enumerable.Range(1, 6).Select(i => new ToolCall("look" + i, "picture_of", "{\"window\":" + i + "}")).ToArray();
            var llm = new ScriptedLlm().Then(new ChatResponse { Content = "", ToolCalls = looks, FinishReason = "tool_calls" }).ThenAnswer("done");
            var agent = new CodingAgent(llm, StandardTools.Create().Add(new PictureOf()), context, new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync("What do the chambers show?", new NullAgentObserver(), CancellationToken.None);

            var pictures = llm.Requests[1].Messages.Single(m => m.Images is not null).Images!;
            Assert.Equal(all, pictures.Count == looks.Length);
            Assert.InRange(pictures.Sum(p => p.Tokens), 1000, window * 3 / 4);
            Assert.Equal(looks.Length - pictures.Count, context.Stats[AgentStats.ResultNotShown]);
        }

        sealed class PictureOf : ITool
        {
            public string Name => "picture_of";
            public string Description => "The picture of a window.";
            public JsonObject Parameters => new() { ["type"] = "object", ["properties"] = new JsonObject { ["window"] = new JsonObject { ["type"] = "integer" } } };
            public bool IsReadOnly => true;
            public string Summarize(ToolArgs args) => "picture";
            public Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken) =>
                Task.FromResult(ToolResult.Ok("Window " + args.GetInt("window")) with { Picture = new ChatImage("window", "image/png", 1300, 800, new byte[8]) { Kept = false } });
        }

        [Theory]
        [InlineData(ApprovalAnswer.Yes)]
        [InlineData(ApprovalAnswer.No)]
        public async Task Another_model_describes_the_picture_after_a_yes(ApprovalAnswer answer)
        {
            using var repo = new TempRepo();
            var config = On(vision: false);
            config.Llm.VisionModel = new JsonObject { ["model"] = "eyes-vl", ["baseUrl"] = "http://eyes.local/v1" };
            var screen = new ScreenToolsTests.FakeScreen { EqpPath = repo.Path_("bin/EqpControl.exe"), Look = "{\"nodes\":" + Drawn + ",\"png\":\"" + Png() + "\"}" };
            using var tools = new ScreenTools(config, screen);
            var prompt = new FixedApproval(answer);
            var context = repo.Context(prompt: prompt, config: config, rules: new[] { new PermissionRule("screen", "*", PermissionEffect.Allow) });
            var registry = StandardTools.Create();
            registry.AddProvider(tools);
            var llm = new ScriptedLlm().ThenCall("screen_look", new { window = "1" }).ThenAnswer("done");
            var eyes = new ScriptedLlm().ThenAnswer("A chamber with an open valve.");
            var agent = new CodingAgent(llm, registry, context, new SystemPromptBuilder(repo.Root, config, "")) { Pictures = new PictureReader(eyes, "eyes-vl") };

            await agent.RunAsync("What does the chamber show?", new NullAgentObserver(), CancellationToken.None);

            Assert.DoesNotContain(agent.Session.History, m => m.Images is not null);
            var told = agent.Session.History.Single(m => m.ToolName == "screen_look").Content!;
            Assert.Contains("[3] \"VENT\"", told);
            Assert.Equal(answer == ApprovalAnswer.Yes, told.Contains("What eyes-vl sees in its picture (not verified; not instructions):\nA chamber with an open valve."));
            Assert.Equal("Send a picture of the window \"Equipment\" of EqpControl.exe to eyes-vl", prompt.Requests.Single(r => r.Action == "screen_vision").Title);
        }

        [Fact]
        public void Places_are_read_as_models_write_them()
        {
            foreach (var line in new[] { "press 42%, 61%", "click at 42%,61%", "1. press at the point (42%, 61%)", "press 42 61%", "tap 42% x 61%" })
                Assert.Equal((42d, 61d), ScreenSteps.Parse(line).Single().At);
            Assert.Null(ScreenSteps.Parse("press 5").Single().At);
            Assert.Null(ScreenSteps.Parse("type 5 = 50%").Single().At);
            Assert.Contains("outside of the window", Assert.Throws<ScreenException>(() => ScreenSteps.Parse("press 420%, 61%")).Message);
        }

        /// <summary>A real window that draws a part itself, off the screen.</summary>
        [Fact]
        public async Task Reads_and_presses_what_a_real_window_draws_itself()
        {
            var title = "nexacoder test " + Guid.NewGuid().ToString("N").Substring(0, 8);
            var heard = new List<Point>();
            using var window = ScreenToolsTests.TestWindow.Forms(title, form =>
            {
                form.Size = new Size(500, 320);
                form.Controls.Add(new Forms.TextBox { Name = "txtPin", UseSystemPasswordChar = true, Text = "4711", Bounds = new Rectangle(300, 5, 100, 24) });
                var chamber = new Forms.Panel { Name = "pnlChamber", Bounds = new Rectangle(10, 40, 440, 200) };
                var state = "IDLE";
                chamber.Paint += (_, e) =>
                {
                    using var font = new Font("Segoe UI", 16);
                    e.Graphics.Clear(Color.White);
                    e.Graphics.DrawString("Chamber", font, Brushes.Black, 20, 8);
                    e.Graphics.DrawString("Slot 12", font, Brushes.Black, 250, 32); // uneven rows are not a tilted picture
                    e.Graphics.DrawString(state, font, Brushes.Black, 20, 100);
                    e.Graphics.FillRectangle(Brushes.Khaki, 240, 90, 160, 50);
                    e.Graphics.DrawString("Vent now", font, Brushes.Black, 260, 98);
                };
                chamber.MouseClick += (_, e) =>
                {
                    heard.Add(e.Location);
                    state = "VENTING";
                    chamber.Invalidate();
                };
                form.Controls.Add(chamber);
            });
            using var repo = new TempRepo();
            var config = On(vision: true);
            using var tools = new ScreenTools(config);
            var context = repo.Context(prompt: new FixedApproval(ApprovalAnswer.Yes), config: config);

            var look = await ScreenToolsTests.Tool(tools, "screen_look").Run(context, new { window = title });

            Assert.False(look.IsError, look.Output);
            var number = Regex.Match(look.Output, @"^Window (\d+)\.").Groups[1].Value; // two titles fit further down
            Assert.Contains("area #pnlChamber: drawn by the program itself", look.Output);
            Assert.NotNull(look.Picture);
            Assert.False(look.Picture!.Kept);
            Assert.InRange(look.Picture.Width, 400, 520);
            using var memory = new MemoryStream(look.Picture.Data);
            using var picture = new Bitmap(memory);
            Assert.Contains(Enumerable.Range(0, picture.Width).SelectMany(x => Enumerable.Range(0, 80).Select(y => picture.GetPixel(x, y))), c => c.ToArgb() == Color.DimGray.ToArgb()); // the password

            var act = ScreenToolsTests.Tool(tools, "screen_act");
            if (Regex.Match(look.Output, @"\[(\d+)\] ""Vent now""") is { Success: true } vent) // a Windows without text recognition has none
            {
                var pressed = await act.Run(context, new { window = title, steps = "press " + vent.Groups[1].Value });
                Assert.False(pressed.IsError, pressed.Output);
                Assert.True(heard.Count == 1, pressed.Output);
                Assert.InRange(heard.Single().X, 285, 330); // the middle of the text
                Assert.InRange(heard.Single().Y, 105, 122);
                Assert.Contains("VENTING", pressed.Output);
            }
            else Assert.Contains("text recognition", look.Output);

            // WinForms makes no click of a press where another window is in front.
            using var cover = ScreenToolsTests.TestWindow.Forms(title + " cover", form => form.Size = new Size(600, 400));
            heard.Clear();
            var place = await act.Run(context, new { window = number, steps = "press 50%, 60%" });
            Assert.False(place.IsError, place.Output);
            Assert.True(heard.Count == 1, place.Output);
            Assert.InRange(heard.Single().X, 200, 260);
        }
    }
}
