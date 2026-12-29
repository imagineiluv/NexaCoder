using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Resources;
using System.Runtime.InteropServices;
using System.Windows.Media;
using NexaCoder.Desktop.Commands;
using NexaCoder.Desktop.Controls;
using NexaCoder.Desktop.ViewModels;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>The program's icon and the icons of its screens.</summary>
    public class IconTests
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern uint ExtractIconEx(string file, int index, IntPtr large, IntPtr small, uint count);

        [Fact]
        public void Both_programs_have_an_icon()
        {
            foreach (var program in new[] { typeof(NexaCoder.Desktop.App).Assembly, typeof(NexaCoder.Cli.EvalCompare).Assembly })
            {
                Assert.EndsWith(".exe", program.Location, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(1u, ExtractIconEx(program.Location, -1, IntPtr.Zero, IntPtr.Zero, 0));
            }
        }

        [Fact]
        public void The_icon_has_every_size_that_windows_asks_for()
        {
            // The window takes it from the program's resources (Icon="Assets/nexacoder.ico").
            var app = typeof(NexaCoder.Desktop.App).Assembly;
            using var resources = app.GetManifestResourceStream("nexacoder-desktop.g.resources")!;
            using var reader = new ResourceReader(resources);
            var stream = (Stream)reader.Cast<DictionaryEntry>().Single(e => (string)e.Key == "assets/nexacoder.ico").Value!;
            using var icon = new BinaryReader(stream);
            Assert.Equal(0, icon.ReadInt16());
            Assert.Equal(1, icon.ReadInt16());
            var sizes = Enumerable.Range(0, icon.ReadInt16()).Select(_ =>
            {
                int width = icon.ReadByte();
                icon.ReadBytes(15);
                return width == 0 ? 256 : width;
            }).ToArray();
            Assert.Equal(new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 }, sizes);
        }

        [Fact]
        public void Every_command_and_tool_has_its_icon()
        {
            foreach (var command in SlashCommands.All) Assert.True(command.Icon != Glyphs.Commands, command.Name + " has no icon: add one to Glyphs.ForCommand");
            Assert.Equal(Glyphs.Edit, new ToolItem("1", "edit", "edit src/A.cs").Icon);
            Assert.Equal(Glyphs.Search, new ToolItem("2", "grep", "grep Reserve").Icon);
            Assert.Equal(Glyphs.Checklist, new ToolItem("3", "test", "test").Icon);
            Assert.Equal(Glyphs.Plug, new ToolItem("4", "mcp__kit__send", "send").Icon);
            Assert.Equal(Glyphs.Warning, new NoticeItem("Careful", NoticeLevel.Warning).Icon);
        }

        [Fact]
        public void The_icon_font_of_this_windows_has_every_character()
        {
            var characters = typeof(Glyphs).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (f.Name, Text: (string)f.GetRawConstantValue()!)).ToList();
            Assert.True(characters.Count > 30);
            Assert.All(characters, c => Assert.Equal(1, c.Text.Length));

            // Windows 11 has both fonts, Windows 10 the second, a server without a desktop maybe neither.
            foreach (var name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
            {
                var family = Fonts.SystemFontFamilies.FirstOrDefault(f => f.Source == name);
                if (family is null || !family.GetTypefaces().First().TryGetGlyphTypeface(out var font)) continue;
                var missing = characters.Where(c => !font.CharacterToGlyphMap.ContainsKey(c.Text[0])).Select(c => c.Name);
                Assert.True(!missing.Any(), $"{name} lacks {string.Join(", ", missing)}");
            }
        }
    }
}
