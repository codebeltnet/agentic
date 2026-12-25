using System.Buffers.Binary;
using System.IO.Pipes;

/// <summary>
/// Named by <c>DOTNET_STARTUP_HOOKS</c>, this holds an unchanged .NET program at process exit until the test that started it
/// signals release over the named pipe named by <c>FAKE_PROCESS_HOLD_PIPE</c>. The runtime prescribes the type name, the
/// missing namespace and the signature. The synchronous <see cref="AppDomain.ProcessExit"/> callback blocks on an event-driven
/// pipe read rather than polling, and unblocks immediately on release, when the test closes the pipe or exits, or after a minute.
/// </summary>
internal static class StartupHook
{
    private static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(1);

    public static void Initialize()
    {
        // For this program only, not for what it starts.
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
        var pipeName = Environment.GetEnvironmentVariable("FAKE_PROCESS_HOLD_PIPE");
        if (string.IsNullOrEmpty(pipeName)) return;

        AppDomain.CurrentDomain.ProcessExit += (_, _) => HoldUntilReleased(pipeName);
    }

    private static void HoldUntilReleased(string pipeName)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect((int)MaxHold.TotalMilliseconds);

            var pidBytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(pidBytes, Environment.ProcessId);
            client.Write(pidBytes);
            client.Flush();

            // Wait on an overlapped pipe read so release, peer exit/close, or timeout unblocks immediately without polling.
            using var released = new ManualResetEventSlim(false);
            using var timeout = new CancellationTokenSource(MaxHold);
            _ = client.ReadAsync(new byte[1], timeout.Token).AsTask()
                .ContinueWith(_ => released.Set(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            released.Wait(MaxHold + TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // Peer vanished or closed the pipe before or during handoff; exit cleanly.
        }
    }
}
