using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using NexaCoder.Core.Agent;

namespace NexaCoder.Tools.Screen
{
    /// <summary>
    /// A window as lines of text, one per control, for a model that sees no pictures: "[3] edit "Temp 3" = 303 #txtTemp3". The number is
    /// what the other tools name it by, the word after # its name in the program's code. What takes the most room goes first when it is too long.
    /// </summary>
    static class ScreenText
    {
        /// <param name="nodes">What nexacoder-screen.exe found.</param>
        public static string Window(JsonArray nodes, int maxTokens)
        {
            var text = "";
            foreach (var (ids, items) in new[] { (All: true, Items: 8), (All: false, Items: 4), (All: false, Items: 1) })
            {
                var lines = new Lines(ids, items);
                lines.Add(nodes, 0);
                text = lines.ToString();
                if (TokenEstimator.Estimate(text) <= maxTokens) return text;
            }

            // Still too long: as many lines as there is room for, and the parts that can be read on their own.
            var kept = new StringBuilder();
            var all = text.Split('\n');
            int count = 0, used = 0;
            foreach (var line in all)
            {
                used += TokenEstimator.Estimate(line);
                if (used > maxTokens) break;
                kept.Append(line).Append('\n');
                count++;
            }

            var parts = all.Skip(count).Where(l => l.EndsWith(":", StringComparison.Ordinal) && l.Contains("[")).Select(l => l.Trim().TrimEnd(':')).Take(12).ToList();
            return kept.ToString() + $"({all.Length - count} more lines. Read one part with \"part\": the number of a group" + (parts.Count > 0 ? ", such as " + string.Join(", ", parts) : "") + ".)";
        }

        /// <summary>
        /// The lines that are new or say something else than before, and what is gone; all of the window when most of it is different.
        /// Empty when nothing changed. A control keeps its number, so its line is the same when nothing about it changed.
        /// When only a part could be read (<paramref name="whole"/>), nothing is said to be gone.
        /// </summary>
        public static string Changes(JsonArray before, JsonArray after, int maxTokens, bool whole = true)
        {
            var old = new Dictionary<string, int>();
            foreach (var line in LinesOf(before)) old[line] = old.TryGetValue(line, out int times) ? times + 1 : 1;
            var now = LinesOf(after);
            var changed = new List<string>();
            foreach (var line in now)
            {
                if (old.TryGetValue(line, out int times) && times > 0) old[line] = times - 1;
                else changed.Add(line);
            }

            var there = Numbered(after);
            var gone = whole ? Numbered(before).Where(n => !there.ContainsKey(n.Key)).Select(n => n.Value).ToList() : new List<string>();
            if (changed.Count == 0 && gone.Count == 0) return "";
            if (changed.Count > 6 && changed.Count * 3 > now.Count * 2) return Window(after, maxTokens);
            var sb = new StringBuilder();
            int used = 0, shown = 0;
            foreach (var line in changed)
            {
                used += TokenEstimator.Estimate(line);
                if (used > maxTokens) break;
                sb.Append(line).Append('\n');
                shown++;
            }

            if (shown < changed.Count) sb.Append($"({changed.Count - shown} more lines are different: read the window.)\n");
            const int most = 8;
            if (gone.Count > 0) sb.Append("No longer there: " + string.Join(", ", gone.Take(most)) + (gone.Count > most ? $" and {gone.Count - most} more" : ""));
            return sb.ToString().TrimEnd('\n');

            static List<string> LinesOf(JsonArray nodes)
            {
                var lines = new Lines(true, 8);
                lines.Add(nodes, 0);
                return lines.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            }
        }

        /// <summary>How many controls of a reading have a number.</summary>
        public static int Controls(JsonArray nodes) => Numbered(nodes).Count;

        static Dictionary<int, string> Numbered(JsonArray nodes)
        {
            var found = new Dictionary<int, string>();
            Add(nodes);
            return found;

            void Add(JsonArray all)
            {
                foreach (var node in all.OfType<JsonObject>())
                {
                    var name = (string?)node["name"] is { Length: > 0 } said ? $" \"{said}\"" : (string?)node["id"] is { Length: > 0 } id ? " #" + id : "";
                    if ((int?)node["n"] is int number) found[number] = $"[{number}]{name}";
                    if (node["in"] is JsonArray inside) Add(inside);
                }
            }
        }

        /// <summary>Whether the window has a control of this kind and name.</summary>
        public static bool Has(JsonArray nodes, string kind, string name) => nodes.OfType<JsonObject>()
            .Any(n => ((string?)n["kind"] == kind && (string?)n["name"] == name) || (n["in"] is JsonArray inside && Has(inside, kind, name)));

        public static string Table(JsonObject table, int maxTokens)
        {
            int total = (int?)table["total"] ?? 0, offset = (int?)table["offset"] ?? 1;
            if (total == 0) return "It has no rows that Windows gives.";
            var rows = (table["rows"] as JsonArray ?? new JsonArray()).OfType<JsonArray>().Select(Row).ToList();
            if (rows.Count == 0) return $"Row {offset} is past the end: it has {total} rows.";
            var sb = new StringBuilder();
            var columns = table["columns"] is JsonArray { Count: > 0 } names ? Row(names) + "\n" : "";
            int used = TokenEstimator.Estimate(columns), shown = 0;
            foreach (var row in rows)
            {
                used += TokenEstimator.Estimate(row);
                if (used > maxTokens && shown > 0) break;
                sb.Append(row).Append('\n');
                shown++;
            }

            int last = offset + shown - 1;
            var of = ((bool?)table["about"] ?? false ? "about " : "") + total;
            return (shown == 1 ? $"Row {offset} of {of}:\n" : $"Rows {offset}-{last} of {of}:\n") + columns + sb + (last < total ? $"More follow: offset={last + 1}." : "The end.");

            static string Row(JsonArray cells) => string.Join(" | ", cells.Select(c => ((string?)c ?? "").Replace("|", "/")));
        }

        sealed class Lines
        {
            readonly StringBuilder _text = new();
            readonly bool _ids;
            readonly int _items;

            public Lines(bool ids, int items)
            {
                _ids = ids;
                _items = items;
            }

            public override string ToString() => _text.ToString().TrimEnd('\n');

            /// <param name="under">The name of the group they are in, which WPF gives as a text inside of it once more.</param>
            public void Add(JsonArray nodes, int depth, string under = "")
            {
                var all = nodes.OfType<JsonObject>().Where(n => under.Length == 0 || Text(n, "kind") != "text" || Text(n, "name") != under).ToList();
                for (int i = 0; i < all.Count; i++)
                {
                    var node = all[i];
                    var kind = Text(node, "kind");
                    if (kind is "tabitem" or "text")
                    {
                        // Tabs and texts next to each other share a line.
                        var same = all.Skip(i).TakeWhile(n => Text(n, "kind") == kind && (kind == "tabitem" || n == node || Id(n).Length == 0)).ToList();
                        if (kind == "text" && Id(node).Length > 0) same = new List<JsonObject> { node };
                        i += same.Count - 1;
                        var words = same.Select((n, at) => (Node: n, Next: at + 1 < same.Count ? same[at + 1] : i + 1 < all.Count ? all[i + 1] : null))
                            .Where(p => kind == "tabitem" || (Text(p.Node, "name").Length > 0 && !IsLabelOf(p.Node, p.Next)))
                            .Select(p => kind == "tabitem" ? Number(p.Node) + Quoted(p.Node) + (Is(p.Node, "selected") ? " (open)" : "") : Quoted(p.Node) + Id(p.Node)).ToList();
                        if (words.Count > 0) Line(depth, (kind == "tabitem" ? "tabs: " : "text ") + string.Join(" | ", words));

                        // WPF has what a tab shows inside of the tab, Windows Forms next to it.
                        foreach (var tab in same) if (tab["in"] is JsonArray page) Add(page, depth + 1, Text(tab, "name"));
                        continue;
                    }

                    Control(node, kind, depth);
                }
            }

            /// <summary>The text in front of a field is mostly its name too, and says nothing new then.</summary>
            static bool IsLabelOf(JsonObject text, JsonObject? next) => next is not null && Text(next, "kind") != "text" && Text(text, "name").TrimEnd(':', ' ') == Text(next, "name").TrimEnd(':', ' ') && Id(text).Length == 0;

            void Control(JsonObject node, string kind, int depth)
            {
                var inside = node["in"] as JsonArray;
                var state = (Is(node, "off") ? " (disabled)" : "") + (Is(node, "selected") && kind is not ("listitem" or "dataitem" or "treeitem") ? " (chosen)" : "");
                switch (kind)
                {
                    case "list":
                    case "table":
                    case "datagrid":
                        int rows = (int?)node["rows"] ?? 0, columns = (int?)node["columns"] ?? 0;
                        var shown = (inside ?? new JsonArray()).OfType<JsonObject>().Take(_items).ToList();
                        Line(depth, $"{Number(node)}{(kind == "list" ? "list" : "table")}{Name(node)}{state}: {(Is(node, "about") ? "about " : "")}{rows} row{(rows == 1 ? "" : "s")}{(columns > 1 ? $", {columns} columns" : "")}" + (rows > shown.Count ? ", screen_table reads them" : ""));
                        foreach (var item in shown) Line(depth + 1, Item(item));
                        return;
                    case "tree":
                        Line(depth, $"{Number(node)}tree{Name(node)}{state}:" + (inside is null || inside.Count == 0 ? " Windows gives no items" : ""));
                        if (inside is not null) Tree(inside, depth + 1);
                        if (Is(node, "more")) Line(depth + 1, "... more, screen_table reads them");
                        return;
                }

                if (Is(node, "drawn"))
                {
                    // Its texts as they stand: those beside each other in one line.
                    var rows = (inside ?? new JsonArray()).OfType<JsonObject>().GroupBy(t => (int?)t["row"] ?? 0).ToList();
                    Line(depth, $"area{Name(node)}: drawn by the program itself" + (rows.Count > 0 ? ", its texts are read from the picture and can have wrong letters:"
                        : Text(node, "unread") is { Length: > 0 } why ? $". {why}" : inside is null ? ", Windows gives no text for it; screen_look reads its picture" : ", without a text in its picture"));
                    foreach (var row in rows) Line(depth + 1, string.Join(" | ", row.Select(t => Number(t) + $"\"{Text(t, "name")}\"" + (Is(t, "unsure") ? " (unsure)" : ""))));
                    return;
                }

                if (inside is null || inside.Count == 0)
                {
                    if (Is(node, "secret")) Line(depth, $"{Number(node)}password field{Name(node)}{state}: its content is never read");
                    else if (node["n"] is not null || Text(node, "value").Length > 0) Line(depth, $"{Number(node)}{Word(kind)}{Name(node)}{(node["checked"] is not null ? " " + Text(node, "checked") : "")}{(node["value"] is not null ? " = " + Text(node, "value") : kind == "edit" ? " (empty)" : "")}{state}");
                    else if (Text(node, "name").Length > 0) Line(depth, Word(kind) + Name(node));
                    return;
                }

                // A group without a name says nothing: its controls stand where it stands.
                if (Text(node, "name").Length == 0 && Text(node, "id").Length == 0)
                {
                    Add(inside, depth);
                    return;
                }

                Line(depth, $"{Number(node)}{Word(kind)}{Name(node)}{state}:");
                Add(inside, depth + 1, Text(node, "name"));
            }

            void Tree(JsonArray items, int depth)
            {
                foreach (var item in items.OfType<JsonObject>())
                {
                    Line(depth, Item(item) + (Is(item, "closed") ? " (closed, has more)" : ""));
                    if (item["in"] is JsonArray below) Tree(below, depth + 1);
                }
            }

            static string Item(JsonObject item) => Number(item) + (Text(item, "name") is { Length: > 0 } name ? name : "(no text)") + (item["checked"] is not null ? " " + Text(item, "checked") : "") + (Is(item, "selected") ? " (chosen)" : "");

            void Line(int depth, string text) => _text.Append(' ', Math.Min(depth, 12) * 2).Append(text).Append('\n');

            string Name(JsonObject node)
            {
                var name = Text(node, "name").Length > 0 ? " " + Quoted(node) : "";
                return _ids || name.Length == 0 ? name + Id(node) : name;
            }

            static string Word(string kind) => kind switch { "radiobutton" => "option", "splitbutton" => "button", "menuitem" => "menu", "hyperlink" => "link", "spinner" => "number", "document" => "text field", "custom" => "group", _ => kind };

            static string Number(JsonObject node) => node["n"] is { } n ? $"[{(int)n}] " : "";

            static string Quoted(JsonObject node) => "\"" + Text(node, "name").Replace("\"", "'") + "\"";

            static string Id(JsonObject node) => Text(node, "id") is { Length: > 0 } id ? " #" + id : "";

            static bool Is(JsonObject node, string what) => (bool?)node[what] == true;

            static string Text(JsonObject node, string what) => (string?)node[what] ?? "";
        }
    }
}
