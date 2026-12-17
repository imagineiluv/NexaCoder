using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NexaCoder.Desktop.Services
{
    /// <summary>Windows calls the app needs: the folder picker, a dark title bar, the taskbar button and bringing an editor forward.</summary>
    internal static class NativeMethods
    {
        /// <summary>Asks Windows 10 (20H1+) and 11 for a dark title bar; older versions ignore it.</summary>
        public static void UseDarkTitleBar(Window window)
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                int on = 1;
                // DWMWA_USE_IMMERSIVE_DARK_MODE is 20, and 19 on Windows 10 before 20H1.
                if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        /// <summary>The Windows folder dialog (the one Explorer uses); null when cancelled.</summary>
        public static string? PickFolder(Window owner, string? initialFolder)
        {
            var dialog = (IFileOpenDialog)new FileOpenDialog();
            try
            {
                dialog.GetOptions(out var options);
                dialog.SetOptions(options | FosPickFolders | FosForceFileSystem | FosNoChangeDir);
                dialog.SetTitle("Open a project folder");
                if (initialFolder is not null && System.IO.Directory.Exists(initialFolder))
                {
                    var iid = typeof(IShellItem).GUID;
                    if (SHCreateItemFromParsingName(initialFolder, IntPtr.Zero, ref iid, out var folder) == 0) dialog.SetFolder(folder);
                }

                int hr = dialog.Show(new WindowInteropHelper(owner).Handle);
                if (hr != 0) return null; // cancelled (0x800704C7) or failed
                dialog.GetResult(out var item);
                item.GetDisplayName(SigdnFileSysPath, out var path);
                return path;
            }
            finally
            {
                Marshal.ReleaseComObject(dialog);
            }
        }

        /// <summary>Flashes the taskbar button until the window is brought to the front: a task finished while it was in the background.</summary>
        public static void FlashTaskbar(Window window)
        {
            try
            {
                var info = new FlashInfo
                {
                    Size = (uint)Marshal.SizeOf(typeof(FlashInfo)),
                    Window = new WindowInteropHelper(window).Handle,
                    Flags = FlashTray | FlashTimerNoForeground,
                    Count = uint.MaxValue,
                };
                FlashWindowEx(ref info);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        /// <summary>
        /// Lets the program started next take the foreground. Windows gives it only to the program the user works in,
        /// so an editor opened from here would otherwise just flash in the taskbar.
        /// </summary>
        public static void AllowAnyForeground()
        {
            try
            {
                AllowSetForegroundWindow(AsfwAny);
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        /// <summary>Restores <paramref name="window"/> if minimized and brings it to the front.</summary>
        public static void BringToFront(IntPtr window, int processId)
        {
            if (window == IntPtr.Zero) return;
            try
            {
                AllowSetForegroundWindow(processId);
                if (IsIconic(window)) ShowWindow(window, SwRestore);
                SetForegroundWindow(window);
            }
            catch (EntryPointNotFoundException)
            {
            }
        }

        const int AsfwAny = -1;
        const int SwRestore = 9;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AllowSetForegroundWindow(int processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool ShowWindow(IntPtr window, int command);

        /// <summary>The running object table, where Visual Studio lists its automation object.</summary>
        [DllImport("ole32.dll")]
        public static extern int GetRunningObjectTable(int reserved, out System.Runtime.InteropServices.ComTypes.IRunningObjectTable table);

        [DllImport("ole32.dll")]
        public static extern int CreateBindCtx(int reserved, out System.Runtime.InteropServices.ComTypes.IBindCtx context);

        const uint FlashTray = 0x2;
        const uint FlashTimerNoForeground = 0xC;

        [StructLayout(LayoutKind.Sequential)]
        struct FlashInfo
        {
            public uint Size;
            public IntPtr Window;
            public uint Flags;
            public uint Count;
            public uint Timeout;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FlashWindowEx(ref FlashInfo info);

        const uint FosNoChangeDir = 0x8;
        const uint FosPickFolders = 0x20;
        const uint FosForceFileSystem = 0x40;
        const uint SigdnFileSysPath = 0x80058000;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IShellItem item);

        [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
        class FileOpenDialog
        {
        }

        // IModalWindow, IFileDialog and IFileOpenDialog methods in vtable order; only some are called.
        [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint count, IntPtr filters);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
            void AddPlace(IShellItem item, int place);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr filter);
            void GetResults(out IntPtr items);
            void GetSelectedItems(out IntPtr items);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid iid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint attributes);
            void Compare(IShellItem other, uint hint, out int order);
        }
    }
}
