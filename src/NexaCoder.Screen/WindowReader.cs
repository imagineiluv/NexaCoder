using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.Core.Identifiers;
using FlaUI.UIA3;

namespace NexaCoder.Screen
{
    /// <summary>
    /// The controls of a window as a small tree, through UI Automation. The window is read container by container and never into a table:
    /// a grid of 200 rows is more than a thousand elements and takes seconds. What can be worked or read on its own gets a number.
    /// </summary>
    sealed class WindowReader : IDisposable
    {
        const int MaxNodes = 1500;
        const int MaxDepth = 40;
        const int MaxItems = 8;       // of a list; the rest is read as a table
        const int MaxTreeItems = 40;
        const int MaxValue = 300;     // characters of a value in the overview
        const int MaxText = 20_000;   // characters of one text that is read on its own
        const int MaxColumns = 40;
        const int CountTime = 1500;   // milliseconds to count the rows of a list that does not say how many it has

        /// <summary>WPF names an item after its class when the program gives it no name: "Shop.ViewModels.OrderItem" says nothing.</summary>
        static readonly Regex TypeName = new(@"^[A-Za-z_]\w*(\.[A-Za-z_]\w*)+(\s*[,{+].*)?$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

        readonly UIA3Automation _automation = new() { ConnectionTimeout = TimeSpan.FromSeconds(5), TransactionTimeout = TimeSpan.FromSeconds(10) };
        readonly Dictionary<long, Numbers> _numbers = new();
        readonly CacheRequest _properties;
        readonly CacheRequest _kinds;
        readonly Stopwatch _clock = new();
        TimeSpan _limit;
        int _nodes;
        bool _cut;
        IntPtr _window;
        HashSet<string>? _labels;

        public WindowReader()
        {
            // Else filling in a field takes the keyboard away from the user.
            if (_automation.NativeAutomation is Interop.UIAutomationClient.IUIAutomation2 settings) settings.AutoSetFocus = 0;
            var known = _automation.PropertyLibrary;
            _properties = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            foreach (var property in new[]
            {
                known.Element.Name, known.Element.ControlType, known.Element.AutomationId, known.Element.IsEnabled, known.Element.IsPassword, known.Element.BoundingRectangle,
                known.Element.FrameworkId, known.Value.Value, known.Toggle.ToggleState, known.SelectionItem.IsSelected, known.ExpandCollapse.ExpandCollapseState, known.Grid.RowCount, known.Grid.ColumnCount, known.RangeValue.Value,
                known.Element.RuntimeId,
            }) _properties.Add(property);
            _kinds = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
            _kinds.Add(known.Element.ControlType);
            _kinds.Add(known.Element.Name);
        }

        public void Dispose() => _automation.Dispose();

        /// <summary>The whole window, or the part with this number of the last reading.</summary>
        /// <param name="again">Only to find a control: what the last look found stays.</param>
        public JsonNode Read(IntPtr handle, int? part, int seconds, bool again = false)
        {
            Begin(seconds);
            _window = handle;
            _labels = null;
            var top = part is int number ? Numbered(handle, number) : Window(handle);
            if (!_numbers.TryGetValue(handle.ToInt64(), out var numbers)) _numbers[handle.ToInt64()] = numbers = new Numbers();
            if (part is null && !again)
            {
                numbers.Drawn.Clear();
                numbers.Spots.Clear();
            }

            var answer = new JsonObject();
            var kind = KindOf(top);
            if (part is not null && kind is ControlType.Edit or ControlType.Document or ControlType.Text)
            {
                bool secret = Get(top, _automation.PropertyLibrary.Element.IsPassword, false);
                answer["text"] = secret ? null : WholeText(top);
                if (secret) answer["secret"] = true;
                return answer;
            }

            if (part is not null && HasRows(kind)) throw new ScreenException($"Number {part} is a table or a list: screen_table reads its rows.");
            var nodes = Children(top, kind, numbers, 0);
            if (part is not null && nodes.Count == 0) nodes.Add(Described(top));
            answer["nodes"] = nodes;
            if (part is null && WindowList.DialogOf(handle) is { } dialog) answer["dialog"] = dialog;
            if (_cut) answer["cut"] = true;
            return answer;
        }

        /// <summary>Rows of a table, list or tree with the number of the last reading.</summary>
        public JsonNode Table(IntPtr handle, int number, int offset, int limit, int seconds)
        {
            Begin(seconds);
            var element = Numbered(handle, number);
            offset = Math.Max(1, offset);
            var grid = MayAskForCells(element) ? element.Patterns.Grid.PatternOrDefault : null;
            return (grid is null ? null : FromGrid(element, grid, offset, limit)) ?? FromRows(element, offset, limit);
        }

        internal void Begin(int seconds)
        {
            _limit = TimeSpan.FromSeconds(Math.Max(1, seconds));
            _automation.TransactionTimeout = TimeSpan.FromSeconds(Math.Min(10, Math.Max(1, seconds))); // of one call into the other program
            _clock.Restart();
            _nodes = 0;
            _cut = false;
        }

        AutomationElement Window(IntPtr handle)
        {
            if (!WindowList.IsWindow(handle)) throw new ScreenException("The window is not there any more.");
            if (WindowList.Describe(handle) is null) throw new ScreenException("This window cannot be read.");
            if (WindowList.IsHungAppWindow(handle)) throw new ScreenException("The program of this window does not respond at the moment.");
            return _automation.FromHandle(handle) ?? throw new ScreenException("Windows gives no controls for this window.");
        }

        internal AutomationElement Numbered(IntPtr handle, int number)
        {
            Window(handle);
            if (!_numbers.TryGetValue(handle.ToInt64(), out var numbers)) throw new ScreenException("Read the window first: the numbers come from there.");
            if (number < 1 || number > numbers.Elements.Count) throw new ScreenException($"There is no number {number} in this window (1 to {numbers.Elements.Count}).");
            if (numbers.Elements[number - 1] is not { } element)
                throw new ScreenException(numbers.Spots.ContainsKey(number) ? $"Number {number} is a text that the window draws itself: it can only be pressed." : $"Number {number} is not there any more: the window has changed. Look at it again.");
            if (!element.IsAvailable) throw new ScreenException($"Number {number} is not there any more: the window has changed. Read it again.");
            return element;
        }

        /// <summary>The controls of a window that were given a number.</summary>
        sealed class Numbers
        {
            public List<AutomationElement?> Elements { get; } = new(); // null: the number of a drawn text
            public Dictionary<string, int> Known { get; } = new();
            public Dictionary<int, (string Said, string Label)> Labels { get; } = new(); // fields that Windows gives another name than what stands beside them
            public Dictionary<int, Spot> Spots { get; } = new(); // the drawn texts that the last look found
            public List<(JsonObject Node, System.Drawing.Rectangle Place)> Drawn { get; } = new(); // what the program draws itself, in the last reading
        }

        internal List<(JsonObject Node, System.Drawing.Rectangle Place)> Drawn(IntPtr handle) => _numbers.TryGetValue(handle.ToInt64(), out var numbers) ? numbers.Drawn.ToList() : new();

        internal bool HasSpots(IntPtr handle) => _numbers.TryGetValue(handle.ToInt64(), out var numbers) && numbers.Spots.Count > 0;

        internal int NumberOf(IntPtr handle, Spot spot)
        {
            var numbers = _numbers[handle.ToInt64()];
            var id = $"{spot.Text}@{(spot.Place.X + spot.Place.Width / 2) / 24},{(spot.Place.Y + spot.Place.Height / 2) / 24}";
            if (!numbers.Known.TryGetValue(id, out int number))
            {
                numbers.Elements.Add(null);
                numbers.Known[id] = number = numbers.Elements.Count;
            }

            numbers.Spots[number] = spot;
            return number;
        }

        internal Spot? SpotOf(IntPtr handle, int number) => _numbers.TryGetValue(handle.ToInt64(), out var numbers) && numbers.Spots.TryGetValue(number, out var spot) ? spot : null;

        /// <summary>Where these numbers are, for a picture.</summary>
        internal IEnumerable<(int Number, System.Drawing.Rectangle Place)> Marks(IntPtr handle, HashSet<int> shown)
        {
            var numbers = _numbers[handle.ToInt64()];
            for (int i = 0; i < numbers.Elements.Count; i++)
            {
                if (!shown.Contains(i + 1)) continue;
                if (numbers.Elements[i] is not { } element)
                {
                    if (numbers.Spots.TryGetValue(i + 1, out var spot)) yield return (i + 1, spot.Place);
                }
                else if (IsWorked(KindOf(element)) && !Get(element, _automation.PropertyLibrary.Element.IsOffscreen, false))
                {
                    yield return (i + 1, Get(element, _automation.PropertyLibrary.Element.BoundingRectangle, System.Drawing.Rectangle.Empty));
                }
            }
        }

        internal IEnumerable<System.Drawing.Rectangle> Secrets(IntPtr handle) => _numbers.TryGetValue(handle.ToInt64(), out var numbers)
            ? numbers.Elements.Where(e => e is not null && Get(e, _automation.PropertyLibrary.Element.IsPassword, false)).Select(e => Get(e!, _automation.PropertyLibrary.Element.BoundingRectangle, System.Drawing.Rectangle.Empty)).ToList()
            : new List<System.Drawing.Rectangle>();

        /// <summary>A control keeps its number for as long as it is there: a second reading then shows what changed, and earlier numbers still hold.</summary>
        /// <param name="place">Where it stands, for one that Windows gives no lasting id: the tabs of Windows Forms.</param>
        int NumberOf(AutomationElement element, Numbers numbers, string place = "")
        {
            var id = place.Length > 0 ? place : string.Join(".", Get(element, _automation.PropertyLibrary.Element.RuntimeId, Array.Empty<int>()));
            if (id.Length > 0 && numbers.Known.TryGetValue(id, out int known))
            {
                numbers.Elements[known - 1] = element;
                return known;
            }

            numbers.Elements.Add(element);
            if (id.Length > 0) numbers.Known[id] = numbers.Elements.Count;
            return numbers.Elements.Count;
        }

        T Get<T>(AutomationElement element, PropertyId property, T otherwise)
        {
            try
            {
                if (!element.FrameworkAutomationElement.TryGetPropertyValue(property, out var value)) return otherwise;
                if (value is T known) return known;
                return value is int number && typeof(T).IsEnum ? (T)Enum.ToObject(typeof(T), number) : otherwise; // states come as numbers
            }
            catch (Exception ex) when (IsGone(ex))
            {
                return otherwise;
            }
        }

        /// <summary>A control that went away, or does not do what it says, while the window is read: the rest is still worth reading.</summary>
        internal static bool IsGone(Exception ex) =>
            ex is COMException or PropertyNotSupportedException or PropertyNotCachedException or ElementNotAvailableException or PatternNotSupportedException or UnauthorizedAccessException or InvalidCastException or TimeoutException or InvalidOperationException;

        /// <summary>The program was too busy to answer: that says nothing about the control.</summary>
        internal static bool IsLate(Exception ex) => ex is TimeoutException || ex.HResult == unchecked((int)0x80131505); // UIA_E_TIMEOUT

        AutomationElement[] ChildrenOf(AutomationElement element)
        {
            try
            {
                return element.FindAllChildren();
            }
            catch (Exception ex) when (IsGone(ex))
            {
                if (IsLate(ex)) _cut = true; // it may well have some
                return Array.Empty<AutomationElement>();
            }
        }

        bool Enough()
        {
            if (_nodes < MaxNodes && _clock.Elapsed < _limit) return false;
            return _cut = true;
        }

        JsonArray Children(AutomationElement parent, ControlType of, Numbers numbers, int depth)
        {
            var nodes = new JsonArray();
            if (depth > MaxDepth || Enough()) return nodes;
            var found = new List<(AutomationElement Element, JsonObject Node, ControlType Kind)>();
            using (_properties.Activate())
            {
                foreach (var child in ChildrenOf(parent))
                {
                    if (Enough()) break;
                    var kind = KindOf(child);
                    if (kind is ControlType.ScrollBar or ControlType.TitleBar or ControlType.Thumb or ControlType.Separator or ControlType.Header) continue;
                    _nodes++;
                    found.Add((child, Describe(child, kind), kind));
                }
            }

            if (Get(parent, _automation.PropertyLibrary.Element.FrameworkId, "") is "WinForm" or "Win32" || found.Any(f => Get(f.Element, _automation.PropertyLibrary.Element.FrameworkId, "") is "WinForm")) Label(found, numbers);
            var tabs = string.Join(".", Get(parent, _automation.PropertyLibrary.Element.RuntimeId, Array.Empty<int>()));
            int tabsSeen = 0;

            // Windows Forms gives the page of a tab first and the tabs after it.
            foreach (var (element, node, kind) in of == ControlType.Tab ? found.OrderBy(f => f.Kind == ControlType.TabItem ? 0 : 1) : found.AsEnumerable())
            {
                if (IsWorked(kind) || HasRows(kind))
                {
                    node["n"] = NumberOf(element, numbers, kind == ControlType.TabItem && tabs.Length > 0 ? $"{tabs}/{tabsSeen++}/{(string?)node["name"]}" : "");
                }

                if (HasRows(kind)) Rows(element, node, kind, numbers, depth);
                else if (kind is ControlType.Button or ControlType.SplitButton or ControlType.ListItem or ControlType.DataItem or ControlType.Hyperlink or ControlType.CheckBox or ControlType.RadioButton or ControlType.MenuItem)
                {
                    if (((string?)node["name"] ?? "").Length == 0 && Texts(element) is { Length: > 0 } inside) node["name"] = inside;
                }
                else if (kind is not (ControlType.Text or ControlType.Edit or ControlType.ComboBox or ControlType.Document or ControlType.Image or ControlType.ProgressBar or ControlType.Slider or ControlType.Spinner))
                {
                    // Its number comes before those inside of it, so it can be read on its own when the window is too long.
                    int number = 0;
                    if (node["n"] is null && (node["name"] is not null || node["id"] is not null))
                    {
                        number = NumberOf(element, numbers);
                    }

                    var inside = Children(element, kind, numbers, depth + 1);
                    if (inside.Count > 0)
                    {
                        node["in"] = inside;
                        if (number > 0 && node["n"] is null) node["n"] = number;
                    }
                    else if (kind is ControlType.Pane or ControlType.Custom or ControlType.Group && node["drawn"] is null && IsLarge(element))
                    {
                        node["drawn"] = true;
                        if (numbers.Drawn.All(d => (string?)d.Node["id"] is not { } drawn || drawn != (string?)node["id"])) numbers.Drawn.Add((node, Get(element, _automation.PropertyLibrary.Element.BoundingRectangle, System.Drawing.Rectangle.Empty)));
                    }
                }

                if (kind == ControlType.Spinner && node["value"] is null && Children(element, kind, new Numbers(), depth + 1).OfType<JsonObject>().Select(c => (string?)c["value"]).FirstOrDefault(v => v is not null) is { } spun) node["value"] = spun;
                nodes.Add(node);
            }

            return nodes;
        }

        /// <summary>
        /// Windows calls a field after the label that was made just before it. In a window whose labels were made first, that is the last
        /// of them, whatever it stands beside, also one of another page. The label to the left of a field, or else right above it, is its
        /// name then.
        /// </summary>
        void Label(List<(AutomationElement Element, JsonObject Node, ControlType Kind)> found, Numbers numbers)
        {
            var places = found.Select(f => Get(f.Element, _automation.PropertyLibrary.Element.BoundingRectangle, System.Drawing.Rectangle.Empty)).ToList();
            bool IsText(int i) => found[i].Kind == ControlType.Text && ((string?)found[i].Node["name"] ?? "").Length > 0 && places[i].Width > 0;
            static bool IsField(ControlType kind) => kind is ControlType.Edit or ControlType.ComboBox or ControlType.Spinner or ControlType.Slider;
            static bool Beside(System.Drawing.Rectangle a, System.Drawing.Rectangle b) => Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top) > Math.Min(a.Height, b.Height) / 2;
            var texts = Enumerable.Range(0, found.Count).Where(IsText).ToList();
            var used = new HashSet<int>();
            for (int i = 0; i < found.Count; i++)
            {
                var (element, node, kind) = found[i];
                var field = places[i];
                if (!(IsField(kind) || HasRows(kind)) || field.Width <= 0) continue;
                var said = Clean(Get(element, _automation.PropertyLibrary.Element.Name, ""));
                if (said.Length > 0 ? !Labels().Contains(said) && node["name"] is not null : HasRows(kind)) continue; // the program gave it

                // Not across another control, and not a unit that belongs to the field before it.
                int? left = texts.Where(t => Beside(places[t], field) && places[t].Right <= field.Left + 4)
                    .OrderByDescending(t => places[t].Right).Select(t => (int?)t).FirstOrDefault();
                if (left is int l && Enumerable.Range(0, found.Count).Where(o => o != l && o != i && !IsText(o) && places[o].Width > 0 && Beside(places[o], field) && places[o].Left < field.Left && places[o].Right <= field.Left + 4)
                        .Any(o => places[o].Left >= places[l].Left || places[l].Left - places[o].Right < field.Left - places[l].Right)) left = null;
                int? above = texts.Where(t => places[t].Bottom <= field.Top + 4 && field.Top - places[t].Bottom <= Math.Max(16, field.Height) && places[t].Left < field.Right && places[t].Right > field.Left)
                    .Where(t => !found.Where((f, o) => IsField(f.Kind) && o != i && Beside(places[o], places[t]) && places[o].Left >= places[t].Right).Any())
                    .OrderByDescending(t => places[t].Bottom).ThenBy(t => Math.Abs(places[t].Left - field.Left)).Select(t => (int?)t).FirstOrDefault();
                var label = (left ?? above) is int best ? (string)found[best].Node["name"]! : "";
                if (label == said && node["name"] is not null) continue;
                if (label.Length > 0) node["name"] = label;
                else node.Remove("name");
                if ((left ?? above) is int mine && found[mine].Node["id"] is null) used.Add(mine);
                numbers.Labels[NumberOf(element, numbers)] = (said, label);
            }

            foreach (int i in used.OrderByDescending(i => i)) found.RemoveAt(i); // it is told with its field
        }

        /// <summary>The texts of all labels of the window that is read, also of those on pages that are not open.</summary>
        HashSet<string> Labels()
        {
            if (_labels is not null) return _labels;
            var labels = _labels = new HashSet<string>(StringComparer.Ordinal);
            var text = new StringBuilder(500);
            EnumChildWindows(_window, (child, _) =>
            {
                text.Clear();
                GetClassName(child, text, text.Capacity);
                if (text.ToString().IndexOf("STATIC", StringComparison.OrdinalIgnoreCase) < 0) return true;
                text.Clear();
                InternalGetWindowText(child, text, text.Capacity); // asks Windows and not the program, which may be busy
                if (Clean(text.ToString()).Replace("&", "") is { Length: > 0 } label) labels.Add(label);
                return true;
            }, IntPtr.Zero);
            return labels;
        }

        delegate bool EachWindow(IntPtr window, IntPtr more);

        [DllImport("user32.dll")]
        static extern bool EnumChildWindows(IntPtr window, EachWindow each, IntPtr more);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr window, StringBuilder name, int size);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int InternalGetWindowText(IntPtr window, StringBuilder text, int size);

        /// <summary>What a request can name later: it can be pressed, filled in or chosen, or holds a long text.</summary>
        static bool IsWorked(ControlType kind) => kind is ControlType.Button or ControlType.SplitButton or ControlType.Edit or ControlType.Document or ControlType.CheckBox or ControlType.RadioButton or ControlType.ComboBox
            or ControlType.ListItem or ControlType.DataItem or ControlType.TreeItem or ControlType.TabItem or ControlType.MenuItem or ControlType.Hyperlink or ControlType.Slider or ControlType.Spinner;

        static bool HasRows(ControlType kind) => kind is ControlType.Table or ControlType.DataGrid or ControlType.List or ControlType.Tree;

        JsonObject Describe(AutomationElement element, ControlType kind)
        {
            var known = _automation.PropertyLibrary;
            var node = new JsonObject { ["kind"] = kind.ToString().ToLowerInvariant() };
            var name = Clean(Get(element, known.Element.Name, ""));
            if (TypeName.IsMatch(name) && kind is ControlType.ListItem or ControlType.DataItem or ControlType.TreeItem or ControlType.TabItem or ControlType.Custom) name = "";
            if (name.Length > 0) node["name"] = Cut(name, MaxValue);
            var id = Get(element, known.Element.AutomationId, "");
            if (id.Length is > 0 and < 60 && !id.All(char.IsDigit)) node["id"] = id;
            if (!Get(element, known.Element.IsEnabled, true)) node["off"] = true;
            if (Get(element, known.Element.IsPassword, false)) node["secret"] = true;
            else
            {
                var value = Get(element, known.Value.Value, "");
                if (value.Length > 0 && !value.Equals(name, StringComparison.Ordinal)) node["value"] = Cut(Clean(value), MaxValue);
                else if (kind == ControlType.ComboBox && (value.Length > 0 ? value : Chosen(element)) is { Length: > 0 } chosen)
                {
                    // Without a label, a combo box of Windows Forms has what is chosen as its name too.
                    if (value.Length > 0) node.Remove("name");
                    node["value"] = Cut(Clean(chosen), MaxValue);
                }
                else if (kind == ControlType.Document) node["value"] = Cut(Clean(WholeText(element)), MaxValue);
                else if (kind is ControlType.Slider or ControlType.ProgressBar or ControlType.Spinner && Get(element, known.RangeValue.Value, double.NaN) is var number && !double.IsNaN(number)) node["value"] = number.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            }

            if (kind is ControlType.CheckBox or ControlType.Button && Get(element, known.Toggle.ToggleState, ToggleState.Off) is var toggle && (toggle != ToggleState.Off || kind == ControlType.CheckBox)) node["checked"] = toggle.ToString().ToLowerInvariant();
            if (Get(element, known.SelectionItem.IsSelected, false)) node["selected"] = true;
            if (HasRows(kind))
            {
                if (Get(element, known.Grid.RowCount, 0) is > 0 and var rows) node["rows"] = rows;
                if (Get(element, known.Grid.ColumnCount, 0) is > 0 and var columns) node["columns"] = columns;
            }

            return node;
        }

        /// <summary>A combo box of WPF does not say its value, but which item is chosen.</summary>
        string Chosen(AutomationElement box)
        {
            try
            {
                using (CacheRequest.ForceNoCache())
                    return box.Patterns.Selection.PatternOrDefault?.Selection.ValueOrDefault is { Length: > 0 } items && Get(items[0], _automation.PropertyLibrary.Element.Name, "") is var name && !TypeName.IsMatch(name) ? name : "";
            }
            catch (Exception ex) when (IsGone(ex))
            {
                return "";
            }
        }

        bool IsLarge(AutomationElement element)
        {
            var place = Get(element, _automation.PropertyLibrary.Element.BoundingRectangle, System.Drawing.Rectangle.Empty);
            return place.Width >= 60 && place.Height >= 24;
        }

        /// <summary>Of a list the first items, of a tree what is open, of a table how large it is.</summary>
        void Rows(AutomationElement element, JsonObject node, ControlType kind, Numbers numbers, int depth)
        {
            if (kind == ControlType.Tree)
            {
                int left = MaxTreeItems;
                node["in"] = TreeItems(element, numbers, depth, ref left);
                if (left <= 0) node["more"] = true;
                return;
            }

            if (kind != ControlType.List && node["rows"] is not null) return;
            var items = Items(element);
            var (count, about) = CountOf(element, items);
            node["rows"] = Math.Max(count, (int?)node["rows"] ?? 0);
            if (about) node["about"] = true;
            if (kind != ControlType.List) return;
            var shown = new JsonArray();
            foreach (var item in items.Take(MaxItems))
            {
                if (Enough()) break;
                _nodes++;
                var described = Described(item);
                described["n"] = NumberOf(item, numbers);
                if (((string?)described["name"] ?? "").Length == 0 && Texts(item) is { Length: > 0 } inside) described["name"] = inside;
                shown.Add(described);
            }

            if (shown.Count > 0) node["in"] = shown;
        }

        /// <summary>What a list or a table holds, with no more than the kind and the name: a grid can have thousands of rows, and most of them are only counted.</summary>
        List<AutomationElement> Items(AutomationElement element)
        {
            using (_kinds.Activate())
            {
                var items = ChildrenOf(element).Where(c => KindOf(c) is ControlType.ListItem or ControlType.DataItem or ControlType.TreeItem or ControlType.Custom or ControlType.Group or ControlType.CheckBox or ControlType.RadioButton or ControlType.Unknown).ToList();

                // The rows of a grid of Windows Forms are of no kind, and the first of them has the column names.
                if (items.Count > 0 && KindOf(items[0]) == ControlType.Unknown && IsHeaderRow(items[0])) items.RemoveAt(0);
                return items;
            }
        }

        /// <summary>
        /// WPF gives only the rows that are on the screen. Each of them says how many there are when the program was made for .NET Framework 4.8;
        /// else they are counted, and a long list is judged by how much of it is seen.
        /// </summary>
        (int Count, bool About) CountOf(AutomationElement element, List<AutomationElement> items)
        {
            if (items.Count == 0) return (0, false);
            if (Get(items[0], _automation.PropertyLibrary.Element.SizeOfSet, 0) is var said && said >= items.Count) return (said, false);
            if (Get(element, _automation.PropertyLibrary.Element.FrameworkId, "") != "WPF" || element.Patterns.ItemContainer.PatternOrDefault is not { } container) return (items.Count, false);
            var clock = Stopwatch.StartNew();
            int count = 0;
            for (AutomationElement? at = null; clock.ElapsedMilliseconds < CountTime; count++)
            {
                at = container.FindItemByProperty(at, null, null);
                if (at is null) return (Math.Max(count, items.Count), false);
            }

            double seen = element.Patterns.Scroll.PatternOrDefault?.VerticalViewSize.ValueOrDefault ?? 0;
            int inView = items.Count(i => !Get(i, _automation.PropertyLibrary.Element.IsOffscreen, false));
            return (Math.Max(count, seen > 0 ? (int)Math.Round(inView * 100 / seen) : 0), true);
        }

        /// <summary>
        /// Some rows of a list, also of those WPF has not made because they are scrolled away. Their text is known only when WPF makes them,
        /// which scrolls the list: it is put back afterwards.
        /// </summary>
        List<AutomationElement> Rows(AutomationElement element, List<AutomationElement> items, int offset, int limit)
        {
            if (Get(element, _automation.PropertyLibrary.Element.FrameworkId, "") != "WPF" || element.Patterns.ItemContainer.PatternOrDefault is not { } container) return items.Skip(offset - 1).Take(limit).ToList();
            var rows = new List<AutomationElement>();
            AutomationElement? at = null;
            for (int row = 1; row < offset + limit && !Enough(); row++)
            {
                at = container.FindItemByProperty(at, null, null);
                if (at is null) break;
                if (row >= offset) rows.Add(at);
            }

            return rows;
        }

        /// <summary>The items of a list or an open combo box, to choose one.</summary>
        internal List<AutomationElement> ItemsOf(AutomationElement element) => Items(element);

        /// <summary>The name that the reading with this number gave this control.</summary>
        internal string NameOf(IntPtr handle, int number, AutomationElement element, ControlType kind)
        {
            var name = NameOf(element, kind);
            return _numbers.TryGetValue(handle.ToInt64(), out var numbers) && numbers.Labels.TryGetValue(number, out var given) && given.Said == name ? given.Label : name;
        }

        /// <summary>The name a reading gives this control.</summary>
        internal string NameOf(AutomationElement element, ControlType kind)
        {
            var name = Clean(Get(element, _automation.PropertyLibrary.Element.Name, ""));
            if (kind is not (ControlType.Button or ControlType.SplitButton or ControlType.ListItem or ControlType.DataItem or ControlType.TreeItem or ControlType.TabItem or ControlType.Custom)) return Cut(name, MaxValue);
            if (name.Length > 0 && !TypeName.IsMatch(name)) return Cut(name, MaxValue);
            Begin(5);
            return Texts(element);
        }

        /// <summary>An item of a WPF list that is scrolled away, found by its text.</summary>
        internal AutomationElement? FarItem(AutomationElement element, string text)
        {
            if (Get(element, _automation.PropertyLibrary.Element.FrameworkId, "") != "WPF" || element.Patterns.ItemContainer.PatternOrDefault is not { } container) return null;
            Begin(8);
            for (AutomationElement? at = null; !Enough();)
            {
                at = container.FindItemByProperty(at, null, null);
                if (at is null) return null;
                var name = Clean(Get(at, _automation.PropertyLibrary.Element.Name, ""));
                bool unnamed = name.Length == 0 || TypeName.IsMatch(name);
                if (!unnamed && !name.Equals(text, StringComparison.OrdinalIgnoreCase)) continue;
                at.Patterns.VirtualizedItem.PatternOrDefault?.Realize();
                if (!unnamed || Texts(at).Equals(text, StringComparison.OrdinalIgnoreCase)) return at;
            }

            return null;
        }

        /// <summary>Another control of the same window that takes the focus, a button first.</summary>
        internal AutomationElement? OtherField(AutomationElement field)
        {
            var window = field;
            while (window.Parent is { } parent && KindOf(window) != ControlType.Window) window = parent;
            var takes = window.FindAllDescendants(f => f.ByControlType(ControlType.Button).Or(f.ByControlType(ControlType.Edit)).Or(f.ByControlType(ControlType.CheckBox)).Or(f.ByControlType(ControlType.ComboBox)).Or(f.ByControlType(ControlType.TabItem)).Or(f.ByControlType(ControlType.ListItem)));
            return takes.Where(t => !t.Equals(field) && t.Properties.IsKeyboardFocusable.ValueOrDefault && t.Properties.IsEnabled.ValueOrDefault).OrderBy(t => KindOf(t) == ControlType.Button ? 0 : 1).FirstOrDefault();
        }

        /// <summary>What can be pressed, filled in or chosen and has this name; "Save as..." is found as "save as".</summary>
        internal List<AutomationElement> ByName(IntPtr handle, string name)
        {
            var wanted = Plain(name);
            var found = new List<AutomationElement>();
            if (wanted.Length == 0) return found;

            // As a reading names them: what a field is called can depend on what stands beside it.
            var nodes = Read(handle, null, 10, again: true)["nodes"] as JsonArray ?? new JsonArray();
            var numbers = _numbers[handle.ToInt64()];
            Told(nodes);
            if (found.Count > 0 && !_cut) return found;

            // A reading leaves out most items of a long list, and may not get to the end of the window when the PC is busy.
            var renamed = numbers.Labels.Where(l => numbers.Elements[l.Key - 1] is not null).Select(l => (Element: numbers.Elements[l.Key - 1]!, l.Value.Label)).ToList();
            found.AddRange(renamed.Where(r => Plain(r.Label) == wanted && !found.Any(f => f.Equals(r.Element)) && r.Element.IsAvailable && !Get(r.Element, _automation.PropertyLibrary.Element.IsOffscreen, false)).Select(r => r.Element));
            Begin(5);
            using (_kinds.Activate()) Look(Window(handle), 0);
            return found;

            void Told(JsonArray some)
            {
                foreach (var node in some.OfType<JsonObject>())
                {
                    if (node["n"] is JsonValue n && Plain((string?)node["name"] ?? "") == wanted && numbers.Elements[(int)n - 1] is { } element && IsWorked(KindOf(element))) found.Add(element);
                    if (node["in"] is JsonArray inside) Told(inside);
                }
            }

            void Look(AutomationElement at, int depth)
            {
                foreach (var child in ChildrenOf(at))
                {
                    if (depth > MaxDepth || Enough()) return;
                    _nodes++;
                    var kind = KindOf(child);
                    if (IsWorked(kind) && Plain(Get(child, _automation.PropertyLibrary.Element.Name, "")) == wanted && !renamed.Any(r => r.Element.Equals(child)) && !found.Any(f => f.Equals(child))) found.Add(child);
                    if (!HasRows(kind) && kind is not (ControlType.Button or ControlType.Text or ControlType.Edit or ControlType.ScrollBar or ControlType.TitleBar)) Look(child, depth + 1);
                }
            }

            static string Plain(string text) => Clean(text).Replace("&", "").TrimEnd('.', '\u2026', ' ').ToUpperInvariant();
        }

        JsonObject Described(AutomationElement element)
        {
            using (_properties.Activate())
            {
                try
                {
                    element = element.FindFirst(TreeScope.Element, TrueCondition.Default) ?? element;
                }
                catch (Exception ex) when (IsGone(ex))
                {
                    return new JsonObject { ["kind"] = "listitem" };
                }

                return Describe(element, KindOf(element));
            }
        }

        internal ControlType KindOf(AutomationElement element) => Get(element, _automation.PropertyLibrary.Element.ControlType, ControlType.Unknown);

        bool IsHeaderRow(AutomationElement row) => ChildrenOf(row) is { Length: > 0 } cells && cells.All(c => KindOf(c) is ControlType.Header or ControlType.HeaderItem);

        JsonArray TreeItems(AutomationElement parent, Numbers numbers, int depth, ref int left)
        {
            var nodes = new JsonArray();
            if (depth > MaxDepth) return nodes;
            List<(AutomationElement Item, JsonObject Node)> found;
            using (_properties.Activate())
            {
                found = ChildrenOf(parent).Where(c => KindOf(c) is ControlType.TreeItem or ControlType.ListItem or ControlType.DataItem or ControlType.Custom).Select(c => (c, Describe(c, KindOf(c)))).ToList();
            }

            foreach (var (item, node) in found)
            {
                if (--left < 0 || Enough()) break;
                _nodes++;
                node["n"] = NumberOf(item, numbers);
                if (((string?)node["name"] ?? "").Length == 0 && Texts(item) is { Length: > 0 } inside) node["name"] = inside;
                var state = item.Patterns.ExpandCollapse.PatternOrDefault?.ExpandCollapseState.ValueOrDefault ?? ExpandCollapseState.LeafNode;
                if (state == ExpandCollapseState.Collapsed) node["closed"] = true;
                else if (state != ExpandCollapseState.LeafNode && TreeItems(item, numbers, depth + 1, ref left) is { Count: > 0 } below) node["in"] = below;
                nodes.Add(node);
            }

            return nodes;
        }

        /// <summary>The texts inside of a control that has no name of its own, e.g. an item with a template.</summary>
        string Texts(AutomationElement element)
        {
            var texts = new List<string>();
            Gather(element, 0);
            return Cut(string.Join(" | ", texts), MaxValue);

            void Gather(AutomationElement at, int depth)
            {
                if (depth > 6 || texts.Count >= 8 || Enough()) return;
                List<(AutomationElement Element, ControlType Kind, string Text)> found;
                using (_properties.Activate())
                {
                    var known = _automation.PropertyLibrary;
                    found = ChildrenOf(at).Select(c => (c, Get(c, known.Element.ControlType, ControlType.Unknown), Get(c, known.Element.IsPassword, false) ? "" : Clean(Get(c, known.Value.Value, "") is { Length: > 0 } value ? value : Get(c, known.Element.Name, "")))).ToList();
                }

                foreach (var (child, kind, text) in found)
                {
                    if (kind is ControlType.ScrollBar or ControlType.Thumb or ControlType.Image) continue;
                    if (text.Length > 0 && !TypeName.IsMatch(text) && kind is not (ControlType.Pane or ControlType.Group)) texts.Add(text);
                    else Gather(child, depth + 1);
                }
            }
        }

        string WholeText(AutomationElement element)
        {
            try
            {
                using (CacheRequest.ForceNoCache())
                {
                    if (element.Patterns.Text.PatternOrDefault is { } text) return text.DocumentRange.GetText(MaxText) ?? "";
                    if (element.Patterns.Value.PatternOrDefault is { } value) return value.Value.ValueOrDefault ?? "";
                    return element.Properties.Name.ValueOrDefault ?? "";
                }
            }
            catch (Exception ex) when (IsGone(ex))
            {
                return "";
            }
        }

        /// <summary>
        /// Only WPF is asked for single cells, which it needs for rows that are not on the screen. The grid of Windows Forms in .NET Framework 4.8
        /// answers GetItem with an error inside the runtime (80131506) that ends its program: reading a window must never do that. Its rows are all there as children.
        /// </summary>
        bool MayAskForCells(AutomationElement element) => Get(element, _automation.PropertyLibrary.Element.FrameworkId, "").Equals("WPF", StringComparison.OrdinalIgnoreCase);

        /// <summary>The cells through the table itself, also of rows that are not on the screen; null when it does not give them.</summary>
        JsonObject? FromGrid(AutomationElement element, FlaUI.Core.Patterns.IGridPattern grid, int offset, int limit)
        {
            int total = grid.RowCount.ValueOrDefault, columns = Math.Min(MaxColumns, grid.ColumnCount.ValueOrDefault);
            if (total <= 0 || columns <= 0) return null;
            var rows = new JsonArray();
            int filled = 0;
            for (int row = offset - 1; row < total && rows.Count < limit && !Enough(); row++)
            {
                var cells = new JsonArray();
                for (int column = 0; column < columns; column++)
                {
                    string text;
                    try
                    {
                        text = grid.GetItem(row, column) is { } cell ? CellText(cell) : "";
                    }
                    catch (Exception ex) when (IsGone(ex) || ex is ArgumentException)
                    {
                        text = "";
                    }

                    if (text.Length > 0) filled++;
                    cells.Add(text);
                }

                rows.Add(cells);
            }

            if (filled == 0 && rows.Count > 0) return null;
            var answer = new JsonObject { ["total"] = total, ["offset"] = offset, ["rows"] = rows };
            if (Headers(element) is { Count: > 0 } headers) answer["columns"] = headers;
            if (_cut) answer["cut"] = true;
            return answer;
        }

        JsonObject FromRows(AutomationElement element, int offset, int limit)
        {
            var items = Items(element);
            var rows = new JsonArray();
            var scroll = element.Patterns.Scroll.PatternOrDefault;
            double place = scroll?.VerticalScrollPercent.ValueOrDefault ?? -1;
            bool scrolled = false;
            foreach (var item in Rows(element, items, offset, limit))
            {
                if (Enough()) break;
                var cells = new JsonArray();
                var name = Clean(Get(item, _automation.PropertyLibrary.Element.Name, ""));
                if ((name.Length == 0 || TypeName.IsMatch(name)) && item.Patterns.VirtualizedItem.PatternOrDefault is { } away)
                {
                    try
                    {
                        away.Realize();
                        scrolled = true;
                        for (int i = 0; i < 20 && ChildrenOf(item).Length == 0; i++) Thread.Sleep(25); // WPF fills the row a moment later
                    }
                    catch (Exception ex) when (IsGone(ex))
                    {
                        // Then the row has no text.
                    }
                }

                using (_properties.Activate())
                {
                    foreach (var cell in ChildrenOf(item).Where(c => KindOf(c) is not (ControlType.Header or ControlType.HeaderItem)).Take(MaxColumns)) cells.Add(CellText(cell));
                }

                if (cells.Count == 0) cells.Add(TypeName.IsMatch(name) ? "" : name);
                rows.Add(cells);
            }

            if (scrolled && place >= 0) scroll!.SetScrollPercent(-1, place);
            var (total, about) = CountOf(element, items);
            if (about && rows.Count > 0 && rows.Count < limit && !_cut) (total, about) = (offset + rows.Count - 1, false);
            else if (about) total = Math.Max(total, offset + rows.Count);
            var answer = new JsonObject { ["total"] = total, ["offset"] = offset, ["rows"] = rows };
            if (about) answer["about"] = true;
            if (Headers(element) is { Count: > 0 } headers) answer["columns"] = headers;
            if (_cut) answer["cut"] = true;
            return answer;
        }

        string CellText(AutomationElement cell)
        {
            var known = _automation.PropertyLibrary;
            if (Get(cell, known.Element.IsPassword, false)) return "(hidden)";
            var value = Get(cell, known.Value.Value, "");
            if (value.Length == 0 && Get(cell, known.Toggle.ToggleState, ToggleState.Indeterminate) is var toggle && toggle != ToggleState.Indeterminate) value = toggle.ToString().ToLowerInvariant();
            if (value.Length == 0) value = Texts(cell);
            if (value.Length == 0) value = Get(cell, known.Element.Name, "");
            return TypeName.IsMatch(value) && value.Contains(".") && !value.Any(char.IsDigit) ? "" : Cut(Clean(value), MaxValue);
        }

        JsonArray Headers(AutomationElement element)
        {
            var names = new JsonArray();
            var headers = element.Patterns.Table.PatternOrDefault?.ColumnHeaders.ValueOrDefault;
            if (headers is null || headers.Length == 0)
            {
                var row = ChildrenOf(element).FirstOrDefault(c => KindOf(c) == ControlType.Header || (KindOf(c) == ControlType.Unknown && IsHeaderRow(c)));
                bool grid = row is not null && KindOf(row) == ControlType.Unknown; // its first cell is the corner above the row headers
                headers = row is null ? Array.Empty<AutomationElement>() : ChildrenOf(row).Where(c => KindOf(c) is ControlType.HeaderItem or ControlType.Header).Skip(grid ? 1 : 0).ToArray();
            }

            foreach (var header in headers.Take(MaxColumns)) names.Add(Clean(Get(header, _automation.PropertyLibrary.Element.Name, "")));
            return names;
        }

        static string Clean(string? text) => Regex.Replace(text ?? "", @"\s+", " ").Trim();

        internal static string Cut(string text, int length) => text.Length <= length ? text : text.Substring(0, length) + "...";
    }
}
