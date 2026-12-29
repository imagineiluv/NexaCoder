using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace NexaCoder.Tools.Word
{
    /// <summary>What Word said when it could not open or read a document.</summary>
    internal sealed class WordException : IOException
    {
        public WordException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Opens a document in Word itself, through its automation object: Word reads every format it knows, also the old .doc and
    /// files that only Word may open. A Word of our own, without a window, which is closed again; documents that the user has
    /// open are not touched. The document is opened read-only and without macros. Late bound: building needs no Office.
    /// </summary>
    internal static class WordAutomation
    {
        internal sealed class Result
        {
            /// <summary>The whole document as Open XML in one file; null when Word does not give it out.</summary>
            public string? Xml { get; set; }

            /// <summary>Its text only, when there is no <see cref="Xml"/>.</summary>
            public string? Text { get; set; }

            public int Pages { get; set; }
        }

        const string ProgId = "Word.Application";
        const string ProcessName = "WINWORD";

        // Values of Word's own enumerations.
        const int AlertsNone = 0, ForceDisableMacros = 3, DoNotSave = 0, StatisticPages = 2;

        /// <summary>One Word at a time.</summary>
        static readonly SemaphoreSlim Gate = new(1, 1);

        /// <summary>The process of our Word while it reads; else 0.</summary>
        static int _running;

        /// <summary>When NexaCoder ends in the middle of it, nobody would close that Word.</summary>
        static WordAutomation() => AppDomain.CurrentDomain.ProcessExit += (_, _) => End(Volatile.Read(ref _running));

        public static bool IsInstalled => Type.GetTypeFromProgID(ProgId) is not null;

        /// <summary>Opens the document, reads it and closes Word. Throws WordException with what Word said.</summary>
        public static Result Read(string path, TimeSpan time, CancellationToken cancellationToken)
        {
            Gate.Wait(cancellationToken);
            try
            {
                Result? result = null;
                Exception? error = null;
                using var done = new ManualResetEvent(false);
                var thread = new Thread(() =>
                {
                    try
                    {
                        result = ReadHere(path, id => Volatile.Write(ref _running, id));
                    }
                    catch (Exception ex)
                    {
                        error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                    }

                    try
                    {
                        done.Set();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Nobody waits any more.
                    }
                });
                thread.IsBackground = true;
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();

                if (WaitHandle.WaitAny(new[] { done, cancellationToken.WaitHandle }, time) != 0)
                {
                    bool ended = End(Volatile.Read(ref _running));
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new WordException($"Word did not finish in {time.TotalSeconds:0} seconds" + (ended ? "" : "; it may show a question in a window of its own"));
                }

                if (error is COMException or MissingMemberException or InvalidCastException or UnauthorizedAccessException) throw new WordException(error.Message.Trim());
                if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
                return result!;
            }
            finally
            {
                Volatile.Write(ref _running, 0);
                Gate.Release();
            }
        }

        static Result ReadHere(string path, Action<int> started)
        {
            using var patience = new Patience();
            var before = new HashSet<int>(Processes());
            var word = Activator.CreateInstance(Type.GetTypeFromProgID(ProgId, throwOnError: true)!)!;
            object? documents = null;
            object? document = null;
            try
            {
                // Which one is ours is only certain when no other Word was started at the same moment.
                var after = Processes().Where(p => !before.Contains(p)).ToList();
                if (after.Count == 1) started(after[0]);

                Set(word, "DisplayAlerts", AlertsNone);
                Set(word, "AutomationSecurity", ForceDisableMacros);
                documents = Get(word, "Documents")!;

                // With a password given Word fails instead of asking for one; a document without one ignores it.
                var none = Type.Missing;
                const string Password = "nexacoder";
                document = Call(documents, "Open", path, /* ConfirmConversions */ false, /* ReadOnly */ true, /* AddToRecentFiles */ false,
                    Password, Password, /* Revert */ false, none, none, none, none, /* Visible */ false, /* OpenAndRepair */ false, none, /* NoEncodingDialog */ true)
                    ?? throw new WordException("Word did not open the document");

                var result = new Result();
                Try(() => result.Pages = Convert.ToInt32(Call(document, "ComputeStatistics", StatisticPages), CultureInfo.InvariantCulture));

                // Automatic numbers ("2.1") are no text in the file. Word writes them out, in memory only.
                Try(() => Set(document, "TrackRevisions", false));
                Try(() => Call(document, "ConvertNumbersToText"));
                Try(() => result.Xml = Get(document, "WordOpenXML") as string);
                if (string.IsNullOrEmpty(result.Xml))
                {
                    var content = Get(document, "Content")!;
                    result.Xml = null;
                    result.Text = Get(content, "Text") as string ?? "";
                    Marshal.ReleaseComObject(content);
                }

                return result;
            }
            finally
            {
                if (document is not null) Try(() => Call(document, "Close", DoNotSave));

                // Windows may have given our Word a document that the user opened in the meantime: then it is theirs now.
                int others = 0;
                if (documents is not null) Try(() => others = Convert.ToInt32(Get(documents, "Count"), CultureInfo.InvariantCulture));
                if (others > 0) Try(() => Set(word, "Visible", true));
                else Try(() => Call(word, "Quit", DoNotSave));
                foreach (var o in new[] { document, documents, word }) if (o is not null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o);
            }
        }

        static int[] Processes()
        {
            var processes = Process.GetProcessesByName(ProcessName);
            var ids = processes.Select(p => p.Id).ToArray();
            foreach (var p in processes) p.Dispose();
            return ids;
        }

        /// <summary>Ends our Word when it does not answer. One that shows a window is left to the user.</summary>
        static bool End(int id)
        {
            if (id == 0) return false;
            try
            {
                using var process = Process.GetProcessById(id);
                if (!process.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase)) return true;
                if (process.MainWindowHandle != IntPtr.Zero) return false;
                process.Kill();
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                return true;
            }
        }

        /// <summary>For what the result is better with, but not worthless without.</summary>
        static void Try(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is TargetInvocationException or COMException or MissingMemberException or InvalidCastException)
            {
            }
        }

        static object? Get(object target, string name) => Invoke(target, name, BindingFlags.GetProperty);

        static void Set(object target, string name, object value) => Invoke(target, name, BindingFlags.SetProperty, value);

        static object? Call(object target, string name, params object[] args) => Invoke(target, name, BindingFlags.InvokeMethod, args);

        static object? Invoke(object target, string name, BindingFlags kind, params object[] args) =>
            target.GetType().InvokeMember(name, kind, null, target, args, CultureInfo.InvariantCulture);

        [ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IOleMessageFilter
        {
            [PreserveSig] int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr info);
            [PreserveSig] int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType);
            [PreserveSig] int MessagePending(IntPtr callee, int tickCount, int pendingType);
        }

        [DllImport("ole32.dll")]
        static extern int CoRegisterMessageFilter(IOleMessageFilter? filter, out IOleMessageFilter? previous);

        /// <summary>Asks again while Word is busy, which it is for a moment after it starts. For this thread.</summary>
        sealed class Patience : IOleMessageFilter, IDisposable
        {
            const int RetryLater = 2, LongestWait = 30_000, Pause = 200;

            public Patience() => CoRegisterMessageFilter(this, out _);

            public int HandleInComingCall(int callType, IntPtr caller, int tickCount, IntPtr info) => 0;

            public int RetryRejectedCall(IntPtr callee, int tickCount, int rejectType) => rejectType == RetryLater && tickCount < LongestWait ? Pause : -1;

            public int MessagePending(IntPtr callee, int tickCount, int pendingType) => 2;

            public void Dispose() => CoRegisterMessageFilter(null, out _);
        }
    }
}
