using System;
using System.IO;

namespace NexaCoder.Desktop.Services
{
    /// <summary>The checked-out branch, read from .git/HEAD (no git needed), for the status bar.</summary>
    public static class GitInfo
    {
        /// <summary>The branch name, the short commit id when HEAD is detached, or null outside a git repository.</summary>
        public static string? Branch(string root)
        {
            try
            {
                var git = Path.Combine(root, ".git");
                string? gitDir = null;
                if (Directory.Exists(git))
                {
                    gitDir = git;
                }
                else if (File.Exists(git))
                {
                    // A worktree or submodule: ".git" is a file that says "gitdir: <path>".
                    var line = File.ReadAllText(git).Trim();
                    if (line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    {
                        gitDir = Path.GetFullPath(Path.Combine(root, line.Substring("gitdir:".Length).Trim()));
                    }
                }

                var head = gitDir is null ? null : Path.Combine(gitDir, "HEAD");
                if (head is null || !File.Exists(head)) return null;

                var text = File.ReadAllText(head).Trim();
                const string prefix = "ref: refs/heads/";
                if (text.StartsWith(prefix, StringComparison.Ordinal)) return text.Substring(prefix.Length);
                if (text.StartsWith("ref: ", StringComparison.Ordinal)) return text.Substring(5);
                return text.Length >= 7 ? text.Substring(0, 7) : text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
