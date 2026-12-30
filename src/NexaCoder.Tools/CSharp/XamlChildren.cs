using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// A second element in a Window, a Border or another one that takes one. The build says "MC3089: ... already has a child", in a line that is often not the new one, and an
    /// 8B model did not find out in 20 steps where to put its message.
    /// </summary>
    static class XamlChildren
    {
        static readonly HashSet<string> TakeOne = new(StringComparer.Ordinal)
        {
            "Window", "UserControl", "Border", "ScrollViewer", "Viewbox", "GroupBox", "TabItem", "Expander", "Button", "RepeatButton", "ToggleButton", "CheckBox", "RadioButton",
            "Label", "ListBoxItem", "ListViewItem", "ContentControl", "Page",
        };

        static readonly HashSet<string> Panels = new(StringComparer.Ordinal) { "Grid", "DockPanel", "StackPanel", "WrapPanel", "Canvas", "UniformGrid" };

        /// <summary>These take only controls and throw at another object. A Window or a Button shows its name instead. Each was tried with WPF.</summary>
        static readonly HashSet<string> OnlyControls = new(Panels.Concat(new[] { "Border", "Viewbox" }), StringComparer.Ordinal);

        /// <summary>What belongs into resources or a property. As a child of a panel it throws when the window opens, and the build does not say so.</summary>
        static readonly HashSet<string> NoControls = new(StringComparer.Ordinal)
        {
            "Style", "DataTemplate", "ControlTemplate", "HierarchicalDataTemplate", "ItemsPanelTemplate", "SolidColorBrush", "LinearGradientBrush", "BooleanToVisibilityConverter", "CollectionViewSource",
        };

        /// <summary>The elements that have more in them than they take and that <paramref name="before"/> did not have so, as lines for the model; null when there are none.</summary>
        public static string? Find(string text, string? before)
        {
            var known = new HashSet<string>(before is null ? Array.Empty<string>() : TooMany(before).Select(Key), StringComparer.Ordinal);
            var found = TooMany(text).Where(e => !known.Contains(Key(e))).ToList();
            return found.Count == 0 ? null : string.Join("\n", found.Take(3).Select(Describe));
        }

        /// <summary>Styles, templates and brushes that stand between the controls: the element, the line and the text for the model.</summary>
        internal static IEnumerable<(string Key, int Line, string Text)> Misplaced(XElement root)
        {
            foreach (var element in root.Descendants().Where(e => IsWpf(e) && NoControls.Contains(e.Name.LocalName) && e.Parent is { } p && IsWpf(p) && OnlyControls.Contains(p.Name.LocalName)))
            {
                var name = element.Name.LocalName;
                yield return ($"misplaced {name} {element.Parent!.Name.LocalName}", LineOf(element),
                    $"<{name}> stands in the <{element.Parent.Name.LocalName}> like a control, and the window throws an exception when it opens. Move it into {ResourcesOf(root)}.");
            }
        }

        static string ResourcesOf(XElement root)
        {
            var place = root.Name.LocalName + ".Resources";
            return root.Elements().FirstOrDefault(e => e.Name.LocalName == place) is { } there ? $"the <{place}> of line {LineOf(there)}"
                : $"<{place}>...</{place}>, as the first element in the <{root.Name.LocalName}>";
        }

        static IEnumerable<XElement> TooMany(string text) =>
            XamlNames.Parse(text) is not { Root: { } root } ? Enumerable.Empty<XElement>() : root.DescendantsAndSelf().Where(e => IsWpf(e) && TakeOne.Contains(e.Name.LocalName) && Children(e).Skip(1).Any());

        static IEnumerable<XElement> Children(XElement element) => element.Elements().Where(c => c.Name.LocalName.IndexOf('.') < 0);

        static string Key(XElement element) => element.Name.LocalName + ": " + string.Join(" ", Children(element).Select(c => c.Name.LocalName));

        static string Describe(XElement element)
        {
            var name = element.Name.LocalName;
            var children = Children(element).ToList();
            var shown = string.Join(", ", children.Take(4).Select(c => $"<{c.Name.LocalName}> in line {LineOf(c)}"));
            var objects = children.Where(c => IsWpf(c) && NoControls.Contains(c.Name.LocalName)).ToList();
            var controls = children.Except(objects).ToList();
            var panel = controls.FirstOrDefault(c => IsWpf(c) && Panels.Contains(c.Name.LocalName));
            var others = Names(controls.Where(c => c != panel));
            var advice = objects.Count == 0 ? "" : $"Move {Names(objects)} into {ResourcesOf(element.AncestorsAndSelf().Last())}. ";
            if (controls.Count > 1)
            {
                advice += panel is null ? $"Put {(objects.Count == 0 ? "them" : others)} into one <StackPanel> or <Grid>, and that into the <{name}>."
                    : $"Move {others} into the <{panel.Name.LocalName}> of line {LineOf(panel)}, before its end tag. To show one on top of the other, put both into one new <Grid>.";
            }

            return $"  line {LineOf(element)}: <{name}> takes one element, and has {children.Count} in it: {shown} (error MC3089). {advice.TrimEnd()}";

            static string Names(IEnumerable<XElement> elements) => string.Join(" and ", elements.Select(c => $"<{c.Name.LocalName}>").Distinct(StringComparer.Ordinal).Take(3));
        }

        static bool IsWpf(XElement element) => element.Name.NamespaceName == XamlNames.Presentation;

        static int LineOf(XElement element) => ((IXmlLineInfo)element).LineNumber;
    }
}
