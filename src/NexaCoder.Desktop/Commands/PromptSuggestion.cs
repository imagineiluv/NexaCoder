using NexaCoder.Desktop.Controls;
using NexaCoder.Desktop.Text;

namespace NexaCoder.Desktop.Commands
{
    /// <summary>One line of the list above the prompt: a command after '/', or a file after '@'.</summary>
    public abstract class PromptSuggestion
    {
        /// <summary>The left column: "/diff &lt;file&gt;", "OrderService.cs".</summary>
        public abstract string Usage { get; }

        /// <summary>The right column, dimmed: what the command does, or the folder of the file.</summary>
        public abstract string Description { get; }

        /// <summary>A character of the icon font (<see cref="Glyphs"/>).</summary>
        public abstract string Icon { get; }

        /// <summary>Whether the line shows the same thing: then it need not be drawn again.</summary>
        public virtual bool IsSame(PromptSuggestion other) => ReferenceEquals(this, other);
    }

    /// <summary>A file or folder of the repository, offered after '@'.</summary>
    public sealed class FileSuggestion : PromptSuggestion
    {
        public FileSuggestion(FileEntry entry) => Entry = entry;

        public FileEntry Entry { get; }

        public override string Usage => Entry.IsDirectory ? Entry.Name + "/" : Entry.Name;

        public override string Description => Entry.Folder.Length == 0 ? (Entry.IsDirectory ? "folder" : "") : Entry.Folder + "/";

        public override string Icon => Entry.IsDirectory ? Glyphs.Folder : Glyphs.Document;

        public override bool IsSame(PromptSuggestion other) => other is FileSuggestion file && file.Entry.IsDirectory == Entry.IsDirectory && file.Entry.Path == Entry.Path;
    }
}
