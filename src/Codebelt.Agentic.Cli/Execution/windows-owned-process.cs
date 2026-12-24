#nullable disable
using System;
using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Agentic.Evals;

// Suspend the initial thread until ownership is established. Inheriting
// only the three pipe handles prevents sibling arms from keeping pipes open.
public sealed class WindowsOwnedProcess : IDisposable
{
    private static readonly SearchValues<char> BatchUnsafeChars = SearchValues.Create("\"%\r\n\0");
    private static readonly SearchValues<char> BatchQuoteChars = SearchValues.Create(" \t&|<>^(),;=");
        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
            public short Show, ReservedSize;
            public IntPtr ReservedBytes, Input, Output, Error, Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, IntPtr name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits value, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, byte[] value, int size, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out JobLimits value, int size, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(SafeFileHandle thread);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        // Recorded compatibility exception (v0.14.0): this is the one place that depends on private runtime members.
        // Process.Start creates its children with handle inheritance on, under a runtime-internal lock that keeps one
        // start's inheritable pipe ends out of another start's child. The ends below are inheritable only while this
        // start holds the same lock: a Process.Start child that inherited them would hold the pipes open after this
        // child's whole tree had exited, which measurably broke concurrent run-action verification. .NET 10 uses the
        // monitor Process.s_createProcessLock, .NET 11 the reader-writer lock ProcessUtils.s_processStartLock. A runtime
        // that exposes neither is refused rather than started unserialized. WindowsOwnedProcessTest covers both runtimes.
#pragma warning disable S3011 // Recorded CODING_STANDARDS.md compatibility exception (v0.14.0): serializes with .NET 10/11 Process.Start lock so pipe handles cannot leak into concurrent children; covered by WindowsOwnedProcessTest.
        private static readonly object MonitorStartLock = typeof(Process)
            .GetField("s_createProcessLock", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        private static readonly ReaderWriterLockSlim ExclusiveStartLock = MonitorStartLock is null
            ? Type.GetType("System.Diagnostics.ProcessUtils, System.Diagnostics.Process")?
                .GetField("s_processStartLock", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as ReaderWriterLockSlim
            : null;
#pragma warning restore S3011

        internal static bool SerializesWithProcessStart => MonitorStartLock != null || ExclusiveStartLock != null;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(string application, [In, Out] char[] commandLine, IntPtr processAttributes,
            IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory,
            ref StartupInfo startup, out ProcessInfo info);

        private SafeFileHandle job;
        private Process process;
        public ProcessStartInfo StartInfo { get; set; }
        public StreamWriter StandardInput { get; private set; }
        public StreamReader StandardOutput { get; private set; }
        public StreamReader StandardError { get; private set; }
        public int Id => process.Id;
        public bool HasExited => process.HasExited;
        public int ExitCode => process.ExitCode;
        public bool WaitForExit(int milliseconds) => process.WaitForExit(milliseconds);
        public System.Threading.Tasks.Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);

        private static void Check(bool success, string operation)
        {
            if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), operation + " failed (" + Marshal.GetLastWin32Error() + ").");
        }

        // CreateProcessW cannot start a batch file (such as an npm command shim) as the application. It runs through the
        // command interpreter instead: /s strips only the outer pair of quotes, so the script path and its arguments keep
        // their own quoting. Inside quotes cmd treats & | < > ^ literally, but a quote, percent sign or line break cannot
        // be passed safely, so an argument carrying one is refused rather than reinterpreted.
        private static (string Application, string CommandLine) BuildCommandLine(ProcessStartInfo info)
        {
            var extension = Path.GetExtension(info.FileName);
            if (!extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                return (info.FileName, string.Join(" ", new[] { info.FileName }.Concat(info.ArgumentList).Select(Quote)));
            }

            var shell = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var parts = new[] { info.FileName }.Concat(info.ArgumentList).Select(QuoteForBatch);
            return (shell, "\"" + shell + "\" /d /s /c \"" + string.Join(" ", parts) + "\"");
        }

        private static string QuoteForBatch(string argument)
        {
            if (argument.AsSpan().IndexOfAny(BatchUnsafeChars) >= 0)
            {
                throw new ArgumentException("A batch file argument cannot safely carry a quote, percent sign or line break: " + argument);
            }

            if (argument.Length > 0 && argument.AsSpan().IndexOfAny(BatchQuoteChars) < 0)
            {
                return argument;
            }

            // A trailing backslash would escape the closing quote for the program the script starts.
            var trailing = argument.Length - argument.TrimEnd('\\').Length;
            return "\"" + argument + new string('\\', trailing) + "\"";
        }

        private static string Quote(string argument)
        {
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\') { slashes++; continue; }
                result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                result.Append(character);
                slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        public bool Start()
        {
            if (!SerializesWithProcessStart)
            {
                throw new PlatformNotSupportedException(
                    $"{RuntimeInformation.FrameworkDescription} exposes no Process.Start lock, so an owned child's pipes could leak into " +
                    "concurrently started processes. Run the tool on .NET 10 or .NET 11.");
            }

            var pipes = new AnonymousPipeServerStream[3];
            IntPtr list = IntPtr.Zero, handles = IntPtr.Zero, environment = IntPtr.Zero;
            bool initialized = false;
            try
            {
                // Inside the try, so a job that cannot be configured is closed here rather than held until Dispose.
                job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
                Check(!job.IsInvalid, "CreateJobObject");
                var limits = new JobLimits { Flags = 0x2000 }; // KILL_ON_JOB_CLOSE
                Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()), "SetInformationJobObject");
                // The handle list gives the child only these three ends, but a child of a concurrent Process.Start
                // inherits every inheritable handle. So the ends are inheritable only under the start lock, for the
                // CreateProcessW call, and the local copies close before the lock is released.
                pipes[0] = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
                pipes[1] = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
                pipes[2] = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
#pragma warning disable S3869 // Win32 PROC_THREAD_ATTRIBUTE_HANDLE_LIST requires a contiguous raw handle array; pipes stay rooted until finally closes the local copies after CreateProcessW.
                var clients = pipes.Select(pipe => pipe.ClientSafePipeHandle.DangerousGetHandle()).ToArray();
#pragma warning restore S3869
                IntPtr size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                list = Marshal.AllocHGlobal(size);
                Check(InitializeProcThreadAttributeList(list, 1, 0, ref size), "InitializeProcThreadAttributeList");
                initialized = true;
                handles = Marshal.AllocHGlobal(clients.Length * IntPtr.Size);
                Marshal.Copy(clients, 0, handles, clients.Length);
                Check(UpdateProcThreadAttribute(list, 0, (IntPtr)0x20002, handles,
                    (IntPtr)(clients.Length * IntPtr.Size), IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute");
                var startup = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfo>(), Flags = 0x100, // STARTF_USESTDHANDLES
                    Input = clients[0], Output = clients[1], Error = clients[2], Attributes = list
                };
                environment = Marshal.StringToHGlobalUni(string.Join("\0", StartInfo.Environment
                    .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => pair.Key + "=" + pair.Value)) + "\0\0");
                var (application, line) = BuildCommandLine(StartInfo);
                var commandLine = (line + '\0').ToCharArray();
                const uint flags = 0x08000000 | 0x00080000 | 0x00000400 | 0x00000004;
                ProcessInfo info;
                var locked = false;
                try
                {
                    if (MonitorStartLock is not null) Monitor.Enter(MonitorStartLock, ref locked);
                    else if (ExclusiveStartLock is not null) { ExclusiveStartLock.EnterWriteLock(); locked = true; }
                    foreach (var client in clients) Check(SetHandleInformation(client, 1, 1), "SetHandleInformation");
                    Check(CreateProcessW(application, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                        flags, environment, CurrentDirectory(StartInfo), ref startup, out info), "CreateProcessW");
                }
                finally
                {
                    foreach (var pipe in pipes) pipe.DisposeLocalCopyOfClientHandle();
                    if (locked && MonitorStartLock is not null) Monitor.Exit(MonitorStartLock);
                    else if (locked) ExclusiveStartLock.ExitWriteLock();
                }
                using (var nativeProcess = new SafeFileHandle(info.Process, true))
                using (var thread = new SafeFileHandle(info.Thread, true))
                {
                    try
                    {
                        Check(AssignProcessToJobObject(job, nativeProcess), "AssignProcessToJobObject");
                        process = Process.GetProcessById(info.ProcessId);
                        // Acquire the handle before a fast process can exit.
                        _ = process.SafeHandle;
                        var utf8 = new UTF8Encoding(false);
                        StandardInput = new StreamWriter(pipes[0], StartInfo.StandardInputEncoding ?? utf8) { AutoFlush = true };
                        StandardOutput = new StreamReader(pipes[1], StartInfo.StandardOutputEncoding ?? utf8);
                        StandardError = new StreamReader(pipes[2], StartInfo.StandardErrorEncoding ?? utf8);
                        Check(ResumeThread(thread) != uint.MaxValue, "ResumeThread");
                    }
                    catch
                    {
                        TerminateProcess(nativeProcess, 1);
                        throw;
                    }
                }
                return true;
            }
            catch
            {
                job?.Dispose();
                foreach (var pipe in pipes) pipe?.Dispose();
                process?.Dispose();
                throw;
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
                Marshal.FreeHGlobal(handles);
                Marshal.FreeHGlobal(environment);
            }
        }

        // CreateProcessW fails on an empty directory; Process.Start, like a null here, uses the current one.
        private static string CurrentDirectory(ProcessStartInfo startInfo) =>
            string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory;

        public void Kill(bool entireProcessTree) => Check(TerminateJobObject(job, 1), "TerminateJobObject");

        public void StopOwnedProcesses(int milliseconds)
        {
            Kill(true);
            // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION.ActiveProcesses is at byte 40.
            var accounting = new byte[48];
            var clock = Stopwatch.StartNew();
            do
            {
                Check(QueryInformationJobObject(job, 1, accounting, accounting.Length, IntPtr.Zero), "QueryInformationJobObject");
                if (BitConverter.ToUInt32(accounting, 40) == 0) return;
                Thread.Sleep(20);
            } while (clock.ElapsedMilliseconds < milliseconds);
            throw new TimeoutException("Windows job termination grace expired before all owned processes exited.");
        }

        // A console child's host process outlives it by a millisecond or two, so a timer-based wait costs every call a full
        // timer tick. Checks for up to 10 ms without sleeping; a caller waits asynchronously when this returns false.
        public bool HasDrainedPromptly()
        {
            var clock = Stopwatch.StartNew();
            var spinner = new SpinWait();
            while (QueryAccounting().ActiveProcesses > 0)
            {
                if (clock.ElapsedMilliseconds >= 10) return false;
                spinner.SpinOnce(sleep1Threshold: -1);
            }
            return true;
        }

        // Read-only accounting for the whole owned tree, used by measurement tooling. PeakJobMemory is the
        // peak committed (private) memory of all live job processes combined, not a working-set figure.
        public JobAccounting QueryAccounting()
        {
            var accounting = new byte[48];
            Check(QueryInformationJobObject(job, 1, accounting, accounting.Length, IntPtr.Zero), "QueryInformationJobObject");
            Check(QueryInformationJobObject(job, 9, out JobLimits limits, Marshal.SizeOf<JobLimits>(), IntPtr.Zero), "QueryInformationJobObject");
            return new JobAccounting(
                (ulong)limits.PeakJobMemory,
                BitConverter.ToUInt32(accounting, 36),
                BitConverter.ToUInt32(accounting, 40),
                TimeSpan.FromTicks(BitConverter.ToInt64(accounting, 0) + BitConverter.ToInt64(accounting, 8)));
        }

        public void Dispose()
        {
            job?.Dispose();
            try
            {
                StandardInput?.Dispose();
            }
            catch (IOException)
            {
                // Pipe may already be broken if the child process exited before Dispose.
            }
            StandardOutput?.Dispose();
            StandardError?.Dispose();
            process?.Dispose();
        }
    }

    public readonly struct JobAccounting
    {
        public JobAccounting(ulong peakJobCommitBytes, uint totalProcesses, uint activeProcesses, TimeSpan totalCpuTime)
        {
            PeakJobCommitBytes = peakJobCommitBytes;
            TotalProcesses = totalProcesses;
            ActiveProcesses = activeProcesses;
            TotalCpuTime = totalCpuTime;
        }

        public ulong PeakJobCommitBytes { get; }
        public uint TotalProcesses { get; }
        public uint ActiveProcesses { get; }
        public TimeSpan TotalCpuTime { get; }
    }
