using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using System.Threading;
using NexaCoder.Core.Files;

namespace NexaCoder.Desktop.Services
{
    /// <summary>
    /// Drives running Visual Studio instances through their automation object (EnvDTE), which each one lists in the running
    /// object table as "!VisualStudio.DTE.17.0:&lt;process id&gt;". Late bound, so building needs no Visual Studio assembly.
    /// Calls block while Visual Studio is busy: run them off the UI thread.
    /// </summary>
    internal static class VisualStudioAutomation
    {
        static readonly Regex DteName = new(@"^!VisualStudio\.DTE\.(?<major>\d+)\.\d+:(?<pid>\d+)$", RegexOptions.CultureInvariant);

        // RPC_E_CALL_REJECTED and RPC_E_SERVERCALL_RETRYLATER: Visual Studio is busy (loading, a dialog is open); ask again.
        const int CallRejected = unchecked((int)0x80010001);
        const int RetryLater = unchecked((int)0x8001010A);

        // ItemOperations.OpenFile's view: the file's usual editor.
        const string PrimaryView = "{00000000-0000-0000-0000-000000000000}";

        /// <summary>One running Visual Studio: its automation object, version and process.</summary>
        public sealed class Instance : IDisposable
        {
            object? _dte;

            public Instance(object dte, int version, int processId)
            {
                _dte = dte;
                Version = version;
                ProcessId = processId;
            }

            /// <summary>The major version: 16 for Visual Studio 2019.</summary>
            public int Version { get; }

            public int ProcessId { get; }

            public object Dte => _dte ?? throw new ObjectDisposedException(nameof(Instance));

            /// <summary>The open solution's full path; "" when there is none or Visual Studio does not answer in time.</summary>
            public string Solution(TimeSpan patience)
            {
                try
                {
                    var solution = Get(Dte, "Solution", patience);
                    return solution is null ? "" : Get(solution, "FullName", patience) as string ?? "";
                }
                catch (Exception ex) when (ex is COMException or TargetInvocationException or InvalidComObjectException or MissingMemberException)
                {
                    return "";
                }
            }

            public void Dispose()
            {
                if (_dte is not null && Marshal.IsComObject(_dte)) Marshal.ReleaseComObject(_dte);
                _dte = null;
            }
        }

        /// <summary>The Visual Studio instances running now, as the running object table lists them; the caller disposes them.</summary>
        public static List<Instance> Running()
        {
            var found = new List<Instance>();
            if (NativeMethods.GetRunningObjectTable(0, out var table) != 0 || table is null) return found;
            IEnumMoniker? monikers = null;
            try
            {
                table.EnumRunning(out monikers);
                var one = new IMoniker[1];
                while (monikers.Next(1, one, IntPtr.Zero) == 0)
                {
                    var moniker = one[0];
                    try
                    {
                        if (NativeMethods.CreateBindCtx(0, out var context) != 0) continue;
                        string name;
                        try
                        {
                            moniker.GetDisplayName(context, null!, out name);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(context);
                        }

                        var match = DteName.Match(name ?? "");
                        if (match.Success && table.GetObject(moniker, out var dte) == 0 && dte is not null)
                        {
                            found.Add(new Instance(
                                dte,
                                int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture),
                                int.Parse(match.Groups["pid"].Value, CultureInfo.InvariantCulture)));
                        }
                    }
                    catch (COMException)
                    {
                        // An entry that went away while the table was read.
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(moniker);
                    }
                }
            }
            catch (COMException)
            {
                // The table could not be read: as if nothing ran.
            }
            finally
            {
                if (monikers is not null) Marshal.ReleaseComObject(monikers);
                Marshal.ReleaseComObject(table);
            }

            return found;
        }

        /// <summary>
        /// The instance whose solution fits <paramref name="file"/> best (see <see cref="Score"/>), if it scores at least
        /// <paramref name="minimumScore"/>; the first such one on a tie.
        /// </summary>
        public static Instance? Best(IReadOnlyList<Instance> instances, string file, string? root, int minimumScore, TimeSpan patience)
        {
            Instance? best = null;
            int bestScore = -1;
            foreach (var vs in instances)
            {
                // Asking for the solution is cheap unless the instance is busy; with one candidate and no minimum, skip it.
                int score = minimumScore == 0 && instances.Count == 1 ? 0 : Score(vs.Solution(patience), file, root);
                if (score > bestScore)
                {
                    best = vs;
                    bestScore = score;
                }
            }

            return bestScore >= minimumScore ? best : null;
        }

        /// <summary>
        /// How well a solution fits a file: 2 when the solution's folder holds the file, 1 when the solution and the project
        /// folder hold one another, else 0 (no solution, or another project's).
        /// </summary>
        public static int Score(string solution, string file, string? root)
        {
            if (string.IsNullOrEmpty(solution)) return 0;
            var folder = Path.GetDirectoryName(solution);
            if (string.IsNullOrEmpty(folder)) return 0;
            if (PathUtil.IsUnder(folder!, file)) return 2;
            if (root is not null && (PathUtil.IsUnder(root, folder!) || PathUtil.IsUnder(folder!, root))) return 1;
            return 0;
        }

        /// <summary>Waits for the Visual Studio started as <paramref name="processId"/> to list itself; null when it does not in time, or exits.</summary>
        public static Instance? WaitFor(int processId, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Instance? mine = null;
                foreach (var vs in Running())
                {
                    if (mine is null && vs.ProcessId == processId) mine = vs;
                    else vs.Dispose();
                }

                if (mine is not null) return mine;
                if (!IsRunning(processId)) return null;
                cancellationToken.WaitHandle.WaitOne(1000);
            }

            return null;
        }

        static bool IsRunning(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                return !process.HasExited;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                return false;
            }
        }

        /// <summary>Opens <paramref name="file"/> in <paramref name="vs"/>, puts the caret on <paramref name="line"/> (0: leaves it) and brings the window forward.</summary>
        public static void Open(Instance vs, string file, int line, TimeSpan patience)
        {
            var dte = vs.Dte;
            var operations = Get(dte, "ItemOperations", patience) ?? throw new COMException("Visual Studio has no ItemOperations.");
            Call(operations, "OpenFile", patience, file, PrimaryView);

            if (line > 0 && Get(dte, "ActiveDocument", patience) is { } document && Get(document, "Selection", patience) is { } selection)
            {
                try
                {
                    Call(selection, "GotoLine", patience, line, false);
                }
                catch (Exception ex) when (ex is COMException or TargetInvocationException or ArgumentException)
                {
                    // Past the end (a removed last line, or the file changed since): go to the end.
                    try
                    {
                        Call(selection, "EndOfDocument", patience, false);
                    }
                    catch (Exception again) when (again is COMException or TargetInvocationException)
                    {
                    }
                }
            }

            BringForward(vs, patience);
        }

        static void BringForward(Instance vs, TimeSpan patience)
        {
            try
            {
                if (Get(vs.Dte, "MainWindow", patience) is { } window) Call(window, "Activate", patience);
            }
            catch (Exception ex) when (ex is COMException or TargetInvocationException)
            {
            }

            try
            {
                using var process = Process.GetProcessById(vs.ProcessId);
                NativeMethods.BringToFront(process.MainWindowHandle, vs.ProcessId);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // It closed in the meantime.
            }
        }

        /// <summary>True when <paramref name="ex"/> means Visual Studio was too busy to answer.</summary>
        public static bool IsBusy(Exception ex)
        {
            var com = ex as COMException ?? ex.InnerException as COMException;
            return com is not null && (com.ErrorCode == CallRejected || com.ErrorCode == RetryLater);
        }

        static object? Get(object target, string name, TimeSpan patience) => Invoke(target, name, BindingFlags.GetProperty, patience, null);

        static object? Call(object target, string name, TimeSpan patience, params object[] arguments) =>
            Invoke(target, name, BindingFlags.InvokeMethod, patience, arguments);

        static object? Invoke(object target, string name, BindingFlags flags, TimeSpan patience, object[]? arguments)
        {
            var deadline = DateTime.UtcNow + patience;
            while (true)
            {
                try
                {
                    return target.GetType().InvokeMember(name, flags, null, target, arguments, CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (IsBusy(ex) && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(250);
                }
            }
        }
    }
}
