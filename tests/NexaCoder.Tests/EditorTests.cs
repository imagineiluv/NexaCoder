using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Text;
using NexaCoder.Desktop.Commands;
using NexaCoder.Desktop.Services;
using NexaCoder.Desktop.Text;
using NexaCoder.Desktop.ViewModels;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Opening files in the editor: where a click goes, and the command lines the editors get. Nothing is started.</summary>
    public class EditorTests
    {
        const string File = @"C:\repo dir\src\A.cs";

        static readonly IReadOnlyList<EditorInfo> Installed = new[]
        {
            new EditorInfo(EditorKind.VisualStudio, "vs2022", "Visual Studio 2022 Enterprise", @"C:\VS\2022\devenv.exe", 17),
            new EditorInfo(EditorKind.VisualStudio, "vs2019", "Visual Studio 2019 Professional", @"C:\VS\2019\devenv.exe", 16),
            new EditorInfo(EditorKind.VsCode, "code", "Visual Studio Code", @"C:\Code\Code.exe"),
            new EditorInfo(EditorKind.NotepadPlusPlus, "notepad++", "Notepad++", @"C:\Npp\notepad++.exe"),
        };

        [Fact]
        public void Diff_rows_open_where_the_line_is_now()
        {
            var diff = LineDiff.Unified("a\nb\nc\nd\n", "a\nB\nc\nd\ne\n", "src/A.cs", context: 1, maxLines: 100).Text;
            var rows = UnifiedDiff.Parse(diff, "src/A.cs");

            Assert.All(rows, r => Assert.Equal("src/A.cs", r.Location!.Path));
            Assert.Equal(1, rows[0].Location!.Line); // the hunk: where it starts
            Assert.Equal(1, rows.First(r => r.Kind == DiffLineKind.Context).Location!.Line);
            Assert.Equal(2, rows.Single(r => r.Kind == DiffLineKind.Removed).Location!.Line); // "b" was where "B" is now
            Assert.Equal(new[] { 2, 5 }, rows.Where(r => r.Kind == DiffLineKind.Added).Select(r => r.Location!.Line));
            Assert.Equal("src/A.cs:2", FileLocation.FirstChange(rows)!.ToString());

            // Without the file there is nothing to open.
            Assert.All(UnifiedDiff.Parse(diff), r => Assert.Null(r.Location));
        }

        [Fact]
        public void A_removed_last_line_opens_past_the_end_and_notes_open_nothing()
        {
            var removed = UnifiedDiff.Parse(LineDiff.Unified("a\nb\n", "a\n", "A.cs", context: 1, maxLines: 100).Text, "A.cs");
            Assert.Equal(2, removed.Single(r => r.Kind == DiffLineKind.Removed).Location!.Line);

            var created = UnifiedDiff.Parse("new file A.cs (2 lines)\n+x\n+y\n", "A.cs");
            Assert.Null(created[0].Location);
            Assert.Equal(new[] { 1, 2 }, created.Skip(1).Select(r => r.Location!.Line));
            Assert.Equal(1, FileLocation.FirstChange(created)!.Line);
        }

        [Fact]
        public void Items_point_at_their_file()
        {
            var chip = new AttachmentChip(new AttachedFile("src/A.cs:40-80를", "src/A.cs", "41 lines", null));
            Assert.Equal("src/A.cs:40", chip.Location!.ToString());
            Assert.Equal(0, new AttachmentChip(new AttachedFile("A.cs", "src/A.cs", "3 lines", null)).Location!.Line);
            Assert.Null(new AttachmentChip(new AttachedFile("B.cs", "B.cs", null, "not found")).Location);

            var tool = new ToolItem("1", "edit", "edit src/A.cs", new FileLocation("src/A.cs"));
            Assert.True(tool.HasLocation);
            tool.Complete("Edited.", false, UnifiedDiff.Parse(LineDiff.Unified("a\nb\nc\n", "a\nb\nC\n", "src/A.cs", 1, 100).Text, "src/A.cs"));
            Assert.Equal(3, tool.Location!.Line);
            Assert.False(new ToolItem("2", "run_command", "$ dir").HasLocation);

            Assert.Equal(2, new DiffItem("src/A.cs", "+1 -1", LineDiff.Unified("a\nb\n", "a\nB\n", "src/A.cs", 1, 100).Text).Location!.Line);
            Assert.Null(new DiffItem("src/A.cs", "deleted", "").Location);
            Assert.True(new ChangedFileEntry("src/A.cs", "M", 1, 1, new RelayCommand(() => { }), new RelayCommand(() => { })).HasLocation);
            Assert.False(new ChangedFileEntry("src/B.cs", "D", 0, 3, new RelayCommand(() => { }), new RelayCommand(() => { })).HasLocation);
        }

        [Fact]
        public void Tool_calls_point_at_the_file_they_read_or_change()
        {
            using var repo = new TempRepo();
            repo.Write("src/A.cs", "class A {}\n");
            var context = repo.Context();

            Assert.Equal("src/A.cs:40", UiObserver.LocationOf(new ToolCall("1", "read", "{\"path\":\"src/A.cs\",\"offset\":40}"), context)!.ToString());
            Assert.Equal("src/A.cs", UiObserver.LocationOf(new ToolCall("2", "str_replace", "{\"path\":\"src/A.cs\"}"), context)!.ToString());
            Assert.Null(UiObserver.LocationOf(new ToolCall("3", "run_command", "{\"command\":\"dir\"}"), context));
            Assert.Null(UiObserver.LocationOf(new ToolCall("4", "read", "{not json"), context));
        }

        [Fact]
        public void Editor_command_lines()
        {
            Assert.Equal("\"C:\\repo dir\" -g \"C:\\repo dir\\src\\A.cs:12\"", EditorLauncher.Arguments(EditorKind.VsCode, File, 12, @"C:\repo dir"));
            Assert.Equal("\"C:\\repo dir\\src\\A.cs\"", EditorLauncher.Arguments(EditorKind.VsCode, File, 0, null));
            Assert.Equal("-n12 \"C:\\repo dir\\src\\A.cs\"", EditorLauncher.Arguments(EditorKind.NotepadPlusPlus, File, 12, null));

            // A drive's root would end in \" and escape the quote.
            Assert.Equal("\"C:\\.\" -g \"C:\\A.cs:3\"", EditorLauncher.Arguments(EditorKind.VsCode, @"C:\A.cs", 3, @"C:\"));
        }

        [Fact]
        public void Commands_get_the_file_and_line_filled_in_and_quoted()
        {
            var rider = EditorLauncher.ExpandCommand("\"C:\\Program Files\\Rider\\rider64.exe\" --line {line} {file}", File, 12, null);
            Assert.Equal(@"C:\Program Files\Rider\rider64.exe", rider.Program);
            Assert.Equal("--line 12 \"C:\\repo dir\\src\\A.cs\"", rider.Arguments);

            // Already in quotes: the path goes in as it is.
            var code = EditorLauncher.ExpandCommand("code -g \"{file}:{line}\" {Folder}", File, 0, @"C:\repo dir");
            Assert.Equal("code", code.Program);
            Assert.Equal("-g \"C:\\repo dir\\src\\A.cs:1\" \"C:\\repo dir\"", code.Arguments);

            Assert.Equal("{column} \"C:\\repo dir\\src\\A.cs\"", EditorLauncher.ExpandCommand("ed {column} {file}", File, 3, null).Arguments);
            Assert.Throws<EditorException>(() => EditorLauncher.ExpandCommand("\"C:\\ed.exe {file}", File, 1, null));
            Assert.Throws<EditorException>(() => EditorLauncher.ExpandCommand("{file}", File, 1, null));
        }

        [Theory]
        [InlineData("auto", "auto")]
        [InlineData("Automatic", "auto")]
        [InlineData("system", "system")]
        [InlineData("Visual Studio", "vs")]
        [InlineData("vs2019", "vs2019")]
        [InlineData("2019", "vs2019")]
        [InlineData("visual studio 2022", "vs2022")]
        [InlineData("VS Code", "code")]
        [InlineData("vscode", "code")]
        [InlineData("npp", "notepad++")]
        [InlineData("Notepad", "notepad++")]
        [InlineData("subl -n {file}:{line}", "subl -n {file}:{line}")]
        public void Editor_names_resolve(string input, string expected)
        {
            Assert.Equal(expected, EditorLauncher.Resolve(input, Installed, out var problem));
            Assert.Null(problem);
        }

        [Fact]
        public void Unknown_or_missing_editors_are_refused()
        {
            Assert.Null(EditorLauncher.Resolve("emacs", Installed, out var problem));
            Assert.Contains("vs2019", problem);
            Assert.Contains("{file}", problem);
            Assert.Null(EditorLauncher.Resolve("code", Installed.Where(e => e.Kind != EditorKind.VsCode).ToList(), out _));

            Assert.Equal("Visual Studio 2019 Professional", EditorLauncher.Describe("vs2019", Installed));
            Assert.StartsWith("automatic", EditorLauncher.Describe(null, Installed));
            Assert.StartsWith("the command ", EditorLauncher.Describe("ed {file}", Installed));
        }

        [Fact]
        public async Task Opening_with_an_editor_that_is_not_here_says_so()
        {
            var launcher = new EditorLauncher(() => Task.FromResult<IReadOnlyList<EditorInfo>>(Array.Empty<EditorInfo>()));
            var error = await Assert.ThrowsAsync<EditorException>(() => launcher.OpenAsync("code", File, 3, null, null, null, CancellationToken.None));
            Assert.Contains("/editor", error.Message);
            await Assert.ThrowsAsync<EditorException>(() => launcher.OpenAsync("vs2019", File, 3, null, null, null, CancellationToken.None));
        }

        [Fact]
        public void Visual_Studio_names_and_solutions()
        {
            Assert.Equal(2019, EditorLauncher.YearOf(16));
            Assert.Equal("vs2022", EditorLauncher.VisualStudioId(17));
            Assert.Equal("vs19", EditorLauncher.VisualStudioId(19));
            Assert.Equal(
                "Visual Studio 2022 Enterprise",
                EditorLauncher.VisualStudioName(@"C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\IDE\devenv.exe", 17));
            Assert.Equal("Visual Studio 2019", EditorLauncher.VisualStudioName(@"D:\Tools\VS\Common7\IDE\devenv.exe", 16));

            // The instance to use: the one whose solution holds the file, then one in the same project folder.
            Assert.Equal(2, VisualStudioAutomation.Score(@"C:\repo\Shop.sln", @"C:\repo\src\A.cs", @"C:\repo"));
            Assert.Equal(1, VisualStudioAutomation.Score(@"C:\repo\src\App\App.sln", @"C:\repo\tests\T.cs", @"C:\repo"));
            Assert.Equal(0, VisualStudioAutomation.Score(@"D:\other\X.sln", @"C:\repo\src\A.cs", @"C:\repo"));
            Assert.Equal(0, VisualStudioAutomation.Score("", @"C:\repo\src\A.cs", @"C:\repo"));
        }

        [Theory]
        [InlineData("build.bat", true)]
        [InlineData("run.PS1", true)]
        [InlineData("tool.exe", true)]
        [InlineData("script.vbs", true)]
        [InlineData("A.cs", false)]
        [InlineData("App.config", false)]
        [InlineData("README", false)]
        public void Files_Windows_would_run_open_in_Notepad(string file, bool runnable) =>
            Assert.Equal(runnable, EditorLauncher.IsRunnable(file));

        [Fact]
        public void The_editor_is_remembered_per_user()
        {
            using var repo = new TempRepo();
            var path = Path.Combine(repo.Root, "desktop.txt");
            Assert.Equal(EditorLauncher.Automatic, DesktopSettings.Load(path).Editor);

            var settings = new DesktopSettings { Editor = "\"C:\\Tools\\ed.exe\" --line {line} {file}" };
            settings.Save(path);
            Assert.Equal(settings.Editor, DesktopSettings.Load(path).Editor);
            Assert.Contains(SlashCommands.All, c => c.Name == "/editor");
        }
    }
}
