using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace NexaCoder.Screen
{
    /// <summary>
    /// The windows on the desktop, front to back, asked from Windows and not from the programs, so one that hangs does not stop the list.
    /// </summary>
    static class WindowList
    {
        const int MaxTitle = 300;
        const string DialogClass = "#32770"; // of message boxes and of the dialogs of Windows itself

        public static JsonNode Read()
        {
            var windows = new JsonArray();
            var front = GetForegroundWindow();
            EnumWindows((handle, _) =>
            {
                if (Describe(handle) is { } window)
                {
                    if (handle == front) window["front"] = true;
                    windows.Add(window);
                }

                return true;
            }, IntPtr.Zero);
            return windows;
        }

        /// <summary>A window the user can see, with a title, of another program than NexaCoder; null for the others.</summary>
        public static JsonObject? Describe(IntPtr handle)
        {
            if (!IsWindowVisible(handle) || IsCloaked(handle)) return null;
            var title = Text(GetWindowText, handle);
            var kind = Text(GetClassName, handle);
            if (title.Trim().Length == 0 && kind == DialogClass) title = "(message without a title)";
            if (title.Trim().Length == 0 || kind is "Progman" or "WorkerW") return null;
            GetWindowThreadProcessId(handle, out uint id);
            var path = PathOf(id);
            var program = path.Length > 0 ? Path.GetFileName(path) : NameOf(id);

            // Its own windows are what the user sees of this conversation, with the questions about approvals.
            if (program.StartsWith("nexacoder", StringComparison.OrdinalIgnoreCase)) return null;
            var window = new JsonObject { ["handle"] = handle.ToInt64(), ["title"] = title, ["program"] = program, ["path"] = path };
            if (IsIconic(handle)) window["minimized"] = true;
            if (IsHungAppWindow(handle)) window["hung"] = true;
            if (IsAbove(id)) window["admin"] = true;
            return window;
        }

        /// <summary>The dialog or message that has to be answered before this window takes anything; null when there is none.</summary>
        public static JsonObject? DialogOf(IntPtr handle)
        {
            if (IsWindowEnabled(handle)) return null;
            var dialog = GetLastActivePopup(handle);
            return dialog == handle || dialog == IntPtr.Zero ? null : Describe(dialog);
        }

        static string Text(Func<IntPtr, StringBuilder, int, int> read, IntPtr handle)
        {
            var text = new StringBuilder(MaxTitle);
            read(handle, text, text.Capacity);
            return text.ToString();
        }

        /// <summary>Windows 10 keeps closed Store apps as windows nobody sees.</summary>
        static bool IsCloaked(IntPtr handle) => DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

        static string PathOf(uint id)
        {
            var process = OpenProcess(0x1000, false, id); // PROCESS_QUERY_LIMITED_INFORMATION: also of a program that runs as administrator
            if (process == IntPtr.Zero) return "";
            try
            {
                var path = new StringBuilder(1024);
                int size = path.Capacity;
                return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : "";
            }
            finally
            {
                CloseHandle(process);
            }
        }

        static string NameOf(uint id)
        {
            try
            {
                using var process = Process.GetProcessById((int)id);
                return process.ProcessName + ".exe";
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return "unknown";
            }
        }

        /// <summary>Runs as administrator while this program does not: Windows then keeps its controls from others.</summary>
        static bool IsAbove(uint id)
        {
            var process = OpenProcess(0x1000, false, id);
            if (process == IntPtr.Zero) return true;
            try
            {
                if (!OpenProcessToken(process, 0x0008, out var token)) return Marshal.GetLastWin32Error() == 5;
                try
                {
                    return IsElevated(token) && OpenProcessToken(GetCurrentProcess(), 0x0008, out var own) && !Close(own, IsElevated(own));
                }
                finally
                {
                    CloseHandle(token);
                }
            }
            finally
            {
                CloseHandle(process);
            }
        }

        static bool IsElevated(IntPtr token) => GetTokenInformation(token, 20, out int elevated, sizeof(int), out _) && elevated != 0;

        static bool Close(IntPtr handle, bool answer)
        {
            CloseHandle(handle);
            return answer;
        }

        delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr handle);

        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr handle);

        [DllImport("user32.dll")]
        static extern bool IsWindowEnabled(IntPtr handle);

        [DllImport("user32.dll")]
        static extern IntPtr GetLastActivePopup(IntPtr handle);

        [DllImport("user32.dll")]
        internal static extern bool IsHungAppWindow(IntPtr handle);

        [DllImport("user32.dll")]
        internal static extern bool IsWindow(IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr handle, StringBuilder text, int size);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr handle, StringBuilder text, int size);

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr handle, out uint process);

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int size);

        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint access, bool inherit, uint process);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref int size);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll")]
        static extern bool GetTokenInformation(IntPtr token, int kind, out int value, int size, out int needed);
    }
}
