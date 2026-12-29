using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// "수량과 금액은 오른쪽 맞춤", and only the column 금액 is aligned. An 8B model did one of the two in three of six runs, and said that both are done. The request uses the texts
    /// that stand on the screen, and the window says which control has which text: so it can be looked up which one was left as it was.
    /// </summary>
    public static class AskedTogether
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        const int MaxFound = 2;

        // this.amountColumn.HeaderText = "금액";
        static readonly Regex Caption = new(@"\b(?<name>[A-Za-z_]\w*)\s*\.\s*(?<of>HeaderText|Text)\s*=\s*""(?<text>(?:[^""\\]|\\.)+)""", RegexOptions.CultureInvariant);

        // <Button x:Name="SaveButton" Content="저장" ... />
        static readonly Regex Tag = new(@"<(?<type>[A-Za-z_][\w.]*:?[\w.]*)\b(?:[^<>""]|""[^""]*"")*>", RegexOptions.CultureInvariant);
        static readonly Regex TagText = new(@"\s(?:Header|Content|Text)\s*=\s*""(?<text>[^""{]+)""", RegexOptions.CultureInvariant);
        static readonly Regex TagName = new(@"\s(?:x:)?Name\s*=\s*""(?<name>\w+)""", RegexOptions.CultureInvariant);

        // What stands between two of them: "저장 버튼과 닫기 버튼", "수량, 금액", "'Save' and 'Close'"
        static readonly Regex Joined = new(@"^['""’”\]」]?\s*(?:버튼|열|칸|컬럼|글자|메뉴|탭|buttons?|columns?|fields?|labels?)?\s*(?:,|·|/|&|과|와|이랑|랑|하고|및|and)\s*(?:and|및|그리고)?\s*(?:the\s+)?['""‘“\[「]?$", Options);

        // "수량과 금액은 그대로 두고"
        static readonly Regex Not = new(@"그대로|말고|않|마세요|말아|빼고|제외|\bnot\b|n't\b|\bwithout\b|\bkeep\b|\bunchanged\b|\bexcept\b|\bleave\b", Options);

        // Code that is about controls it does not name: all of them, or columns by a number that is not written there.
        static readonly Regex AboutAll = new(@"\bforeach\s*\([^)]*\b(?:Columns?|Controls?|Buttons?|Labels?)\b|\bOfType\s*<|\bColumns\s*\[\s*[a-z]\w*\s*\]|\bColumnIndex\s*(?:!=|[<>]|is\b)|\bcase\s+\d+\s*:|\bAutoResizeColumns?\b.*\d", RegexOptions.CultureInvariant);

        sealed class Item
        {
            public string Text = "", Name = "", Where = "";
            public bool IsTouched;
        }

        /// <summary>What the change does to one and not to the other, one line each; null when there is nothing to say.</summary>
        public static string? Missing(string request, IReadOnlyList<ChangedFile> files, ToolContext context)
        {
            var found = new List<string>();
            try
            {
                var changed = files.Where(f => f.Exists && !CodingAgent.IsTestFile(context.Display(f.Target))).ToList();
                foreach (var window in changed.Select(f => Window(f.Target)).OfType<string>().Distinct(PathUtil.Comparer))
                {
                    var items = window.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) ? OfXaml(window, changed, context) : OfForm(window, changed, context);
                    var once = items.GroupBy(i => i.Text, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).Select(g => g.First()).ToList();
                    if (once.Count < 2 || once.All(i => !i.IsTouched)) continue;
                    foreach (var sentence in Regex.Split(request, @"[\n!?]|\.(?=\s|$)").Where(s => !Not.IsMatch(s)))
                    {
                        foreach (var group in Together(sentence, once))
                        {
                            var left = group.Where(i => !i.IsTouched).ToList();
                            var done = group.Where(i => i.IsTouched).ToList();
                            if (left.Count == 0 || done.Count == 0) continue;
                            found.Add($"The request names {string.Join(", ", group.Select(i => i.Text))} together (\"{Short(sentence)}\"), and the change is only about {List(done)}: {List(left)} in {left[0].Where} " +
                                      $"{(left.Count == 1 ? "is" : "are")} as before. Do the same for {string.Join(" and ", left.Select(i => i.Name))}.");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null; // only a hint
            }

            return found.Count == 0 ? null : string.Join("\n", found.Distinct().Take(MaxFound));

            static string List(IEnumerable<Item> items) => string.Join(", ", items.Select(i => i.Name == i.Text ? i.Name : $"{i.Name} ({i.Text})"));
        }

        /// <summary>The texts of a sentence that are named together, each at least two.</summary>
        static IEnumerable<List<Item>> Together(string sentence, IReadOnlyList<Item> items)
        {
            var any = new Regex(@"(?<![\p{L}\p{Nd}])(?:" + string.Join("|", items.OrderByDescending(i => i.Text.Length).Select(i => Regex.Escape(i.Text))) + @")(?![A-Za-z\d])", Options);
            var group = new List<Item>();
            int end = 0;
            foreach (Match match in any.Matches(sentence))
            {
                if (group.Count > 0 && !Joined.IsMatch(sentence.Substring(end, match.Index - end)))
                {
                    if (group.Count > 1) yield return group;
                    group = new List<Item>();
                }

                var item = items.First(i => string.Equals(i.Text, match.Value, StringComparison.OrdinalIgnoreCase));
                if (!group.Contains(item)) group.Add(item);
                end = match.Index + match.Length;
            }

            if (group.Count > 1) yield return group;
        }

        /// <summary>The columns and controls of a window of Windows Forms. Empty when the window is new, or when the change is about controls it does not name.</summary>
        static IReadOnlyList<Item> OfForm(string window, IReadOnlyList<ChangedFile> changed, ToolContext context)
        {
            var designer = window + ".Designer.cs";
            var parts = changed.Where(f => PathUtil.Comparer.Equals(Window(f.Target), window)).ToList();
            if (!File.Exists(designer) || parts.Any(p => p.Original is null)) return Array.Empty<Item>();
            var added = Added(parts);
            if (added.Any(AboutAll.IsMatch)) return Array.Empty<Item>();
            var captions = Caption.Matches(TextFile.Read(designer).Text).Cast<Match>().ToList();
            var columns = captions.Where(m => m.Groups["of"].Value == "HeaderText").Select(m => m.Groups["name"].Value).ToList();
            return captions.Select(m => new Item
            {
                Text = Plain(m.Groups["text"].Value),
                Name = m.Groups["name"].Value,
                Where = context.Display(designer),
                IsTouched = added.Any(l => Regex.IsMatch(l, Uses(m.Groups["name"].Value, columns.IndexOf(m.Groups["name"].Value)), RegexOptions.CultureInvariant)),
            }).Where(i => i.Text.Length > 1).ToList();
        }

        static IReadOnlyList<Item> OfXaml(string window, IReadOnlyList<ChangedFile> changed, ToolContext context)
        {
            var file = changed.FirstOrDefault(f => PathUtil.Comparer.Equals(f.Target, window));
            var added = Added(changed.Where(f => PathUtil.Comparer.Equals(f.Target, window + ".cs")));
            if (file is null || file.Original is null || !File.Exists(file.Original) || added.Any(AboutAll.IsMatch)) return Array.Empty<Item>();
            var before = new HashSet<string>(Tag.Matches(TextFile.Read(file.Original).Text).Cast<Match>().Select(m => OneLine(m.Value)), StringComparer.Ordinal);
            var items = new List<Item>();
            foreach (Match tag in Tag.Matches(TextFile.Read(window).Text))
            {
                if (TagText.Match(tag.Value) is not { Success: true } text) continue;
                var name = TagName.Match(tag.Value) is { Success: true } named ? named.Groups["name"].Value : null;
                items.Add(new Item
                {
                    Text = Plain(text.Groups["text"].Value),
                    Name = name ?? $"<{tag.Groups["type"].Value} ... \"{text.Groups["text"].Value}\">",
                    Where = context.Display(window),
                    IsTouched = !before.Contains(OneLine(tag.Value)) || name is not null && added.Any(l => Regex.IsMatch(l, @"\b" + name + @"\b", RegexOptions.CultureInvariant)),
                });
            }

            return items.Where(i => i.Text.Length > 1).ToList();
        }

        /// <summary>A control by its name, and a column by its number too: Columns[2], Cells[2], ColumnIndex == 2.</summary>
        static string Uses(string name, int column) => @"\b" + name + @"\b" + (column < 0 ? "" : $@"|\b(?:Columns|Cells)\s*\[\s*{column}\s*\]|\bColumnIndex\s*==\s*{column}\b");

        /// <summary>The lines that the files have now and did not have before.</summary>
        static IReadOnlyList<string> Added(IEnumerable<ChangedFile> files) => files.SelectMany(f => Lines(f.Target).Except(Lines(f.Original))).ToList();

        static IEnumerable<string> Lines(string? path) => path is null || !File.Exists(path) ? Array.Empty<string>() : TextFile.Read(path).Text.Split('\n').Select(l => l.Trim());

        /// <summary>The XAML file, or the path of a window's C# files without their ends; null for other files.</summary>
        static string? Window(string path) =>
            path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) ? path
            : path.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase) ? null
            : path.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - ".Designer.cs".Length)
            : path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - 3) : null;

        /// <summary>"저장(&amp;S)" and "이름:" as a request writes them.</summary>
        static string Plain(string text) => Regex.Replace(text, @"\(&\w\)|&|_(?=\w)", "").Trim().TrimEnd(':', '.', '…').Trim();

        static string OneLine(string text) => Regex.Replace(text, @"\s+", " ");

        static string Short(string sentence) => sentence.Trim() is var s && s.Length <= 120 ? s : s.Substring(0, 117) + "...";
    }
}
