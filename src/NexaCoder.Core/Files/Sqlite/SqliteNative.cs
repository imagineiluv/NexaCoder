using System;
using System.Runtime.InteropServices;

namespace NexaCoder.Core.Files.Sqlite
{
    /// <summary>
    /// The SQLite engine that is a part of Windows (10 and Server 2016 or newer): nothing to install and nothing to ship. Only
    /// the one in System32 is loaded, never a file of this name beside the program or in the repository.
    /// </summary>
    internal static class SqliteNative
    {
        const string Dll = "winsqlite3.dll";

        // The build for Windows has this convention; it only makes a difference in a 32-bit process.
        const CallingConvention Std = CallingConvention.StdCall;

        internal const int Ok = 0, Busy = 5, Locked = 6, Interrupted = 9, Row = 100, Done = 101;
        internal const int OpenReadOnly = 0x1, OpenReadWrite = 0x2, OpenCreate = 0x4, OpenUri = 0x40;
        internal const int LimitAttached = 7;
        internal const int ConfigDefensive = 1010, ConfigTrustedSchema = 1017;
        internal const int Integer = 1, Float = 2, Blob = 4, Null = 5;

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_close_v2(IntPtr db);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr sqlite3_errmsg16(IntPtr db);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_limit(IntPtr db, int id, int value);

        // A function with "..." in C has the convention of C.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_db_config(IntPtr db, int option, int on, out int now);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern void sqlite3_interrupt(IntPtr db);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_changes(IntPtr db);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_total_changes(IntPtr db);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_prepare16_v2(IntPtr db, IntPtr sql, int bytes, out IntPtr statement, out IntPtr tail);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_step(IntPtr statement);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_finalize(IntPtr statement);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_stmt_readonly(IntPtr statement);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_column_count(IntPtr statement);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr sqlite3_column_name16(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_column_type(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern long sqlite3_column_int64(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern double sqlite3_column_double(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr sqlite3_column_text16(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_column_bytes16(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_column_bytes(IntPtr statement, int column);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr sqlite3_backup_init(IntPtr destination, byte[] destinationName, IntPtr source, byte[] sourceName);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_backup_step(IntPtr backup, int pages);

        [DllImport(Dll, CallingConvention = Std, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int sqlite3_backup_finish(IntPtr backup);
    }
}
