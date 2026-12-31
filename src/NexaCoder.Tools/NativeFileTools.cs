using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools
{
    public sealed class FileInfoTool : ITool
    {
        public string Name => "file_info";
        public string Description => "Check existence, file size in bytes and UTC modification time for one repository-local file or directory, without reading contents or running shell. Use read for content or listing directories.";
        public bool IsReadOnly => true;
        public JsonObject Parameters { get; } = Schema.Object(("path", Schema.String("Repository-relative file or directory."), true));
        public string Summarize(ToolArgs args) => "file info " + args.GetString("path");

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            string path = context.ResolvePath(args.RequireString("path"));
            if (!context.IsInsideRoot(path)) return ToolResult.Error("Only safe paths inside the repository are supported; links and external paths are blocked.");
            string display = context.Display(path);
            if (context.Permissions.RequiresExplicitApproval(PermissionEngine.ExternalReadAction, display) || IsInternal(display))
                return ToolResult.Error("Protected location. No file information was read.");
            var denied = await context.AuthorizeAsync("read", path, "Inspect " + display, null, cancellationToken);
            if (denied is not null) return ToolResult.Error(denied);
            cancellationToken.ThrowIfCancellationRequested();
            if (!context.IsInsideRoot(path)) return ToolResult.Error("Path changed or became unsafe.");
            if (Directory.Exists(path)) return ToolResult.Ok($"{display}: directory, modified UTC {Directory.GetLastWriteTimeUtc(path):O}.");
            if (!File.Exists(path)) return ToolResult.Ok($"{display}: does not exist.");
            var info = new FileInfo(path);
            return ToolResult.Ok($"{display}: file, {info.Length.ToString(CultureInfo.InvariantCulture)} bytes, modified UTC {info.LastWriteTimeUtc:O}.");
        }
        internal static bool IsInternal(string path) => path.Split('/').Any(segment =>
            segment.Equals(".git", StringComparison.OrdinalIgnoreCase) || segment.Equals(".nexacoder", StringComparison.OrdinalIgnoreCase));
    }

    public sealed class CopyFileTool : ITool
    {
        // Deliberately not arbitrary binary, scripts, source code, project/build configuration or directories.
        static readonly string[] DataExtensions = { ".txt", ".xml", ".json", ".yaml", ".yml", ".csv", ".md" };
        public string Name => "copy_file";
        public string Description => "Make an exact-byte copy of one bounded, repository-local text/data fixture (.txt, .xml, .json, .yaml, .yml, .csv, .md) into a NEW file with the same extension. Includes normal read/edit permissions and undo; creates parent folders as write does. Never overwrites, copies directories, or follows links. Use edit/write for source code.";
        public bool IsReadOnly => false;
        public JsonObject Parameters { get; } = Schema.Object(
            ("source", Schema.String("Existing repository-local data file."), true),
            ("path", Schema.String("New repository-local destination file with the same extension."), true));
        public string Summarize(ToolArgs args) => $"copy {args.GetString("source")} to {args.GetString("path")}";

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            if (context.Previews is not null) return ToolResult.Error("Copy does not write in preview mode.");
            string source = context.ResolvePath(args.RequireString("source")), destination = context.ResolvePath(args.RequireString("path"));
            if (!context.IsInsideRoot(source) || !context.IsInsideRoot(destination))
                return ToolResult.Error("Copy is restricted to safe repository paths. External paths and links are blocked.");
            string from = context.Display(source), to = context.Display(destination);
            string extension = Path.GetExtension(source);
            if (!DataExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase) ||
                !extension.Equals(Path.GetExtension(destination), StringComparison.OrdinalIgnoreCase))
                return ToolResult.Error("Only the same allowed text/data extension may be copied. Use edit or write for source code.");
            if (Protected(context, from, false) || Protected(context, to, true))
                return ToolResult.Error("Protected file or location. Nothing was copied.");
            if (context.Refused(source) is not null || context.Refused(destination) is not null)
                return ToolResult.Error("A file has an unresolved draft; read and resolve it before copying.");
            var deniedRead = await context.AuthorizeAsync("read", source, "Read source for copy: " + from, null, cancellationToken);
            if (deniedRead is not null) return ToolResult.Error(deniedRead);
            if (!File.Exists(source)) return ToolResult.Error("The source is not an existing file.");
            if (File.Exists(destination) || Directory.Exists(destination) || context.Tracker.HasRead(destination))
                return ToolResult.Error("The destination must be new. Nothing was copied.");

            try
            {
                long limit = Math.Min(context.Limits.MaxFileBytes, 2_000_000L);
                byte[] original;
                using (var stream = OpenSource(source, context))
                    original = BoundedRead(stream, limit, cancellationToken);
                if (TextFile.LooksBinary(original)) return ToolResult.Error("Source is binary; only text/data files are supported.");
                var deniedWrite = await context.AuthorizeAsync("edit", destination, $"Copy {from} to {to}",
                    $"Create a new exact-byte copy ({original.Length} bytes). No overwrite.", cancellationToken);
                if (deniedWrite is not null) return ToolResult.Error(deniedWrite);
                cancellationToken.ThrowIfCancellationRequested();
                // Do not keep a file locked while waiting for the operator. Re-open and compare exact bytes under a read lock
                // before the non-overwriting write. This also catches same-length/timestamp changes.
                using var current = OpenSource(source, context);
                if (!original.SequenceEqual(BoundedRead(current, limit, cancellationToken)) ||
                    !context.IsInsideRoot(source) || !context.IsInsideRoot(destination) ||
                    Protected(context, from, false) || Protected(context, to, true) ||
                    context.Tracker.HasRead(destination) || context.Refused(source) is not null || context.Refused(destination) is not null)
                    return ToolResult.Error("Source or destination changed or became unsafe while approving the copy. Nothing was changed.");
                bool copied = TextFile.CreateCopyIfAbsent(destination, original, context.Backups, context.Tracker);
                context.Permissions.RecordFileWrite(to, copied);
                return copied ? ToolResult.Ok($"Copied {from} to {to} ({original.Length} bytes, exact copy). Not built or tested.")
                    : ToolResult.Error("Destination changed before copying. Nothing was overwritten.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ToolResult.Error("Could not copy the file: " + error.Message);
            }
        }

        static bool Protected(ToolContext context, string path, bool edit) =>
            FileInfoTool.IsInternal(path) || context.Permissions.RequiresExplicitApproval(PermissionEngine.ExternalReadAction, path) ||
            context.Permissions.Evaluate("read", path) == PermissionEffect.Deny ||
            (edit && context.Permissions.Evaluate("edit", path) == PermissionEffect.Deny) ||
            context.Permissions.RequiresExplicitApproval("read", path) ||
            (edit && context.Permissions.RequiresExplicitApproval("edit", path));

        static FileStream OpenSource(string source, ToolContext context)
        {
            if (!context.IsInsideRoot(source)) throw new IOException("Source is unsafe.");
            return new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        static byte[] BoundedRead(FileStream stream, long limit, CancellationToken cancellationToken)
        {
            if (stream.Length > limit) throw new IOException("Source exceeds the copy size limit.");
            var bytes = new byte[(int)stream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = stream.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) throw new IOException("Source changed while reading.");
                offset += count;
            }
            if (stream.ReadByte() != -1) throw new IOException("Source changed while reading.");
            return bytes;
        }
    }
}