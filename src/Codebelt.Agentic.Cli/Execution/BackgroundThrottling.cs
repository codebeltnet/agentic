using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Agentic.Tooling.Execution;

/// <summary>
/// Exempts this process and its descendants from the power throttling that Windows chooses for processes without a visible
/// window, such as everything an agent host, service or hidden terminal starts. Windows documents that it ranks such
/// processes low and may prefer efficient cores and frequencies for them; how far it goes depends on the Windows version,
/// the power configuration and the processor. Where it confines them to the efficiency cores of a hybrid processor, those
/// cores saturate while the others idle, and no concurrency budget can correct it. The exemption (HighQoS) makes Windows
/// schedule the tree like the program in the foreground; priority, affinity and power settings stay as they were.
/// </summary>
/// <remarks>
/// Every executable calls <see cref="Initialize"/> first in its entry point, before it reads a command or starts a process,
/// so no command decides about scheduling. Each governs its own descendants and, when it ends, takes back only the
/// exemptions it gave. Governed trees nest without knowing of each other: an ancestor takes over what a nested one gives back.
/// Child processes do not inherit the setting, and most of them (<c>dotnet</c>, <c>git</c>, <c>pwsh</c>) are not ours to
/// change. So this process joins a job object, which its descendants inherit, and the job reports each new process.
/// The job has no limits and does not end its processes; the jobs of <see cref="ChildProcess"/> nest inside it. Windows does
/// not guarantee the reports: a process whose report is lost, or that ends first, simply stays system-managed.
/// </remarks>
internal static class BackgroundThrottling
{
    private static readonly Lock Gate = new();
    private static bool applied;
    private static Limitation? limitation;

    /// <summary>
    /// Governs this process and all its descendants, and writes a <c>[WARN]</c> line to stderr when Windows refuses. An
    /// efficiency preference is respected, which is no failure: only a program that asks with
    /// <paramref name="reportPolicy"/>, because its durations matter to maintainers, mentions it.
    /// </summary>
    public static void Initialize(string program, bool reportPolicy = false)
    {
        if (Warning(program, OptOutProcessTree(), reportPolicy) is { } warning)
        {
            Console.Error.WriteLine(warning);
        }
    }

    internal static string? Warning(string program, Limitation? limitation, bool reportPolicy) =>
        limitation is not null && (limitation.IsFailure || reportPolicy) ? $"[WARN] {program} | {limitation.Reason}" : null;

    /// <summary>
    /// Applies the exemption once per process. Returns why this process tree may still be throttled, or
    /// <see langword="null"/> when it is not, which includes every platform without this behavior.
    /// </summary>
    internal static Limitation? OptOutProcessTree()
    {
        // Windows 10 version 1709 introduced process power throttling.
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            return null;
        }

        lock (Gate)
        {
            if (!applied)
            {
                applied = true;
                limitation = Apply();
            }

            return limitation;
        }
    }

    /// <summary>
    /// The configured policy that asks for efficiency instead of speed, or <see langword="null"/> without one: the energy
    /// saver of Windows, or a throttling choice somebody made for this process, for example in Task Manager.
    /// </summary>
    internal static string? ExplicitPolicy(bool energySaverIsOn, bool processIsThrottledExplicitly)
    {
        if (energySaverIsOn)
        {
            return "Windows energy saver is on, so this run keeps the efficiency scheduling that Windows chooses.";
        }

        return processIsThrottledExplicitly ? "This process was put in efficiency mode, so its run keeps the scheduling that Windows chooses." : null;
    }

    /// <summary>The <see cref="ExplicitPolicy"/> that applies to this process now.</summary>
    [SupportedOSPlatform("windows10.0.16299")]
    internal static string? CurrentPolicy()
    {
        using var self = Process.GetCurrentProcess();
        return ExplicitPolicy(NativeMethods.IsEnergySaverOn(), NativeMethods.TryRead(self.SafeHandle, out var state) && state.IsThrottled);
    }

    /// <summary>Whether the process is explicitly exempt from execution-speed throttling. Always false on Windows 10, which cannot tell.</summary>
    internal static bool IsOptedOut(Process process) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299) && NativeMethods.TryRead(process.SafeHandle, out var state) && state.IsExempt;

    [SupportedOSPlatform("windows10.0.16299")]
    private static Limitation? Apply()
    {
        try
        {
            if (CurrentPolicy() is { } policy)
            {
                return new Limitation(policy, IsFailure: false);
            }

            using var self = Process.GetCurrentProcess();
            // An exemption that is already there does not show who gave it, nor that anybody covers the descendants.
            NativeMethods.Check(TryOptOut(self.SafeHandle, out _), "SetProcessInformation");
            var tree = new ProcessTree(self.SafeHandle);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => tree.ReturnSurvivorsToSystem();
            // Ctrl+C ends a process without ProcessExit, unless a command handles it, and then the run is ending as well.
            Console.CancelKeyPress += (_, _) => tree.ReturnSurvivorsToSystem();
            return null;
        }
        catch (Exception exception) when (exception is Win32Exception or TypeLoadException)
        {
            // A reduced Windows image can lack a function, which is a TypeLoadException; no command may fail for that.
            return new Limitation($"Windows may confine this run to efficiency cores because it has no visible window: {exception.Message}", IsFailure: true);
        }
    }

    /// <summary>Exempts a process unless it already has a setting of its own, which is a choice to keep.</summary>
    [SupportedOSPlatform("windows10.0.16299")]
    private static bool TryOptOut(SafeProcessHandle process, out bool changed)
    {
        changed = false;
        if (!NativeMethods.TryRead(process, out var state))
        {
            return false;
        }

        if (state.IsExempt || state.IsThrottled)
        {
            return true;
        }

        state.ControlMask |= NativeMethods.ExecutionSpeed;
        changed = NativeMethods.TryWrite(process, state);
        return changed;
    }

    /// <summary>Why the exemption does not apply: a configured preference that is respected, or a failure.</summary>
    internal sealed record Limitation(string Reason, bool IsFailure);

    /// <summary>The job that holds this process and its descendants, and the thread that exempts each one it reports.</summary>
    [SupportedOSPlatform("windows10.0.16299")]
    private sealed class ProcessTree : IDisposable
    {
        private readonly NativeMethods.KernelHandle _port;
        private readonly NativeMethods.KernelHandle? _job;

        /// <summary>The live processes below this one, and whether this process exempted them. Also the lock for all of this state.</summary>
        private readonly Dictionary<uint, bool> _members = [];
        private bool _ended;

        public ProcessTree(SafeProcessHandle self)
        {
            // Once set up, both handles live as long as this process: closing them releases the job without ending its processes.
            var port = NativeMethods.CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
            _port = new NativeMethods.KernelHandle(port);
            try
            {
                NativeMethods.Check(!_port.IsInvalid, "CreateIoCompletionPort");
                _job = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
                NativeMethods.Check(!_job.IsInvalid, "CreateJobObject");

                // A program that detaches a child from its job on purpose must still be able to.
                var limits = new NativeMethods.ExtendedLimits { Flags = NativeMethods.BreakawayOk };
                NativeMethods.Check(NativeMethods.SetInformationJobObject(_job, NativeMethods.JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<NativeMethods.ExtendedLimits>()), "SetInformationJobObject");
                var association = new NativeMethods.CompletionPort { Port = port };
                NativeMethods.Check(NativeMethods.SetInformationJobObject(_job, NativeMethods.JobObjectAssociateCompletionPortInformation, ref association, Marshal.SizeOf<NativeMethods.CompletionPort>()), "SetInformationJobObject");
                NativeMethods.Check(NativeMethods.AssignProcessToJobObject(_job, self), "AssignProcessToJobObject");
            }
            catch (Win32Exception)
            {
                Dispose();
                throw;
            }

            // The port keeps every report until it is read, so nothing that starts before the thread runs is missed.
            new Thread(Watch, maxStackSize: 256 * 1024) { IsBackground = true, Name = "background throttling" }.Start();
        }

        public void Dispose()
        {
            _job?.Dispose();
            _port.Dispose();
        }

        /// <summary>
        /// Gives the processes that outlive this one, such as a reusable MSBuild node or the compiler server, back to the
        /// system: the exemption is for this run, not for whatever they do next for somebody else.
        /// </summary>
        public void ReturnSurvivorsToSystem()
        {
            lock (_members)
            {
                // A report that is still queued must not exempt a survivor after this.
                _ended = true;
                foreach (var (processId, _) in _members.Where(member => member.Value))
                {
                    using var process = OpenMember(processId);
                    if (process is not null && NativeMethods.TryRead(process, out var state) && !state.IsThrottled)
                    {
                        state.ControlMask &= ~NativeMethods.ExecutionSpeed;
                        NativeMethods.TryWrite(process, state);
                    }
                }

                _members.Clear();
            }
        }

        private void Watch()
        {
            while (NativeMethods.GetQueuedCompletionStatus(_port, out var message, out _, out var value, NativeMethods.Infinite))
            {
                var processId = (uint)value.ToInt64();
                if (message is NativeMethods.ExitProcessMessage or NativeMethods.AbnormalExitProcessMessage)
                {
                    lock (_members)
                    {
                        _members.Remove(processId);

                        // The process that ended may have governed a tree of its own and given its survivors back.
                        foreach (var survivor in _members.Keys.ToArray())
                        {
                            Exempt(survivor);
                        }
                    }
                }
                else if (message == NativeMethods.NewProcessMessage && processId != Environment.ProcessId)
                {
                    lock (_members)
                    {
                        Exempt(processId);
                    }
                }
            }
        }

        private void Exempt(uint processId)
        {
            using var process = _ended ? null : OpenMember(processId);
            if (process is not null && TryOptOut(process, out var changed))
            {
                _members[processId] = changed || _members.GetValueOrDefault(processId);
            }
        }

        /// <summary>Opens a process of this job: one may have ended, and its id may name a stranger, before its report is read.</summary>
        private SafeProcessHandle? OpenMember(uint processId)
        {
            var process = NativeMethods.OpenProcess(NativeMethods.SetInformation | NativeMethods.QueryLimitedInformation, false, processId);
            if (!process.IsInvalid && NativeMethods.IsProcessInJob(process, _job!, out var member) && member)
            {
                return process;
            }

            process.Dispose();
            return null;
        }
    }

    [SupportedOSPlatform("windows10.0.16299")]
    private static class NativeMethods
    {
        public const uint ExecutionSpeed = 0x1;
        public const int JobObjectAssociateCompletionPortInformation = 7;
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint BreakawayOk = 0x800;
        public const uint NewProcessMessage = 6;
        public const uint ExitProcessMessage = 7;
        public const uint AbnormalExitProcessMessage = 8;
        public const uint SetInformation = 0x200;
        public const uint QueryLimitedInformation = 0x1000;
        public const uint Infinite = 0xFFFFFFFF;
        private const int ProcessPowerThrottling = 4;
        private const int InvalidParameter = 87;

        public static bool TryRead(SafeProcessHandle process, out PowerThrottling state)
        {
            state = new PowerThrottling { Version = 1 };
            if (GetProcessInformation(process, ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottling>()))
            {
                return true;
            }

            // Windows 10 accepts this setting but refuses to report it. It has no efficiency mode to respect either,
            // so the process counts as system-managed there.
            var isUnsupported = Marshal.GetLastPInvokeError() == InvalidParameter;
            state = new PowerThrottling { Version = 1 };
            return isUnsupported;
        }

        public static bool TryWrite(SafeProcessHandle process, PowerThrottling state) =>
            SetProcessInformation(process, ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottling>());

        public static bool IsEnergySaverOn() => GetSystemPowerStatus(out var status) && status.EnergySaver == 1;

        public static void Check(bool success, string operation)
        {
            if (!success)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new Win32Exception(error, $"{operation} failed ({error}): {Marshal.GetPInvokeErrorMessage(error)}");
            }
        }

        public sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public KernelHandle() : base(ownsHandle: true)
            {
            }

            public KernelHandle(IntPtr handle) : base(ownsHandle: true) => SetHandle(handle);

            protected override bool ReleaseHandle() => CloseHandle(handle);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool CloseHandle(IntPtr handle);
        }

        /// <summary>A control bit takes a mechanism from the system; its state bit then forces it on, or off when clear.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct PowerThrottling
        {
            public uint Version, ControlMask, StateMask;

            public readonly bool IsExempt => (ControlMask & ExecutionSpeed) != 0 && (StateMask & ExecutionSpeed) == 0;

            public readonly bool IsThrottled => (ControlMask & ExecutionSpeed) != 0 && (StateMask & ExecutionSpeed) != 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PowerStatus
        {
            public byte Line, Battery, Percent, EnergySaver;
            public int LifeTime, FullLifeTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct CompletionPort
        {
            public IntPtr Key, Port;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ExtendedLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
            public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessInformation(SafeProcessHandle process, int kind, ref PowerThrottling value, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(SafeProcessHandle process, int kind, ref PowerThrottling value, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out PowerStatus status);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr CreateIoCompletionPort(IntPtr file, IntPtr existing, UIntPtr key, uint threads);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetQueuedCompletionStatus(KernelHandle port, out uint message, out UIntPtr key, out IntPtr overlapped, uint milliseconds);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern KernelHandle CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(KernelHandle job, int kind, ref ExtendedLimits value, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(KernelHandle job, int kind, ref CompletionPort value, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(KernelHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool IsProcessInJob(SafeProcessHandle process, KernelHandle job, out bool result);
    }
}
