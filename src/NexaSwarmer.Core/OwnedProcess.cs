using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace NexaSwarmer.Core
{
    /// <summary>Windows process lifetime containment, NOT a filesystem/network/security sandbox.
    /// The kernel assigns the process to the job atomically during creation, before any
    /// child code runs. No uncontained fallback on older Windows or incompatible host jobs.</summary>
    public sealed class OwnedProcess : IDisposable
    {
        readonly SafeFileHandle job;
        readonly AnonymousPipeServerStream? stdout, stderr;
        public Process Process { get; }
        public StreamReader? StandardOutput { get; }
        public StreamReader? StandardError { get; }

        static readonly HashSet<string> InheritedNames = new HashSet<string>(new[] {
            "SystemRoot","windir","SystemDrive","ComSpec","PATH","PATHEXT","TEMP","TMP",
            "USERPROFILE","HOMEDRIVE","HOMEPATH","APPDATA","LOCALAPPDATA","ProgramData",
            "ProgramFiles","ProgramFiles(x86)","ProgramW6432","CommonProgramFiles","CommonProgramFiles(x86)","CommonProgramW6432",
            "USERNAME","USERDOMAIN","COMPUTERNAME","PROCESSOR_ARCHITECTURE","NUMBER_OF_PROCESSORS","OS",
            "DOTNET_ROOT","DOTNET_ROOT(x86)","DOTNET_ROOT_X64","DOTNET_ROOT_X86","DOTNET_CLI_HOME","NUGET_PACKAGES",
            "NEXACODER_USER_DIR","NEXASWARMER_DATA_DIR","NoDefaultCurrentDirectoryInExePath"
        }, StringComparer.OrdinalIgnoreCase);

        public static bool IsReservedEnvironmentName(string name) => InheritedNames.Contains(name) || new[] { "GIT_TERMINAL_PROMPT", "MSBUILDDISABLENODEREUSE", "DOTNET_CLI_USE_MSBUILD_SERVER" }.Contains(name, StringComparer.OrdinalIgnoreCase);
        public static Dictionary<string,string> RestrictedEnvironment(IEnumerable<string>? excluded = null)
        {
            var denied = new HashSet<string>(excluded ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var result = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
                if (item.Key is string key && item.Value is string value && InheritedNames.Contains(key) && !denied.Contains(key))
                    result[key] = value;
            foreach (var pair in new[] { new KeyValuePair<string,string>("GIT_TERMINAL_PROMPT","0"),
                new KeyValuePair<string,string>("MSBUILDDISABLENODEREUSE","1"), new KeyValuePair<string,string>("DOTNET_CLI_USE_MSBUILD_SERVER","0") })
                if (!denied.Contains(pair.Key)) result[pair.Key] = pair.Value;
            return result;
        }

        OwnedProcess(SafeFileHandle job, Process process, AnonymousPipeServerStream? output, AnonymousPipeServerStream? error)
        {
            this.job = job; Process = process; stdout = output; stderr = error;
            if (output != null) StandardOutput = new StreamReader(output, Encoding.UTF8, true);
            if (error != null) StandardError = new StreamReader(error, Encoding.UTF8, true);
        }

        public static OwnedProcess Start(string executable, string[] arguments, string directory, IDictionary<string,string> environment, bool capture, Action<Process>? beforeResume = null)
        {
            if (!Path.IsPathRooted(executable) || !File.Exists(executable) || !Path.IsPathRooted(directory)) throw new ArgumentException("Absolute executable and working directory required.");
            if (environment.Any(p => p.Key.Length == 0 || p.Key.Contains("=") || p.Key.Contains("\0") || p.Value.Contains("\0")))
                throw new ArgumentException("Invalid process environment.");
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid) { job.Dispose(); throw Error("CreateJobObject"); }
            IntPtr attributes = IntPtr.Zero, jobs = IntPtr.Zero, handles = IntPtr.Zero, env = IntPtr.Zero;
            bool initialized = false, transferred = false;
            AnonymousPipeServerStream? output = null, error = null, input = null;
            Process? process = null;
            PROCESS_INFORMATION pi = default;
            try
            {
                var limit = new EXTENDED_LIMIT_INFORMATION { BasicLimitInformation = new BASIC_LIMIT_INFORMATION { LimitFlags = 0x2000 } }; // KILL_ON_JOB_CLOSE, no breakaway
                int length = Marshal.SizeOf(typeof(EXTENDED_LIMIT_INFORMATION));
                var info = Marshal.AllocHGlobal(length);
                try { Marshal.StructureToPtr(limit, info, false); if (!SetInformationJobObject(job, 9, info, (uint)length)) throw Error("SetInformationJobObject"); }
                finally { Marshal.FreeHGlobal(info); }

                IntPtr size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, capture ? 2 : 1, 0, ref size);
                if (size == IntPtr.Zero) throw Error("InitializeProcThreadAttributeList size");
                attributes = Marshal.AllocHGlobal(size);
                if (!InitializeProcThreadAttributeList(attributes, capture ? 2 : 1, 0, ref size)) throw Error("InitializeProcThreadAttributeList");
                initialized = true;
                jobs = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(jobs, job.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(0x0002000D), jobs, new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                    throw Error("Atomic job assignment is unavailable");
                var si = new STARTUPINFOEX { AttributeList = attributes, StartupInfo = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFOEX)) } };
                if (capture)
                {
                    output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                    error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                    input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                    si.StartupInfo.dwFlags = 0x100;
                    si.StartupInfo.hStdInput = input.ClientSafePipeHandle.DangerousGetHandle();
                    si.StartupInfo.hStdOutput = output.ClientSafePipeHandle.DangerousGetHandle();
                    si.StartupInfo.hStdError = error.ClientSafePipeHandle.DangerousGetHandle();
                    handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
                    Marshal.WriteIntPtr(handles, 0, si.StartupInfo.hStdInput);
                    Marshal.WriteIntPtr(handles, IntPtr.Size, si.StartupInfo.hStdOutput);
                    Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, si.StartupInfo.hStdError);
                    if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(0x00020002), handles, new IntPtr(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                        throw Error("Explicit standard-handle inheritance is unavailable");
                }
                env = Marshal.StringToHGlobalUni(string.Join("\0", environment.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Key + "=" + p.Value)) + "\0\0");
                var command = new StringBuilder(string.Join(" ", new[] { executable }.Concat(arguments).Select(Quote)));
                if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, capture, 0x08080404, env, directory, ref si, out pi))
                    throw Error("CreateProcess with atomic job assignment");
                output?.DisposeLocalCopyOfClientHandle(); error?.DisposeLocalCopyOfClientHandle();
                input?.DisposeLocalCopyOfClientHandle(); input?.Dispose(); input = null; // EOF on stdin
                process = Process.GetProcessById((int)pi.dwProcessId);
                _ = process.Handle; // retain a real process handle before a fast child exits
                beforeResume?.Invoke(process);
                if (ResumeThread(pi.hThread) == uint.MaxValue) throw Error("ResumeThread");
                var owner = new OwnedProcess(job, process, output, error);
                transferred = true;
                return owner;
            }
            finally
            {
                if (!transferred) { job.Dispose(); process?.Dispose(); output?.Dispose(); error?.Dispose(); }
                input?.Dispose();
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (initialized) DeleteProcThreadAttributeList(attributes);
                foreach (var ptr in new[] { attributes, jobs, handles, env }) if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
            }
        }

        public uint ActiveProcesses
        {
            get
            {
                if (!QueryInformationJobObject(job, 1, out var accounting, (uint)Marshal.SizeOf(typeof(BASIC_ACCOUNTING_INFORMATION)), IntPtr.Zero))
                    throw Error("QueryInformationJobObject");
                return accounting.ActiveProcesses;
            }
        }

        // Verify all descendants exited, not merely the root PID. Safe on normal completion too.
        public void StopAndWait(TimeSpan timeout)
        {
            if (ActiveProcesses > 0 && !TerminateJobObject(job, 1)) throw Error("TerminateJobObject");
            var timer = Stopwatch.StartNew();
            while (ActiveProcesses != 0)
            {
                if (timer.Elapsed >= timeout) throw new IOException("Owned job termination could not be verified.");
                Thread.Sleep(25);
            }
        }

        public void Dispose()
        {
            // Independent of exception/timeout paths, closing the sole non-inherited job handle
            // requests termination even after abrupt controller/worker process loss.
            job.Dispose();
            StandardOutput?.Dispose(); StandardError?.Dispose();
            stdout?.Dispose(); stderr?.Dispose(); Process.Dispose();
        }

        static Win32Exception Error(string operation) => new Win32Exception(Marshal.GetLastWin32Error(), operation);
        static string Quote(string value)
        {
            var b = new StringBuilder("\""); int n = 0;
            foreach (char c in value) { if (c == '\\') { n++; continue; } b.Append('\\', c == '"' ? n * 2 + 1 : n).Append(c); n = 0; }
            return b.Append('\\', n * 2).Append('"').ToString();
        }

        [StructLayout(LayoutKind.Sequential)] struct BASIC_LIMIT_INFORMATION
        { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
        [StructLayout(LayoutKind.Sequential)] struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
        [StructLayout(LayoutKind.Sequential)] struct EXTENDED_LIMIT_INFORMATION
        { public BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
        [StructLayout(LayoutKind.Sequential)] struct BASIC_ACCOUNTING_INFORMATION
        { public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime; public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct STARTUPINFO
        { public int cb; public IntPtr lpReserved, lpDesktop, lpTitle; public uint dwX,dwY,dwXSize,dwYSize,dwXCountChars,dwYCountChars,dwFillAttribute,dwFlags; public ushort wShowWindow, cbReserved2; public IntPtr lpReserved2,hStdInput,hStdOutput,hStdError; }
        [StructLayout(LayoutKind.Sequential)] struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr AttributeList; }
        [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess,hThread; public uint dwProcessId,dwThreadId; }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern SafeFileHandle CreateJobObject(IntPtr attributes,string? name);
        [DllImport("kernel32.dll", SetLastError=true)] static extern bool SetInformationJobObject(SafeFileHandle job,int type,IntPtr info,uint size);
        [DllImport("kernel32.dll", SetLastError=true)] static extern bool QueryInformationJobObject(SafeFileHandle job,int type,out BASIC_ACCOUNTING_INFORMATION info,uint size,IntPtr returned);
        [DllImport("kernel32.dll", SetLastError=true)] static extern bool TerminateJobObject(SafeFileHandle job,uint exitCode);
        [DllImport("kernel32.dll", SetLastError=true)] static extern bool InitializeProcThreadAttributeList(IntPtr list,int count,uint flags,ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError=true)] static extern bool UpdateProcThreadAttribute(IntPtr list,uint flags,IntPtr attribute,IntPtr value,IntPtr size,IntPtr previous,IntPtr returned);
        [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CreateProcess(string application,StringBuilder command,IntPtr processAttrs,IntPtr threadAttrs,bool inherit,uint flags,IntPtr environment,string directory,ref STARTUPINFOEX startup,out PROCESS_INFORMATION information);
        [DllImport("kernel32.dll", SetLastError=true)] static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    }
}
