using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// "&lt;UserControl.DataContext&gt; &lt;!-- inherited from the window --&gt; &lt;/UserControl.DataContext&gt;": it is good XML, and the build stops at it. An 8B model wrote it into a new
    /// control and did not build for the next 30 steps.
    /// </summary>
    static class XamlEmpty
    {
        /// <summary>Properties that take one value. Resources, Triggers, CommandBindings and other lists may be empty. Each was tried with MSBuild.</summary>
        static readonly HashSet<string> Single = new(StringComparer.Ordinal)
        {
            "DataContext", "Style", "Template", "Content", "Background", "Foreground", "BorderBrush", "ToolTip", "ContextMenu", "RenderTransform", "Effect", "FontFamily", "Tag",
            "ItemContainerStyle", "ItemTemplate", "ItemsPanel", "ItemsSource", "Value",
        };

        /// <summary>The property elements without a value that <paramref name="before"/> did not have, as lines for the model; null when there are none.</summary>
        public static string? Find(string text, string? before)
        {
            var known = new HashSet<string>(before is null ? Array.Empty<string>() : Of(before).Select(e => e.Name.LocalName), StringComparer.Ordinal);
            var found = Of(text).Where(e => !known.Contains(e.Name.LocalName)).ToList();
            return found.Count == 0 ? null : string.Join("\n", found.Take(3).Select(e => $"  line {((IXmlLineInfo)e).LineNumber}: <{e.Name.LocalName}> has no value in it (error {(e.IsEmpty ? "MC3026" : "MC3063")}). " +
                (e.Name.LocalName.EndsWith(".DataContext", StringComparison.Ordinal) ? "Take the element out: without it a control has the DataContext of the window or control it is in." : "Take the element out, or write its value.")));
        }

        static IEnumerable<XElement> Of(string text) => XamlNames.Parse(text) is not { Root: { } root } ? Enumerable.Empty<XElement>() : root.Descendants()
            .Where(e => e.Name.NamespaceName == XamlNames.Presentation && e.Name.LocalName.IndexOf('.') is > 0 and var dot && Single.Contains(e.Name.LocalName.Substring(dot + 1)) && !e.HasElements && string.IsNullOrWhiteSpace(e.Value));
    }
}
