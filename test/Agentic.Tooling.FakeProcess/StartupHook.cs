using System.Diagnostics;

/// <summary>
/// Named by <c>DOTNET_STARTUP_HOOKS</c>, this holds an unchanged .NET program after its work, until FAKE_PROCESS_HOLD=&lt;dir&gt;
/// contains <c>release</c>: a test can then inspect a program that would end within milliseconds. The runtime prescribes the
/// name, the missing namespace and the signature. The hold ends with the directory, or after a minute.
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        // For this program only, not for what it starts.
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
        var directory = Environment.GetEnvironmentVariable("FAKE_PROCESS_HOLD")!;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            PidFile.Write(Path.Combine(directory, Path.GetFileNameWithoutExtension(Environment.ProcessPath) + ".pid"), Environment.ProcessId);
            for (var held = Stopwatch.StartNew(); held.Elapsed < TimeSpan.FromMinutes(1) && Directory.Exists(directory) && !File.Exists(Path.Combine(directory, "release"));)
            {
                Thread.Sleep(20);
            }
        };
    }
}
