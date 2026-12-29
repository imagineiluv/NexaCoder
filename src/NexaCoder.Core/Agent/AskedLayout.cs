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
    /// Sizes and places that a request asks for and a change does not make, where that is certain from the names of the properties. An 8B model anchored every control when a table had to
    /// grow with its window, the table to Top | Left, with which nothing grows; and it set Padding for the space between buttons and MinWidth for the same width.
    /// </summary>
    public static class AskedLayout
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        static readonly Regex OfWindow = new(@"창|폼|화면|\bwindow|\bform\b|Form\b|Window\b", Options);
        static readonly Regex Resized = new(@"키우|키워|크기|늘리|늘려|최대화|\bresiz|\bmaximi[sz]|\benlarg|\blarger\b|\bbigger\b", Options);
        static readonly Regex Grows = new(@"커지|커져|늘어나|채우|채워|\bgrows?\b|\bstretch|\bexpand|\bfills?\b", Options);

        static readonly Regex Anchor = new(@"\bAnchor\s*=\s*(?<sides>[^;{}]+)", RegexOptions.CultureInvariant);
        static readonly Regex Other = new(@"\bDockStyle\.(?!None)|\bTableLayoutPanel\b|\bSplitContainer\b|\bResize\b|\bSizeChanged\b|\bOnResize\b|\bOnSizeChanged\b|\bOnLayout\b", RegexOptions.CultureInvariant);

        static readonly Regex Gap = new(@"간격|\bspacing\b|\bgaps?\b|\bspace between\b", Options);
        static readonly Regex Same = new(@"같|똑같|동일|\bsame\b|\bequal", Options);
        static readonly Regex Wide = new(@"크기|너비|폭|\bsizes?\b|\bwidths?\b|\blarge\b", Options);
        static readonly Regex High = new(@"크기|높이|\bsizes?\b|\bheights?\b|\blarge\b", Options);

        /// <summary>What the change does not do, one line each; null when there is nothing to say.</summary>
        public static string? Missing(string request, IReadOnlyList<ChangedFile> files, ToolContext context)
        {
            var found = new List<string>();
            try
            {
                var changed = files.Where(f => f.Exists && !CodingAgent.IsTestFile(context.Display(f.Target))).ToList();
                var sentences = Regex.Split(request, @"[\n!?]|\.(?=\s|$)");
                if (sentences.Any(s => OfWindow.IsMatch(s) && Resized.IsMatch(s) && Grows.IsMatch(s)) && StaysSmall(changed, context) is { } stays) found.Add(stays);

                var xaml = changed.Where(f => f.Target.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)).ToList();
                if (xaml.Count > 0)
                {
                    var added = xaml.SelectMany(f => Lines(f.Target).Except(Lines(f.Original))).ToList();
                    var gone = xaml.SelectMany(f => Lines(f.Original).Except(Lines(f.Target))).ToList();
                    if (sentences.Any(Gap.IsMatch) && !Sets(added, "Margin") && !Sets(added, "ColumnDefinition") && !Sets(added, "RowDefinition"))
                    {
                        if (Sets(added, "Padding")) found.Add("The request speaks of the space between controls, and the change sets Padding: that is the space inside of a control, around its text. The space between two controls is Margin.");
                        else if (Sets(gone, "Margin")) found.Add("The request speaks of the space between controls, and the change takes Margin out and sets none: they touch each other now. The space between two controls is Margin.");
                    }

                    var least = new[] { ("Width", Wide), ("Height", High) }.Where(d => sentences.Any(s => Same.IsMatch(s) && d.Item2.IsMatch(s)) && Sets(added, "Min" + d.Item1) && !Sets(added, d.Item1)).Select(d => d.Item1).ToList();
                    if (least.Count > 0)
                    {
                        found.Add($"The request wants the same size, and the change sets {string.Join(" and ", least.Select(d => "Min" + d))}: a control with a longer text still gets larger than the others. Set {string.Join(" and ", least)}.");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null; // only a hint
            }

            return found.Count == 0 ? null : string.Join("\n", found);
        }

        /// <summary>A window of Windows Forms was changed, and none of its controls gets larger with it.</summary>
        static string? StaysSmall(IReadOnlyList<ChangedFile> files, ToolContext context)
        {
            var windows = files.Where(f => f.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).Select(f => (Path: f.Target, Text: TextFile.Read(f.Target).Text)).Where(f => Anchor.IsMatch(f.Text)).ToList();
            if (windows.Count == 0 || windows.Any(w => Other.IsMatch(w.Text) || Anchor.Matches(w.Text).Cast<Match>().Any(a => Both(a.Groups["sides"].Value)))) return null;
            var (path, text) = windows[0];
            var first = Anchor.Match(text);
            var line = text.Take(first.Index).Count(c => c == '\n') + 1;
            return $"The request wants something to grow with the window, and nothing does: every Anchor in {context.Display(path)} (the first is in line {line}) holds a control at one side, so it keeps its size. " +
                   "A control grows when it is anchored to two opposite sides: Anchor = Top | Bottom | Left | Right for both directions, Left | Right for the width.";
        }

        static bool Both(string sides) => Has(sides, "Left") && Has(sides, "Right") || Has(sides, "Top") && Has(sides, "Bottom") || !sides.Contains("AnchorStyles.");

        static bool Has(string sides, string side) => Regex.IsMatch(sides, @"\b" + side + @"\b", RegexOptions.CultureInvariant);

        /// <summary>Margin="8" or &lt;Setter Property="Margin" ...; MinWidth is not Width.</summary>
        static bool Sets(IEnumerable<string> lines, string property) => lines.Any(l => Regex.IsMatch(l, @"(?<![A-Za-z])" + property + @"\b", RegexOptions.CultureInvariant));

        static IReadOnlyList<string> Lines(string? path) => path is null || !File.Exists(path) ? Array.Empty<string>() : TextFile.Read(path).Text.Split('\n').Select(l => l.Trim()).ToList();
    }
}
