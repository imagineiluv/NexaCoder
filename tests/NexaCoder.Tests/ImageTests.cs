using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Pictures attached to a request: read, scaled, sent to a model that sees them, saved with the session.</summary>
    public class ImageTests
    {
        sealed class Recorder : NullAgentObserver
        {
            public List<AttachedFile> Files { get; } = new();
            public override void OnAttachments(IReadOnlyList<AttachedFile> files) => Files.AddRange(files);
        }

        static string Picture(TempRepo repo, string name, int width, int height, ImageFormat? format = null, bool noise = false)
        {
            var path = repo.Path_(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            if (noise)
            {
                var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
                var bytes = new byte[data.Stride * height];
                new Random(1).NextBytes(bytes);
                System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
                bitmap.UnlockBits(data);
            }

            bitmap.Save(path, format ?? ImageFormat.Png);
            return path;
        }

        static (CodingAgent Agent, ToolContext Context) CreateAgent(TempRepo repo, ILlmClient llm, NexaConfig config)
        {
            var context = repo.Context(config: config);
            return (new CodingAgent(llm, StandardTools.Create(), context, new SystemPromptBuilder(repo.Root, config, "")), context);
        }

        static NexaConfig Vision(bool on = true) => new() { Llm = new LlmOptions { Vision = on } };

        [Fact]
        public void A_picture_is_sent_as_it_is_or_made_to_fit()
        {
            using var repo = new TempRepo();
            var small = Picture(repo, "small.png", 300, 200);
            var image = ImageFile.Read(small, "small.png", 1600, out var size);
            Assert.Equal("300x200", size);
            Assert.Equal(File.ReadAllBytes(small), image.Data);
            Assert.Equal(11 * 8 + 4, image.Tokens);

            image = ImageFile.Read(Picture(repo, "large.png", 3840, 2160), "large.png", 1600, out size);
            Assert.Equal("1600x900, scaled down from 3840x2160", size);
            Assert.Equal((1600, 900, "image/png"), (image.Width, image.Height, image.MediaType));

            // Other formats become PNG, and a PNG that is still large (a photo) JPEG.
            Assert.Equal("image/png", ImageFile.Read(Picture(repo, "old.bmp", 100, 100, ImageFormat.Bmp), "old.bmp", 1600, out _).MediaType);
            Assert.Equal("image/jpeg", ImageFile.Read(Picture(repo, "photo.jpg", 100, 100, ImageFormat.Jpeg), "photo.jpg", 1600, out _).MediaType);
            var noise = Picture(repo, "noise.png", 1000, 1000, noise: true);
            Assert.True(new FileInfo(noise).Length > 2_000_000);
            Assert.Equal("image/jpeg", ImageFile.Read(noise, "noise.png", 1600, out _).MediaType);

            // A tiny one gets white around it: models refuse pictures smaller than a tile.
            image = ImageFile.Read(Picture(repo, "icon.png", 16, 16), "icon.png", 1600, out size);
            Assert.Equal(("16x16", 64, 64), (size, image.Width, image.Height));

            var damaged = repo.Path_("damaged.png");
            File.WriteAllBytes(damaged, File.ReadAllBytes(small).Take(60).ToArray());
            Assert.Contains("cannot be read as a picture", Assert.Throws<InvalidDataException>(() => ImageFile.Read(damaged, "damaged.png", 1600, out _)).Message);
            Assert.Throws<InvalidDataException>(() => ImageFile.Read(repo.Write("text.png", "not a picture"), "text.png", 1600, out _));
        }

        [Fact]
        public void A_photo_is_turned_upright()
        {
            using var repo = new TempRepo();
            var path = repo.Path_("phone.jpg");
            using (var bitmap = new Bitmap(200, 100, PixelFormat.Format24bppRgb))
            {
                var orientation = (PropertyItem)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(PropertyItem));
                orientation.Id = 0x0112;
                orientation.Type = 3;
                orientation.Len = 2;
                orientation.Value = BitConverter.GetBytes((ushort)6);
                bitmap.SetPropertyItem(orientation);
                bitmap.Save(path, ImageFormat.Jpeg);
            }

            var image = ImageFile.Read(path, "phone.jpg", 1600, out var size);
            Assert.Equal(("100x200", 100, 200), (size, image.Width, image.Height));
        }

        [Theory]
        [InlineData("Qwen3-VL-32B-Instruct", true)]
        [InlineData("qwen2.5vl:7b", true)]
        [InlineData("OpenGVLab/InternVL3-8B", true)]
        [InlineData("llama-3.2-11b-vision", true)]
        [InlineData("gemini-2.5-flash", true)]
        [InlineData("Qwen3-Coder-30B", false)]
        [InlineData("gpt-oss-120b", false)]
        [InlineData("provision-7b", false)]
        [InlineData("local", false)]
        public void The_name_of_a_model_may_say_that_it_sees(string model, bool sees)
        {
            Assert.Equal(sees, new LlmOptions { Model = model }.SeesImages);
            Assert.True(new LlmOptions { Model = model, Vision = true }.SeesImages);
            Assert.False(new LlmOptions { Model = model, Vision = false }.SeesImages);
        }

        [Fact]
        public async Task An_attached_picture_goes_to_the_server_between_the_files_and_the_request()
        {
            using var repo = new TempRepo();
            repo.Write("src/A.cs", "class A { }");
            var data = File.ReadAllBytes(Picture(repo, "docs/shot.png", 280, 140));
            var llm = new ScriptedLlm().ThenAnswer("A blank picture.");
            var config = Vision();
            var (agent, _) = CreateAgent(repo, llm, config);
            var observer = new Recorder();

            await agent.RunAsync("Why does @docs/shot.png look wrong? See @src/A.cs", observer, CancellationToken.None);

            Assert.Equal(new[] { ("docs/shot.png", "280x140", (string?)null), ("src/A.cs", "1 line", null) }, observer.Files.Select(f => (f.Path, f.Summary!, f.Error)));
            var attachment = agent.Session.History.Single(m => m.Kind == MessageKind.Attachment);
            Assert.Contains("<picture path=\"docs/shot.png\">\nPicture 1 of this message: 280x140\n</picture>", attachment.Content);
            Assert.True(TokenEstimator.Estimate(attachment) > 50);

            // Read back for a saved conversation, the chip says the same.
            Assert.Equal("280x140", Mentions.ReadMessage(attachment.Content)[0].Summary);

            var sent = OpenAiChatClient.SerializeMessages(llm.Requests[0].Messages, textMode: false, sendReasoning: false);
            var parts = Assert.IsType<JsonArray>(sent.Last()!["content"]);
            Assert.Equal(new[] { "text", "image_url", "text" }, parts.Select(p => (string)p!["type"]!));
            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(data), (string)parts[1]!["image_url"]!["url"]!);
            Assert.EndsWith("See @src/A.cs", (string)parts[2]!["text"]!);

            // Another model that sees none, such as the one of llm.escalation, is told instead.
            sent = OpenAiChatClient.SerializeMessages(llm.Requests[0].Messages, textMode: false, sendReasoning: false, sendImages: false);
            Assert.Contains("[not shown, as this model cannot see pictures: docs/shot.png]", (string)sent.Last()!["content"]!);
        }

        [Fact]
        public async Task A_model_that_sees_no_pictures_is_sent_none()
        {
            using var repo = new TempRepo();
            Picture(repo, "shot.png", 100, 100);
            var llm = new ScriptedLlm().ThenAnswer("I cannot see it.");
            var (agent, context) = CreateAgent(repo, llm, Vision(false));
            var observer = new Recorder();

            await agent.RunAsync("Look at @shot.png", observer, CancellationToken.None);

            var file = Assert.Single(observer.Files);
            Assert.Contains("llm.vision", file.Error);
            Assert.DoesNotContain(agent.Session.History, m => m.Images is not null || m.Kind == MessageKind.Attachment);

            var read = await new ReadTool().Run(context, new { path = "shot.png" });
            Assert.True(read.IsError);
            Assert.Contains("@shot.png", read.Output);
        }

        [Fact]
        public async Task A_model_nothing_is_known_about_is_tried_once()
        {
            using var repo = new TempRepo();
            Picture(repo, "shot.png", 100, 100);
            Picture(repo, "second.png", 100, 100);
            var llm = new ScriptedLlm().ThenAnswer("1").ThenAnswer("2").ThenAnswer("3").ThenAnswer("4").ThenAnswer("5");
            var config = new NexaConfig { Llm = new LlmOptions { Model = "some-model" } };
            var (agent, _) = CreateAgent(repo, llm, config);
            var results = new Queue<PictureCheckResult>(new[]
            {
                new PictureCheckResult(null, "", "connection refused"),
                new PictureCheckResult(false, "I see no picture.", null),
                new PictureCheckResult(true, "4711", null),
            });
            agent.TryPictures = _ => Task.FromResult(results.Dequeue());

            // No answer: said, and tried again with the next request, but not for each picture.
            var observer = new Recorder();
            await agent.RunAsync("Compare @shot.png and @second.png", observer, CancellationToken.None);
            Assert.Equal(2, results.Count);
            Assert.All(observer.Files, f => Assert.Contains("connection refused", f.Error));
            await agent.RunAsync("Look at @shot.png", observer, CancellationToken.None);
            Assert.Contains("I see no picture.", observer.Files.Last().Error);
            Assert.Equal((false, true), (config.Llm.SeesImages, config.Llm.KnowsSight));

            // Known now: not tried again.
            await agent.RunAsync("Look at @shot.png", observer, CancellationToken.None);
            Assert.Contains("some-model does not see pictures", observer.Files.Last().Error);
            Assert.Single(results);

            // Another model, or what was found is forgotten.
            config.Llm.FoundSight(null);
            await agent.RunAsync("Look at @shot.png", observer, CancellationToken.None);
            Assert.Null(observer.Files.Last().Error);
            Assert.NotNull(llm.Requests.Last().Messages.Last(m => m.Images is not null).Images);
            Assert.True(config.Llm.SeesImages);
            config.Llm.Model = "another-model";
            Assert.False(config.Llm.KnowsSight);
        }

        [Theory]
        [InlineData(System.Net.HttpStatusCode.OK, "The number is 4711.", true)]
        [InlineData(System.Net.HttpStatusCode.OK, "I cannot see a picture.", false)]
        [InlineData(System.Net.HttpStatusCode.OK, "", null)]
        [InlineData(System.Net.HttpStatusCode.BadRequest, "this model does not support image input", false)]
        [InlineData(System.Net.HttpStatusCode.Unauthorized, "invalid api key", null)]
        public async Task A_test_picture_shows_whether_a_model_sees(System.Net.HttpStatusCode status, string answer, bool? sees)
        {
            var asked = new List<string>();
            var listener = new System.Net.HttpListener();
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            var url = $"http://localhost:{((System.Net.IPEndPoint)probe.LocalEndpoint).Port}/";
            probe.Stop();
            listener.Prefixes.Add(url);
            listener.Start();
            using var closed = listener;
            var served = Task.Run(async () =>
            {
                while (true)
                {
                    var c = await listener.GetContextAsync();
                    using (var reader = new StreamReader(c.Request.InputStream)) asked.Add(await reader.ReadToEndAsync());
                    var json = status == System.Net.HttpStatusCode.OK
                        ? "{\"choices\":[{\"message\":{\"content\":\"" + answer + "\"},\"finish_reason\":\"" + (answer.Length == 0 ? "length" : "stop") + "\"}]}"
                        : "{\"error\":{\"message\":\"" + answer + "\"}}";
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    c.Response.StatusCode = (int)status;
                    c.Response.ContentType = "application/json";
                    c.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    c.Response.Close();
                }
            });
            var llm = new LlmOptions { BaseUrl = url + "v1", Model = "m" };

            var result = await PictureCheck.RunAsync(llm, "4711", CancellationToken.None);

            Assert.Equal(sees, result.Sees);
            Assert.Contains("data:image/png;base64,", asked[0]);
            Assert.Null(llm.Vision);
            if (sees != true) Assert.Contains(answer.Length == 0 ? "did not finish" : answer, result.Describe("m"));
            GC.KeepAlive(served.ContinueWith(t => t.Exception, TaskScheduler.Default));
        }

        [Fact]
        public async Task Another_model_puts_the_picture_into_words()
        {
            using var repo = new TempRepo();
            Picture(repo, "shot.png", 100, 50);
            Picture(repo, "second.png", 100, 50);
            var llm = new ScriptedLlm().ThenAnswer("The button is cut off.").ThenAnswer("I see.");
            var eyes = new ScriptedLlm().ThenAnswer("An error dialog.\n\"파일을 찾을 수 없습니다\"");
            var config = Vision(false);
            var (agent, context) = CreateAgent(repo, llm, config);
            agent.Pictures = new PictureReader(eyes, "qwen3-vl-8b");
            var observer = new Recorder();

            await agent.RunAsync("Why is this shown? @shot.png", observer, CancellationToken.None);

            // The model that sees gets the picture and the request ...
            var question = eyes.Requests.Single().Messages.Last();
            Assert.Contains("Why is this shown?", question.Content);
            Assert.Equal("shot.png", question.Images!.Single().Path);

            // ... and the main one the words, without the picture.
            var attachment = agent.Session.History.Single(m => m.Kind == MessageKind.Attachment);
            Assert.Null(attachment.Images);
            Assert.Contains("파일을 찾을 수 없습니다", attachment.Content);
            Assert.Equal("100x50, described by qwen3-vl-8b", observer.Files.Single().Summary);
            Assert.Equal("100x50, described by qwen3-vl-8b", Mentions.ReadMessage(attachment.Content).Single().Summary);
            Assert.Equal(1, context.Stats[AgentStats.PictureDescribed]);

            // No answer: the user is told, and the request goes on without the picture.
            observer.Files.Clear();
            eyes.ThenAnswer("  ");
            await agent.RunAsync("And @second.png?", observer, CancellationToken.None);
            Assert.Contains("qwen3-vl-8b (llm.visionModel) could not describe it", observer.Files.Single().Error);

            // A main model that sees gets the picture itself.
            config.Llm.Vision = true;
            llm.ThenAnswer("Yes.");
            await agent.RunAsync("Look at @shot.png again", observer, CancellationToken.None);
            Assert.NotNull(agent.Session.History.Last(m => m.Kind == MessageKind.Attachment).Images);
            Assert.Equal(2, eyes.Requests.Count);
        }

        [Fact]
        public void The_settings_of_the_model_for_pictures_build_on_those_of_the_main_one()
        {
            var main = new LlmOptions { BaseUrl = "http://a:1/v1", ApiKey = "k", Model = "coder", Vision = false, VisionModel = new JsonObject { ["model"] = "eyes" }, Escalation = new JsonObject { ["model"] = "big" } };
            var eyes = main.ForPictures()!;
            Assert.Equal(("http://a:1/v1", "k", "eyes", true), (eyes.BaseUrl, eyes.ApiKey, eyes.Model, eyes.SeesImages));
            Assert.Null(eyes.VisionModel);
            Assert.False(main.With(main.Escalation!).SeesImages);
            Assert.Null(new LlmOptions().ForPictures());
        }

        [Fact]
        public void A_picture_is_saved_once_and_read_back_with_the_session()
        {
            using var repo = new TempRepo();
            var image = ImageFile.Read(Picture(repo, "shot.png", 90, 80), "shot.png", 1600, out _);
            var session = new AgentSession();
            for (int i = 0; i < 2; i++)
            {
                var message = ChatMessage.User("see", MessageKind.Attachment);
                message.Images = new[] { image };
                session.History.Add(message);
            }

            var store = SessionStore.ForRepository(repo.Root);
            store.Save(session);
            store.Save(session);
            var file = Assert.Single(Directory.GetFiles(Path.Combine(store.Folder, "images")));
            Assert.DoesNotContain(Convert.ToBase64String(image.Data), File.ReadAllText(store.PathFor(session.Id)));

            var loaded = store.Load(session.Id).Session.History[1].Images!.Single();
            Assert.Equal(("shot.png", "image/png", 90, 80), (loaded.Path, loaded.MediaType, loaded.Width, loaded.Height));
            Assert.Equal(image.Data, loaded.Data);

            File.Delete(file);
            var without = store.Load(session.Id).Session.History[0];
            Assert.Null(without.Images);
            Assert.Contains("the picture shot.png is no longer there", without.Content);
        }

        [Fact]
        public void An_old_picture_makes_room_when_the_context_is_full()
        {
            var config = new NexaConfig { Llm = new LlmOptions { ContextWindow = 8000, MaxOutputTokens = 1000 } };
            var session = new AgentSession();
            var message = ChatMessage.User(Mentions.MessageHeader + "\n\n<picture path=\"shot.png\">\nPicture 1 of this message: 1600x900\n</picture>", MessageKind.Attachment);
            message.Images = new[] { new ChatImage("shot.png", "image/png", 1600, 900, new byte[10]) };
            session.History.Add(message);
            for (int i = 0; i < 8; i++) session.History.Add(i % 2 == 0 ? ChatMessage.User(new string('a', 3200)) : ChatMessage.Assistant(new string('b', 1000)));

            var result = ContextPruner.Prune(session, config, 0, new NullAgentObserver());

            Assert.Null(message.Images);
            Assert.Contains("shot.png", message.Content);
            Assert.True(result.Freed > 1500);
        }

        [Fact]
        public async Task A_server_that_refuses_the_picture_is_explained()
        {
            var question = ChatMessage.User("What is this?");
            question.Images = new[] { ImageFile.WithText("7") };
            var handler = new SequenceHttpHandler((HttpStatusCode.BadRequest, "{\"message\":\"At most 0 image(s) may be provided in one prompt.\"}"));
            using var client = new OpenAiChatClient(new LlmOptions { Model = "coder", Vision = true }, handler);

            // The answer is not to leave out another field and to try again.
            var ex = await Assert.ThrowsAsync<LlmException>(() => client.CompleteAsync(new ChatRequest { Messages = new[] { question }, ThinkLess = true }, null, CancellationToken.None));
            Assert.StartsWith("HTTP 400: At most 0 image(s)", ex.Message);
            Assert.Contains("set llm.vision to false", ex.Message);
            Assert.Single(handler.RequestBodies);
            Assert.Contains("image_url", handler.RequestBodies[0]);
        }
    }
}
