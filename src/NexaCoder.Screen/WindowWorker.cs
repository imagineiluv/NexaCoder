using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

namespace NexaCoder.Screen
{
    /// <summary>
    /// Presses, fills in and chooses the controls of a window through what they offer themselves (UI Automation patterns): the mouse
    /// pointer stays where it is and the user can go on working in another window. The first step that fails ends the rest.
    /// </summary>
    sealed class WindowWorker
    {
        const int UserIdle = 1500;       // milliseconds without a key or the mouse, before the program the user is in is touched
        const int TypingPause = 700;     // the same before the keyboard is taken for a moment
        const int TypingWait = 6000;
        const int PressTime = 2000;      // a press comes back at once, unless it opened a dialog
        const int AppearTime = 5000;     // for a control that is named and not there yet
        const int MaxChoices = 40;

        readonly WindowReader _reader;
        AutomationElement? _leave; // a field that was filled in and still has the focus
        uint _since;               // what the user does after this moment is seen

        public WindowWorker(WindowReader reader) => _reader = reader;

        public JsonObject Work(IntPtr handle, JsonArray steps, int seconds)
        {
            var done = new JsonArray();
            string? problem = null;
            var clock = Stopwatch.StartNew();
            _since = unchecked((uint)Environment.TickCount - UserIdle);
            _reader.Begin(seconds);
            bool drew = _reader.HasSpots(handle); // then what is drawn is looked at again afterwards
            foreach (var step in steps.OfType<JsonObject>())
            {
                try
                {
                    if (clock.Elapsed.TotalSeconds > seconds) throw new ScreenException("The time for these steps is over.");
                    if (IsUserIn(handle)) throw new ScreenException("The user is working in that program right now, so nothing more was done in it.");
                    done.Add(One(handle, step));
                }
                catch (Exception ex) when (ex is ScreenException || WindowReader.IsGone(ex) || ex is AggregateException)
                {
                    problem = ex is ScreenException ? ex.Message : $"Windows could not do it: {(ex.InnerException ?? ex).Message} ({(ex.InnerException ?? ex).GetType().Name})";
                    break;
                }
            }

            LeaveField();
            Thread.Sleep(300); // what a press does to the window is mostly there by then
            var answer = new JsonObject { ["done"] = done };
            if (problem is not null) answer["problem"] = problem;
            if (!WindowList.IsWindow(handle) || WindowList.Describe(handle) is null)
            {
                answer["closed"] = true;
                return answer;
            }

            int left = Math.Max(3, seconds - (int)clock.Elapsed.TotalSeconds);
            try
            {
                answer["after"] = drew ? new WindowPicture(_reader).Look(handle, 0, left) : _reader.Read(handle, null, left).AsObject();
            }
            catch (Exception ex) when (ex is ScreenException || WindowReader.IsGone(ex))
            {
                answer["after"] = new JsonObject { ["cut"] = true }; // the steps are done all the same, and that has to be told
            }

            return answer;
        }

        /// <summary>What was done, in a few words; the numbers and names are added by who asked.</summary>
        string One(IntPtr handle, JsonObject step)
        {
            var what = (string?)step["do"] ?? "";
            var text = (string?)step["text"] ?? "";
            if (what == "wait")
            {
                Thread.Sleep(Math.Min(5000, Math.Max(0, (int?)step["ms"] ?? 500)));
                return "waited";
            }

            var spot = (int?)step["element"] is int drawn ? _reader.SpotOf(handle, drawn) : null;
            if (spot is not null && (string?)step["name"] is { Length: > 0 } said && said != spot.Text) throw new ScreenException($"It is \"{spot.Text}\" now and no longer \"{said}\": the window has changed. Look at it again.");
            if (what == "press" && (spot is not null || step["x"] is not null)) return PressPlace(handle, spot, (double?)step["x"] ?? 0, (double?)step["y"] ?? 0);
            var element = (int?)step["element"] is int number ? _reader.Numbered(handle, number) : Named(handle, (string?)step["name"] ?? "");
            var kind = _reader.KindOf(element);

            // The number is from an earlier reading: another control may stand there by now.
            if (step["element"] is not null && (string?)step["name"] is { Length: > 0 } expected && _reader.NameOf(handle, (int)step["element"]!, element, kind) is var name && name.Length > 0 && !name.Equals(expected, StringComparison.Ordinal))
                throw new ScreenException($"It is \"{name}\" now and no longer \"{expected}\": the window has changed. Read it again.");
            if (_leave is not null) LeaveField();
            if (!element.Properties.IsEnabled.ValueOrDefault) throw new ScreenException("It is disabled at the moment.");
            return what switch
            {
                "press" => Press(element, kind),
                "type" => Type(element, text),
                "choose" => Choose(element, kind, text),
                "check" => Check(element, (bool?)step["on"] ?? true),
                "open" => Expand(element, kind, true),
                "close" => Expand(element, kind, false),
                _ => throw new ScreenException($"There is no step '{what}'."),
            };
        }

        string Press(AutomationElement element, ControlType kind)
        {
            var patterns = element.Patterns;
            var window = element.Properties.NativeWindowHandle.ValueOrDefault;
            if (window != IntPtr.Zero && ClassOf(window).IndexOf("BUTTON", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Not through UI Automation: it would wait until a dialog that the button opens is closed, and meanwhile not see that dialog.
                PostMessage(window, 0x00F5, IntPtr.Zero, IntPtr.Zero); // BM_CLICK
                Thread.Sleep(150);
                return "pressed";
            }

            if (kind is ControlType.MenuItem or ControlType.Button or ControlType.SplitButton && IsForms(element) && Click(element)) return "pressed";
            if (kind == ControlType.TabItem && ChooseTab(element) is { } tab) return tab;
            if (kind is ControlType.TabItem or ControlType.ListItem or ControlType.DataItem or ControlType.TreeItem or ControlType.RadioButton && patterns.SelectionItem.PatternOrDefault is { } item)
            {
                Do(item.Select);
                return item.IsSelected.ValueOrDefault || kind == ControlType.RadioButton ? "chosen" : "chosen, but it does not say so";
            }

            if (patterns.Invoke.PatternOrDefault is { } invoke) return Do(invoke.Invoke);
            if (patterns.Toggle.PatternOrDefault is { } toggle) return Do(toggle.Toggle);
            if (patterns.SelectionItem.PatternOrDefault is { } other) return Do(other.Select);
            if (patterns.ExpandCollapse.PatternOrDefault is { } expand) return Do(expand.Expand);
            if (patterns.LegacyIAccessible.PatternOrDefault is { } old && !string.IsNullOrEmpty(old.DefaultAction.ValueOrDefault)) return Do(old.DoDefaultAction);
            throw new ScreenException("It cannot be pressed without the mouse.");
        }

        /// <summary>
        /// Chosen through UI Automation, a tab of Windows itself or of Windows Forms is only drawn as the open one: the program is not told,
        /// and goes on showing the page of the tab before. Null for other tabs.
        /// </summary>
        static string? ChooseTab(AutomationElement tab)
        {
            var window = tab.Parent?.Properties.NativeWindowHandle.ValueOrDefault ?? IntPtr.Zero;
            if (window == IntPtr.Zero || ClassOf(window).IndexOf("SysTabControl32", StringComparison.OrdinalIgnoreCase) < 0) return null;
            int at = tab.Parent!.FindAllChildren(f => f.ByControlType(ControlType.TabItem)).ToList().FindIndex(t => t.Properties.BoundingRectangle.ValueOrDefault == tab.Properties.BoundingRectangle.ValueOrDefault);
            if (at < 0) return null;
            bool IsOpen() => (int)Ask(window, 0x130B, 0, 0) == at; // TCM_GETCURSEL
            if (IsOpen()) return "chosen";
            Ask(window, 0x1330, at, 0); // TCM_SETCURFOCUS, which the program hears of
            if (!IsOpen()) Click(tab); // tabs that look like buttons only take the focus
            for (int i = 0; i < 10 && !IsOpen(); i++) Thread.Sleep(50);
            return IsOpen() ? "chosen" : throw new ScreenException("The program did not change to this tab.");
        }

        /// <summary>A press that opens a dialog comes back only when the dialog is closed: it is not waited for.</summary>
        static string Do(Action press)
        {
            var task = Task.Run(press);
            if (!task.Wait(PressTime))
            {
                _ = task.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return "pressed, the program is still busy with it";
            }

            return "pressed";
        }

        string Type(AutomationElement element, string text)
        {
            if (element.Properties.IsPassword.ValueOrDefault) throw new ScreenException("That is a password field: only the user fills it in.");
            var window = element.Properties.NativeWindowHandle.ValueOrDefault;
            if (element.Patterns.Value.PatternOrDefault is { } value)
            {
                if (value.IsReadOnly.ValueOrDefault) throw new ScreenException("It cannot be changed, only read.");
                if (window == IntPtr.Zero || IsWpf(element))
                {
                    TypeInFront(element, () => value.SetValue(text));
                }
                else
                {
                    Inside(window, () => SetFocus(window));
                    value.SetValue(text);
                    _leave = element;
                }

                var now = value.Value.ValueOrDefault ?? "";
                return now == text ? "filled in" : $"filled in, and it now shows \"{WindowReader.Cut(now, 200)}\"";
            }

            if (element.Patterns.RangeValue.PatternOrDefault is { } range && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double number))
            {
                if (number < range.Minimum.ValueOrDefault || number > range.Maximum.ValueOrDefault) throw new ScreenException($"It takes {range.Minimum.ValueOrDefault} to {range.Maximum.ValueOrDefault}.");
                range.SetValue(number);
                return "set";
            }

            if (window != IntPtr.Zero && ClassOf(window).IndexOf("EDIT", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                SendMessageTimeout(window, 0x000C, IntPtr.Zero, text, 2, 3000, out _); // WM_SETTEXT
                return "filled in";
            }

            // The field of a number box is a part of it.
            if (element.FindFirstDescendant(f => f.ByControlType(ControlType.Edit)) is { } inside) return Type(inside, text);
            throw new ScreenException("Nothing can be typed into it.");
        }

        /// <summary>
        /// Many programs take what was typed only when the field loses the focus (a binding in WPF, Validated in Windows Forms), so a field with
        /// a window of its own gets the focus inside of its program, and it goes on with the Tab key when the next step is another control.
        /// </summary>
        void LeaveField()
        {
            var field = _leave;
            _leave = null;
            if (field is null) return;
            try
            {
                const int multiline = 4;
                var window = field.Properties.NativeWindowHandle.ValueOrDefault;
                if (window != IntPtr.Zero && (GetWindowLong(window, -16) & multiline) == 0) PostMessage(window, 0x0100, (IntPtr)9, IntPtr.Zero); // the Tab key
                Thread.Sleep(100);
            }
            catch (Exception ex) when (WindowReader.IsGone(ex))
            {
                // The window may be closed by now.
            }
        }

        /// <summary>
        /// The controls of WPF have no windows of their own: Windows brings theirs to the front to give one the focus. That is done while the
        /// user types nothing, takes a moment, and then the window the user looks at is in front again.
        /// </summary>
        void TypeInFront(AutomationElement element, Action type)
        {
            var next = _reader.OtherField(element);
            var waited = Stopwatch.StartNew();
            while (SinceInput() < TypingPause)
            {
                if (waited.ElapsedMilliseconds > TypingWait) throw new ScreenException("The user is typing, and this field needs the keyboard for a moment. Try it again later.");
                Thread.Sleep(100);
            }

            var front = GetForegroundWindow();
            try
            {
                element.Focus();
                type();
                next?.Focus();
            }
            finally
            {
                // The window can come to the front a little later than it was asked to.
                waited.Restart();
                for (int calm = 0; front != IntPtr.Zero && calm < 8 && waited.ElapsedMilliseconds < 1500;)
                {
                    var now = GetForegroundWindow();
                    if (now == front) calm++;
                    else
                    {
                        calm = 0;
                        Inside(now, () => SetForegroundWindow(front));
                    }

                    Thread.Sleep(25);
                }

                _since = unchecked((uint)Environment.TickCount);
            }
        }

        /// <summary>Windows lets a program set the focus only in its own windows, or in those of a program whose input it shares for a moment.</summary>
        static void Inside(IntPtr window, Action work)
        {
            uint there = GetWindowThreadProcessId(window, out _), here = GetCurrentThreadId();
            bool shared = there != here && AttachThreadInput(here, there, true);
            try
            {
                work();
            }
            finally
            {
                if (shared) AttachThreadInput(here, there, false);
            }
        }

        static bool IsWpf(AutomationElement element) => element.Properties.FrameworkId.ValueOrDefault == "WPF";

        static bool IsForms(AutomationElement element) => element.Properties.FrameworkId.ValueOrDefault == "WinForm";

        /// <summary>
        /// The parts of a menu or a tool bar of Windows Forms have no window of their own: their bar gets a click at the place of the part.
        /// Pressed through UI Automation, one that opens a dialog blocks every other question to that program.
        /// </summary>
        static bool Click(AutomationElement element)
        {
            var place = element.Properties.BoundingRectangle.ValueOrDefault;
            if (place.Width <= 0 || place.Height <= 0) return false;
            var window = IntPtr.Zero;
            for (var at = element; at is not null && window == IntPtr.Zero; at = at.Parent) window = at.Properties.NativeWindowHandle.ValueOrDefault;
            if (window == IntPtr.Zero) return false;
            return Click(window, new Point { X = place.Left + place.Width / 2, Y = place.Top + place.Height / 2 });
        }

        /// <summary>A click that only this window gets; the mouse pointer stays where it is.</summary>
        static bool Click(IntPtr window, Point point)
        {
            if (!ScreenToClient(window, ref point)) return false;
            var where = new IntPtr((point.Y << 16) | (point.X & 0xFFFF));
            PostMessage(window, 0x0200, IntPtr.Zero, where); // WM_MOUSEMOVE, WM_LBUTTONDOWN, WM_LBUTTONUP
            PostMessage(window, 0x0201, (IntPtr)1, where);
            PostMessage(window, 0x0202, IntPtr.Zero, where);
            Thread.Sleep(150);
            return true;
        }

        /// <summary>
        /// WinForms takes a press for a click only when nothing covers the place. A covered window is put on top meanwhile and then back
        /// again; the keyboard stays with the window that has it. Beside other windows that open, Windows at times says that it put the
        /// window on top and leaves it where it is, so this looks whether it is there.
        /// </summary>
        static void OnTop(IntPtr handle, Point point, Action press)
        {
            const uint quiet = 0x0001 | 0x0002 | 0x0010; // SWP_NOSIZE, SWP_NOMOVE, SWP_NOACTIVATE
            bool always = (GetWindowLong(handle, -20) & 8) != 0; // WS_EX_TOPMOST
            var above = GetWindow(handle, 3); // GW_HWNDPREV; also where nothing covers the place: the next moment another window may open there
            try
            {
                bool there = false;
                for (int i = 0; i < 6 && !there; i++)
                {
                    if (i > 0)
                    {
                        Thread.Sleep(20 * i);
                        SetWindowPos(handle, new IntPtr(-2), 0, 0, 0, 0, quiet); // asked once more it does nothing; taken back before, it does
                    }

                    SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, quiet); // HWND_TOPMOST
                    there = GetAncestor(WindowFromPoint(point), 2) == handle; // GA_ROOT
                }

                if (!there && ClassOf(handle).StartsWith("WindowsForms", StringComparison.Ordinal))
                    throw new ScreenException("Another window covers that place, and Windows did not let this one be put on top. Ask the user to bring it to the front.");
                Thread.Sleep(50);
                press();
                SendMessageTimeout(handle, 0, IntPtr.Zero, IntPtr.Zero, 2, 1000, out _); // WM_NULL: a busy program has not taken the press yet
                Thread.Sleep(150);
            }
            finally
            {
                if (!always)
                {
                    SetWindowPos(handle, new IntPtr(-2), 0, 0, 0, 0, quiet); // HWND_NOTOPMOST
                    if (above != IntPtr.Zero && (GetWindowLong(above, -20) & 8) == 0) SetWindowPos(handle, above, 0, 0, 0, 0, quiet);
                }
            }
        }

        /// <summary>A text that the window draws itself, or a place in its picture.</summary>
        string PressPlace(IntPtr handle, Spot? spot, double x, double y)
        {
            if (_leave is not null) LeaveField();
            if (ClassOf(handle).StartsWith("HwndWrapper[", StringComparison.Ordinal))
                throw new ScreenException("A window made with WPF takes a press at a place it draws itself only from the real mouse. Ask the user to press it.");
            bool different = new WindowPicture(_reader).Press(handle, spot, x, y, place =>
            {
                // The innermost window at that place, as Windows finds it for the mouse.
                var point = new Point { X = place.X, Y = place.Y };
                var window = handle;
                while (true)
                {
                    var inside = point;
                    ScreenToClient(window, ref inside);
                    var child = ChildWindowFromPointEx(window, inside, 1 | 2 | 4); // not hidden, disabled or transparent ones
                    if (child == IntPtr.Zero || child == window) break;
                    window = child;
                }

                OnTop(handle, point, () => Click(window, point));
            });
            return different ? "pressed" : "pressed, but the window looks the same as before";
        }

        string Choose(AutomationElement element, ControlType kind, string text)
        {
            var window = element.Properties.NativeWindowHandle.ValueOrDefault;
            if (window != IntPtr.Zero && ClassOf(window).IndexOf("COMBOBOX", StringComparison.OrdinalIgnoreCase) >= 0) return ChooseInComboBox(window, text);
            bool opened = false;
            var expand = element.Patterns.ExpandCollapse.PatternOrDefault;
            if (kind == ControlType.ComboBox && expand is not null && expand.ExpandCollapseState.ValueOrDefault == ExpandCollapseState.Collapsed)
            {
                expand.Expand();
                opened = true;
                Thread.Sleep(150);
            }

            try
            {
                var items = _reader.ItemsOf(element).Select(i => (Item: i, Name: _reader.NameOf(i, _reader.KindOf(i)))).ToList();
                var item = items.FirstOrDefault(i => i.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).Item ?? _reader.FarItem(element, text) ?? throw NoSuch(text, items.Select(i => i.Name).ToList(), items.Count);
                if (item.Patterns.SelectionItem.PatternOrDefault is not { } select) throw new ScreenException("Its items cannot be chosen.");
                select.Select();
            }
            finally
            {
                if (opened && expand!.ExpandCollapseState.ValueOrDefault != ExpandCollapseState.Collapsed) expand.Collapse();
            }

            return "chosen";
        }

        static ScreenException NoSuch(string text, List<string> choices, int count) =>
            new($"There is no \"{text}\" in it" + (count == 0 ? "." : ", only: " + string.Join(", ", choices.Take(MaxChoices).Select(c => "\"" + c + "\"")) + (count > MaxChoices ? $" and {count - MaxChoices} more." : ".")));

        /// <summary>
        /// A combo box of Windows itself or of Windows Forms: UI Automation finds its items only while the list is open. Windows carries
        /// these messages into the other program, and the program hears of the choice as if the user had made it.
        /// </summary>
        static string ChooseInComboBox(IntPtr box, string text)
        {
            int count = (int)Ask(box, 0x0146, 0, 0); // CB_GETCOUNT
            var choices = new List<string>();
            int found = -1;
            for (int i = 0; i < Math.Min(count, 2000) && found < 0; i++)
            {
                int length = (int)Ask(box, 0x0149, i, 0); // CB_GETLBTEXTLEN
                if (length < 0) break;
                var item = new StringBuilder(length + 1);
                SendMessageTimeout(box, 0x0148, (IntPtr)i, item, 2, 3000, out _); // CB_GETLBTEXT
                choices.Add(item.ToString());
                if (item.ToString().Trim().Equals(text.Trim(), StringComparison.OrdinalIgnoreCase)) found = i;
            }

            if (found < 0) throw NoSuch(text, choices, count);
            Ask(box, 0x014E, found, 0); // CB_SETCURSEL
            int id = GetDlgCtrlID(box) & 0xFFFF;
            var parent = GetParent(box);
            foreach (int notice in new[] { 1, 9 }) SendMessageTimeout(parent, 0x0111, (IntPtr)(id | (notice << 16)), box, 2, 3000, out _); // WM_COMMAND: CBN_SELCHANGE, CBN_SELENDOK
            return "chosen";
        }

        static string Check(AutomationElement element, bool on)
        {
            if (element.Patterns.Toggle.PatternOrDefault is { } toggle)
            {
                var wanted = on ? ToggleState.On : ToggleState.Off;
                for (int i = 0; i < 3 && toggle.ToggleState.Value != wanted; i++) toggle.Toggle(); // three states at most
                return toggle.ToggleState.Value == wanted ? "set" : throw new ScreenException("It did not take the change.");
            }

            if (element.Patterns.SelectionItem.PatternOrDefault is { } item && on) return Do(item.Select);
            throw new ScreenException("It cannot be switched on or off.");
        }

        string Expand(AutomationElement element, ControlType kind, bool open)
        {
            if (open && kind == ControlType.TabItem) return Press(element, kind); // a reading says "(open)" of a tab
            if (element.Patterns.ExpandCollapse.PatternOrDefault is not { } expand) throw new ScreenException("It does not open or close.");
            if (open) expand.Expand();
            else expand.Collapse();
            return open ? "opened" : "closed";
        }

        /// <summary>The one control with this name in the window or in the dialog in front of it, which may still be on its way.</summary>
        AutomationElement Named(IntPtr handle, string name)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var found = new List<AutomationElement>();
                var place = WindowList.DialogOf(handle) is { } dialog ? new IntPtr((long)dialog["handle"]!) : handle;
                found.AddRange(_reader.ByName(place, name).GroupBy(e => e.Properties.BoundingRectangle.ValueOrDefault).Select(g => g.First())); // an open menu is there twice: below its item and as a window
                if (found.Count == 1) return found[0];
                if (found.Count > 1) throw new ScreenException($"{found.Count} controls are called \"{name}\". Use the number from a reading.");
                if (clock.ElapsedMilliseconds > AppearTime) throw new ScreenException($"No control called \"{name}\" came up. Read the window to see what is there.");
                Thread.Sleep(250);
            }
        }

        /// <summary>The user has this program in front and used the keyboard or the mouse a moment ago.</summary>
        bool IsUserIn(IntPtr handle)
        {
            GetWindowThreadProcessId(handle, out uint program);
            GetWindowThreadProcessId(GetForegroundWindow(), out uint front);
            var last = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
            return program == front && GetLastInputInfo(ref last) && unchecked((int)(last.Time - _since)) > 0;
        }

        /// <summary>Milliseconds since the last key or movement of the mouse.</summary>
        static uint SinceInput()
        {
            var last = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
            return GetLastInputInfo(ref last) ? unchecked((uint)Environment.TickCount - last.Time) : uint.MaxValue;
        }

        static IntPtr Ask(IntPtr window, uint message, int first, int second) =>
            SendMessageTimeout(window, message, (IntPtr)first, (IntPtr)second, 2, 3000, out var answer) == IntPtr.Zero ? new IntPtr(-1) : answer;

        static string ClassOf(IntPtr window)
        {
            var name = new StringBuilder(200);
            GetClassName(window, name, name.Capacity);
            return name.ToString();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LastInput
        {
            public uint Size;
            public uint Time;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr first, IntPtr second, uint flags, uint milliseconds, out IntPtr answer);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr first, string second, uint flags, uint milliseconds, out IntPtr answer);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr first, StringBuilder second, uint flags, uint milliseconds, out IntPtr answer);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr window, StringBuilder name, int size);

        [StructLayout(LayoutKind.Sequential)]
        struct Point
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        static extern IntPtr GetAncestor(IntPtr window, uint which);

        [DllImport("user32.dll")]
        static extern IntPtr WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        static extern IntPtr GetWindow(IntPtr window, uint which);

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        static extern IntPtr ChildWindowFromPointEx(IntPtr window, Point point, uint flags);

        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr window, uint message, IntPtr first, IntPtr second);

        [DllImport("user32.dll")]
        static extern bool ScreenToClient(IntPtr window, ref Point point);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        static extern int GetWindowLong(IntPtr window, int index);

        [DllImport("user32.dll")]
        static extern IntPtr SetFocus(IntPtr window);

        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        static extern bool AttachThreadInput(uint from, uint to, bool shared);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        static extern int GetDlgCtrlID(IntPtr window);

        [DllImport("user32.dll")]
        static extern IntPtr GetParent(IntPtr window);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        [DllImport("user32.dll")]
        static extern bool GetLastInputInfo(ref LastInput last);
    }
}
