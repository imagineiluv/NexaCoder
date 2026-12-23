using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;
using NexaCoder.Tools.CSharp;

namespace NexaCoder.Tools
{
    /// <summary>Two folders with C# code side by side (see <see cref="ProjectDiff"/>).</summary>
    public sealed class CompareProjectsTool : ITool
    {
        const int MaxChars = 12_000;

        ProjectDiff? _diff;

        public string Name => "compare_projects";

        public string Description =>
            "Compare the C# code of two folders, such as two projects: the types only one of them has, and the members and code in which " +
            "types of both differ. Use it for every question about what is missing or different between two projects.";

        public bool IsReadOnly => true;

        public JsonObject Parameters { get; } = Schema.Object(
            ("a", Schema.String("The first folder. Outside the repository: its full path."), true),
            ("b", Schema.String("The second folder. Outside the repository: its full path."), true),
            ("name", Schema.String("Only types whose name contains this, with all their members."), false));

        public string Summarize(ToolArgs args) => $"compare_projects {args.GetString("a")} {args.GetString("b")}" + (args.GetString("name") is { Length: > 0 } n ? $" ({n})" : "");

        public async Task<ToolResult> ExecuteAsync(ToolArgs args, ToolContext context, CancellationToken cancellationToken)
        {
            var folders = new[] { Resolve(args.RequireString("a"), context), Resolve(args.RequireString("b"), context) };
            foreach (var folder in folders)
            {
                if (!Directory.Exists(folder)) return ToolResult.Error($"{context.Display(folder)} is not a directory.{Known(context)}");
                var denied = await context.AuthorizeAsync("read", folder, $"Compare {context.Display(folder)}", null, cancellationToken);
                if (denied is not null) return ToolResult.Error(denied);
            }

            if (folders[0].Equals(folders[1], PathUtil.Comparison)) return ToolResult.Error($"a and b are the same folder.{Known(context)}");
            _diff ??= new ProjectDiff(context);
            var name = args.GetString("name") is { Length: > 0 } n ? n.Trim() : null;
            return ToolResult.Ok(await Task.Run(() => _diff.Describe(folders[0], folders[1], name, MaxChars, "give name for one type, or subfolders as a and b", cancellationToken), cancellationToken));
        }

        /// <summary>A model that names the other project of the request without its path means that one.</summary>
        static string Resolve(string input, ToolContext context)
        {
            var path = context.ResolvePath(input);
            if (Directory.Exists(path)) return path;
            var name = input.Trim().Trim('/', '\\');
            if (name.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || Path.IsPathRooted(name)) return path;
            return context.Others.List.Append(context.Root).FirstOrDefault(f => Path.GetFileName(f).Equals(name, PathUtil.Comparison)) ??
                   context.Others.List.Select(f => PathUtil.Normalize(Path.Combine(f, name))).FirstOrDefault(Directory.Exists) ?? path;
        }

        static string Known(ToolContext context) => context.Others.List.Count == 0
            ? ""
            : $" The opened folder is {PathUtil.ToSlash(context.Root)}; other folders of this session: {string.Join(", ", context.Others.List.Select(PathUtil.ToSlash))}.";
    }
}
