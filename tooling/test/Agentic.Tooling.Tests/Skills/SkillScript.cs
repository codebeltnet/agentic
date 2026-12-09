using System.Net;
using System.Net.Sockets;
using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Result of running a distributed skill tool as a black box.</summary>
internal sealed record SkillScriptResult(int? ExitCode, string Stdout, string Stderr);

/// <summary>
/// Runs distributed skill tools exactly as an agent would, from the repository working tree, so that characterization
/// tests stay valid when a tool moves from PowerShell to a .NET file-based app.
/// </summary>
internal static class SkillScript
{
    public static string RepositoryRoot { get; } = LocateRepositoryRoot();

    public static string Path(string relative) => System.IO.Path.Combine(RepositoryRoot, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public static Task<SkillScriptResult> RunPwshAsync(string script, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken cancellationToken) =>
        RunAsync("pwsh", ["-NoProfile", "-NonInteractive", "-File", Path(script), .. arguments], workingDirectory, null, cancellationToken);

    public static async Task<SkillScriptResult> RunAsync(
        string fileName, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(fileName, arguments, workingDirectory, environment, TimeSpan.FromMinutes(5)),
            (line, isStderr) =>
            {
                lock (gate)
                {
                    (isStderr ? stderr : stdout).AppendLine(line);
                }
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        return new SkillScriptResult(outcome.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static string LocateRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, ".github", "workflows", "validate-skill-templates.yml")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("The repository root was not found above the test assembly.");
    }
}

/// <summary>A minimal HTTP/1.1 server on the loopback interface that serves fixed files and 404 for anything else.</summary>
internal sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly IReadOnlyDictionary<string, byte[]> files;
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;

    public LoopbackHttpServer(IReadOnlyDictionary<string, byte[]> files)
    {
        this.files = files;
        listener.Start();
        loop = Task.Run(AcceptAsync);
    }

    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

    public List<string> Requests { get; } = [];

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        try
        {
            await loop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(stop.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(stop.Token) ?? string.Empty;
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token)))
            {
            }

            var path = Uri.UnescapeDataString(requestLine.Split(' ') is [_, var target, ..] ? target : "/");
            lock (Requests)
            {
                Requests.Add(path);
            }

            var found = files.TryGetValue(path, out var body);
            body ??= Encoding.ASCII.GetBytes("not found");
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {(found ? "200 OK" : "404 Not Found")}\r\nContent-Type: application/octet-stream\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, stop.Token);
            await stream.WriteAsync(body, stop.Token);
        }
    }
}

/// <summary>
/// Builds a distributed file-based app once per test run and returns its assembly, so tests start it with
/// <c>dotnet &lt;assembly&gt;</c> instead of paying for <c>dotnet run --file</c> on every call.
/// </summary>
internal static class BuiltSkillApp
{
    // Each app is built once per test run, through the shared incremental build: an unchanged app (including its
    // #:include sources) is up to date in about a second instead of a cold multi-second build, and a changed one is
    // rebuilt. Different apps build concurrently, bounded because a file-based build is CPU and I/O heavy.
    private static readonly SemaphoreSlim Builds = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string>>> Built = new(StringComparer.Ordinal);

    public static Task<string> GetAsync(string relativeSource) =>
        Built.GetOrAdd(relativeSource, static key => new Lazy<Task<string>>(() => BuildAsync(key))).Value;

    private static async Task<string> BuildAsync(string relativeSource)
    {
        await Builds.WaitAsync().ConfigureAwait(false);
        try
        {
            var output = new StringBuilder();
            try
            {
                return await FileBasedAppBuild.BuildAsync(SkillScript.Path(relativeSource), line => { lock (output) { output.AppendLine(line); } }, TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (FileBasedAppBuildException exception)
            {
                throw new InvalidOperationException($"{exception.Message}{Environment.NewLine}{output}", exception);
            }
        }
        finally
        {
            Builds.Release();
        }
    }
}
