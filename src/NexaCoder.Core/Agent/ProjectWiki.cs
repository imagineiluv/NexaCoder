using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Agent
{
    /// <summary>A page of the project wiki.</summary>
    public sealed class WikiPage
    {
        public WikiPage(string name, string relativePath, string title, IReadOnlyList<string> tags, string text, IReadOnlyList<string> links)
        {
            Name = name;
            RelativePath = relativePath;
            Title = title;
            Tags = tags;
            Text = text;
            Links = links;
        }

        /// <summary>The file name without .md: what [[links]] name.</summary>
        public string Name { get; }

        /// <summary>Path inside the wiki folder, with '/'.</summary>
        public string RelativePath { get; }

        public string Title { get; }
        public IReadOnlyList<string> Tags { get; }
        public string Text { get; }

        /// <summary>The pages this one links to with [[name]].</summary>
        public IReadOnlyList<string> Links { get; }
    }

    /// <summary>
    /// The project wiki: markdown pages under one folder with an index.md, linked with [[page]] as in Obsidian. Small local
    /// models do much better when they read what the team already wrote down than when they work it out from the code, so the
    /// index goes into the prompt and wiki_search / wiki_read open the pages. Pages are read again when they change.
    /// </summary>
    public sealed class ProjectWiki
    {
        const int MaxPages = 3000;
        const int MaxPageBytes = 512 * 1024;
        static readonly string[] SkippedFolders = { ".obsidian", ".trash", ".git", "node_modules", "bin", "obj" };
        static readonly Regex FrontMatter = new(@"\A---\r?\n(.*?)\r?\n---\r?\n", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        static readonly Regex FrontTitle = new(@"^title:\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex FrontTags = new(@"^tags:\s*\[?([^\]\r\n]*)\]?\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex Heading1 = new(@"^#\s+(.+?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex WikiLink = new(@"\[\[([^\]\|#\r\n]+)(?:#[^\]\|\r\n]*)?(?:\|[^\]\r\n]*)?\]\]", RegexOptions.CultureInvariant);
        static readonly Regex Terms = new(@"[^\s,.;:!?()\[\]{}""'`<>/\\|=+*&^%$@~]+", RegexOptions.CultureInvariant);

        readonly Dictionary<string, (DateTime Written, WikiPage Page)> _cache = new(StringComparer.OrdinalIgnoreCase);
        readonly object _lock = new();

        public ProjectWiki(string folder, string root)
        {
            Folder = PathUtil.Normalize(folder);
            Display = PathUtil.IsUnder(root, Folder) ? PathUtil.Relative(root, Folder) : PathUtil.ToSlash(Folder);
        }

        /// <summary>The wiki folder (full path).</summary>
        public string Folder { get; }

        /// <summary>The folder as the model and the user see it: relative to the repository when inside it.</summary>
        public string Display { get; }

        /// <summary>
        /// The wiki of the repository at <paramref name="root"/>: wiki.path when set, else a folder with index.md found in the
        /// repository. Null when there is none or wiki.enabled is off; a wiki.path that does not exist adds a notice.
        /// </summary>
        public static ProjectWiki? Find(string root, WikiOptions options, ICollection<string>? notices = null)
        {
            if (!options.Enabled) return null;
            if (!string.IsNullOrWhiteSpace(options.Path))
            {
                var configured = Environment.ExpandEnvironmentVariables(options.Path!.Trim());
                var full = PathUtil.Normalize(Path.IsPathRooted(configured) ? configured : Path.Combine(root, configured));
                if (CompanyPolicy.Current.RefusePath(full, write: false) is { } refused)
                {
                    notices?.Add($"wiki.path: {refused} The wiki tools are off.");
                    return null;
                }

                if (Directory.Exists(full)) return new ProjectWiki(full, root);
                notices?.Add($"wiki.path {options.Path} is not a folder; the wiki tools are off.");
                return null;
            }

            foreach (var candidate in Candidates(root))
            {
                if (File.Exists(Path.Combine(candidate, "index.md"))) return new ProjectWiki(candidate, root);
            }

            return null;
        }

        /// <summary>wiki/, docs/wiki/, .wiki/, then in each top folder: its wiki/ (.project-wiki/wiki/) or itself when named *wiki*.</summary>
        static IEnumerable<string> Candidates(string root)
        {
            yield return Path.Combine(root, "wiki");
            yield return Path.Combine(root, "docs", "wiki");
            yield return Path.Combine(root, ".wiki");
            string[] folders;
            try
            {
                folders = Directory.GetDirectories(root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                yield break;
            }

            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            foreach (var folder in folders)
            {
                var name = Path.GetFileName(folder);
                if (SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                yield return Path.Combine(folder, "wiki");
                if (name.IndexOf("wiki", StringComparison.OrdinalIgnoreCase) >= 0) yield return folder;
            }
        }

        /// <summary>The pages, read again when a file changed.</summary>
        public IReadOnlyList<WikiPage> Pages
        {
            get
            {
                lock (_lock)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var pages = new List<WikiPage>();
                    foreach (var file in MarkdownFiles(Folder).Take(MaxPages))
                    {
                        seen.Add(file);
                        DateTime written;
                        long length;
                        try
                        {
                            var info = new FileInfo(file);
                            written = info.LastWriteTimeUtc;
                            length = info.Length;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            continue;
                        }

                        if (length > MaxPageBytes) continue;
                        if (!_cache.TryGetValue(file, out var cached) || cached.Written != written)
                        {
                            var page = Load(file);
                            if (page is null) continue;
                            cached = (written, page);
                            _cache[file] = cached;
                        }

                        pages.Add(cached.Page);
                    }

                    foreach (var gone in _cache.Keys.Where(k => !seen.Contains(k)).ToList()) _cache.Remove(gone);
                    return pages;
                }
            }
        }

        static IEnumerable<string> MarkdownFiles(string folder)
        {
            var pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                if (!PathUtil.IsSafePath(dir)) continue;
                string[] files, dirs;
                try
                {
                    files = Directory.GetFiles(dir, "*.md");
                    dirs = Directory.GetDirectories(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                foreach (var file in files) if (PathUtil.IsSafePath(file)) yield return file;
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = dirs.Length - 1; i >= 0; i--)
                {
                    if (!SkippedFolders.Contains(Path.GetFileName(dirs[i]), StringComparer.OrdinalIgnoreCase)) pending.Push(dirs[i]);
                }
            }
        }

        WikiPage? Load(string file)
        {
            string text;
            try
            {
                text = File.ReadAllText(file, Encoding.UTF8).Replace("\r\n", "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            var name = Path.GetFileNameWithoutExtension(file);
            var title = "";
            var tags = new List<string>();
            if (FrontMatter.Match(text) is { Success: true } front)
            {
                if (FrontTitle.Match(front.Groups[1].Value) is { Success: true } t) title = t.Groups[1].Value.Trim('"', '\'');
                if (FrontTags.Match(front.Groups[1].Value) is { Success: true } g)
                {
                    tags.AddRange(g.Groups[1].Value.Split(',').Select(s => s.Trim().Trim('"', '\'', '#')).Where(s => s.Length > 0));
                }
            }

            if (title.Length == 0 && Heading1.Match(text) is { Success: true } h) title = h.Groups[1].Value;
            var links = WikiLink.Matches(text).Cast<Match>().Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return new WikiPage(name, PathUtil.Relative(Folder, file), title.Length > 0 ? title : name, tags, text, links);
        }

        /// <summary>
        /// The prompt section: where the wiki is, how to use it, and the start of index.md. "" when the wiki has no pages.
        /// </summary>
        public string PromptSection(int indexChars)
        {
            var pages = Pages;
            if (pages.Count == 0) return "";
            var sb = new StringBuilder();
            sb.Append("# Project wiki\n");
            sb.Append($"The team keeps a wiki about this code in {Display} ({pages.Count} pages). Before you search the code for how something works, ")
              .Append("look in the wiki: wiki_search finds pages by words, wiki_read reads a page ([[name]] links name pages). ")
              .Append("Trust the code where the two disagree, and say so.\n");
            var index = pages.FirstOrDefault(p => p.Name.Equals("index", StringComparison.OrdinalIgnoreCase) && !p.RelativePath.Contains("/"))
                        ?? pages.FirstOrDefault(p => p.Name.Equals("index", StringComparison.OrdinalIgnoreCase));
            if (index is not null && indexChars > 0)
            {
                var body = FrontMatter.Replace(index.Text, "").Trim();
                if (body.Length > indexChars)
                {
                    var cut = body.LastIndexOf('\n', indexChars);
                    body = body.Substring(0, cut > indexChars / 2 ? cut : indexChars).TrimEnd() + "\n... (the rest: wiki_read index)";
                }

                sb.Append("Its index:\n").Append(body).Append('\n');
            }

            return sb.ToString();
        }

        /// <summary>Pages that match the words of <paramref name="query"/>, best first, with the lines that matched.</summary>
        public string Search(string query, int maxResults)
        {
            var terms = Terms.Matches(query.ToLowerInvariant()).Cast<Match>().Select(m => m.Value).Where(t => t.Length > 0).Distinct().ToList();
            if (terms.Count == 0) return "Give some words to search for.";
            var pages = Pages;
            var scored = new List<(WikiPage Page, int Score, List<string> Lines)>();
            foreach (var page in pages)
            {
                int score = 0, matched = 0;
                var name = page.Name.ToLowerInvariant();
                var title = page.Title.ToLowerInvariant();
                var text = page.Text.ToLowerInvariant();
                var lines = new List<string>();
                foreach (var term in terms)
                {
                    int termScore = 0;
                    if (name.Contains(term)) termScore += 6;
                    if (title.Contains(term)) termScore += 5;
                    if (page.Tags.Any(t => t.ToLowerInvariant().Contains(term))) termScore += 4;
                    int count = Count(text, term);
                    termScore += Math.Min(count, 8);
                    if (termScore > 0) matched++;
                    score += termScore;
                }

                if (matched == 0) continue;
                if (matched == terms.Count && terms.Count > 1) score += 10;
                // The two lines with the most of the words, in page order.
                lines.AddRange(FrontMatter.Replace(page.Text, "").Split('\n')
                    .Select((line, i) => (Line: line.Trim(), Index: i, Hits: terms.Count(t => line.ToLowerInvariant().Contains(t))))
                    .Where(l => l.Hits > 0 && l.Line.Length > 0)
                    .OrderByDescending(l => l.Hits).ThenBy(l => l.Index)
                    .Take(2)
                    .OrderBy(l => l.Index)
                    .Select(l => Shorten(l.Line, 200)));
                scored.Add((page, score, lines));
            }

            if (scored.Count == 0) return $"No wiki page mentions \"{query}\". Try other words (the wiki may use another language or other names), or wiki_read index.";
            var sb = new StringBuilder();
            foreach (var (page, _, lines) in scored.OrderByDescending(s => s.Score).ThenBy(s => s.Page.Name, StringComparer.OrdinalIgnoreCase).Take(Math.Max(1, maxResults)))
            {
                sb.Append("[[").Append(page.Name).Append("]] ").Append(page.RelativePath);
                if (!page.Title.Equals(page.Name, StringComparison.OrdinalIgnoreCase)) sb.Append(" - ").Append(page.Title);
                sb.Append('\n');
                foreach (var line in lines) sb.Append("  > ").Append(line).Append('\n');
            }

            if (scored.Count > maxResults) sb.Append($"({scored.Count} pages match; showing {maxResults}.)\n");
            return sb.Append("Read a page with wiki_read.").ToString();
        }

        /// <summary>
        /// A page by name ("[[page]]", "page", "folder/page.md" or its title), from <paramref name="offset"/>, with the pages that
        /// link to it. Null and <paramref name="error"/> when no page or several match.
        /// </summary>
        public string? Read(string reference, int offset, int maxChars, out string error)
        {
            error = "";
            var name = reference.Trim().Trim('[', ']').Trim();
            int bar = name.IndexOf('|');
            if (bar >= 0) name = name.Substring(0, bar);
            int hash = name.IndexOf('#');
            if (hash > 0) name = name.Substring(0, hash);
            name = name.Replace('\\', '/').Trim().TrimStart('/');
            if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 3);
            var pages = Pages;
            var bare = name.Contains("/") ? name.Substring(name.LastIndexOf('/') + 1) : name;

            var found = pages.Where(p => (p.RelativePath.Substring(0, p.RelativePath.Length - 3)).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count == 0) found = pages.Where(p => p.Name.Equals(bare, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count == 0) found = pages.Where(p => p.Title.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found.Count == 0) found = pages.Where(p => p.Name.IndexOf(bare, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (found.Count != 1)
            {
                var options = found.Count > 1 ? found : pages.Where(p => Terms.Matches(bare.ToLowerInvariant()).Cast<Match>().Any(t => p.Name.ToLowerInvariant().Contains(t.Value))).ToList();
                var list = string.Join(", ", options.Take(10).Select(p => "[[" + p.Name + "]]"));
                error = found.Count > 1
                    ? $"Several wiki pages match \"{reference}\": {list}. Name one exactly."
                    : $"No wiki page is called \"{reference}\"." + (list.Length > 0 ? $" Similar: {list}." : " Find pages with wiki_search.");
                return null;
            }

            var page = found[0];
            var text = page.Text;
            if (offset >= text.Length && text.Length > 0)
            {
                error = $"offset {offset} is past the end of [[{page.Name}]] ({text.Length} characters).";
                return null;
            }

            offset = Math.Max(0, offset);
            int length = Math.Min(Math.Max(2000, maxChars), text.Length - offset);
            var sb = new StringBuilder();
            sb.Append("[[").Append(page.Name).Append("]] ").Append(Display).Append('/').Append(page.RelativePath);
            sb.Append(offset == 0 && length == text.Length ? $" ({text.Length:N0} characters)\n" : $" (characters {offset:N0}-{offset + length:N0} of {text.Length:N0})\n");
            sb.Append(text, offset, length);
            if (offset + length < text.Length) sb.Append($"\n\nMore follows: call wiki_read with offset={offset + length}.");
            // A link names a page by its name or by its path in the wiki ([[debug/page]]).
            var path = page.RelativePath.Substring(0, page.RelativePath.Length - 3);
            var backlinks = pages
                .Where(p => p != page && p.Links.Any(l => l.Equals(page.Name, StringComparison.OrdinalIgnoreCase) || l.Replace('\\', '/').TrimStart('/').Equals(path, StringComparison.OrdinalIgnoreCase)))
                .Select(p => "[[" + p.Name + "]]").Take(15).ToList();
            if (backlinks.Count > 0) sb.Append("\n\nLinked from: ").Append(string.Join(", ", backlinks));
            return sb.ToString();
        }

        static int Count(string text, string term)
        {
            int count = 0;
            for (int i = text.IndexOf(term, StringComparison.Ordinal); i >= 0 && count < 100; i = text.IndexOf(term, i + term.Length, StringComparison.Ordinal)) count++;
            return count;
        }

        static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 3) + "...";
    }
}
