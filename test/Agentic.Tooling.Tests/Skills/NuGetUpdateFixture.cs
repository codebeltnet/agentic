using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Result of one run of the dotnet-nuget-update tool.</summary>
internal sealed record NuGetUpdateRun(int Code, string Output, string Error);

/// <summary>
/// Runs the built dotnet-nuget-update tool (<c>scripts/nuget-update.cs</c>) as a black box against repositories and feeds
/// in its own temporary folder. Feeds are local folders or a <see cref="FeedServer"/> on the loopback address, so no case
/// reaches nuget.org.
/// </summary>
internal sealed class NuGetUpdateFixture : IDisposable
{
    public const string CentralHeader = """
        <Project>
          <PropertyGroup>
            <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
          </PropertyGroup>
        """;

    private const string Tool = "nuget-update";
    private static readonly string DotnetRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;
    private readonly TempDirectory workspace = new();
    private readonly string[] app;
    private int folders;

    private NuGetUpdateFixture(string[] app) => this.app = app;

    public string Root => workspace.Path;

    public static Task<NuGetUpdateFixture> CreateAsync() => Task.FromResult(new NuGetUpdateFixture(AgenticCli.Command(Tool)));

    public static string Central(string items) => CentralHeader + "\n  <ItemGroup>\n" + string.Join('\n', items.Split('\n').Select(line => "    " + line.Trim())) + "\n  </ItemGroup>\n</Project>\n";

    public static JsonObject Update(string id, string? condition, string from, string to, string? sourceFile = null)
    {
        var update = new JsonObject { ["id"] = id, ["condition"] = condition, ["from"] = from, ["to"] = to };
        if (sourceFile is not null)
        {
            update["sourceFile"] = sourceFile;
        }

        return update;
    }

    public static JsonObject Ok(NuGetUpdateRun run)
    {
        Assert.True(run.Code == 0, $"exit {run.Code}: {run.Error}");
        Assert.True(run.Error.Contains("[COMPLETE]", StringComparison.Ordinal), $"no [COMPLETE] line: {run.Error}");
        try
        {
            return JsonNode.Parse(run.Output)!.AsObject();
        }
        catch (JsonException exception)
        {
            Assert.Fail($"stdout is not one JSON object ({exception.Message}): {run.Output}");
            throw;
        }
    }

    public static JsonNode Row(JsonNode audit, string id)
    {
        var row = audit["rows"]!.AsArray().SingleOrDefault(row => (string?)row!["id"] == id);
        Assert.True(row is not null, $"no single row for {id}: {audit["rows"]}");
        return row!;
    }

    public static List<string> Outcomes(JsonNode result) => [.. result["results"]!.AsArray().Select(item => (string)item!["outcome"]!)];

    public static List<string> Strings(JsonNode? node) => node is JsonArray array ? [.. array.Select(item => item!.GetValue<string>())] : [];

    public static JsonArray JsonStrings(IEnumerable<string> items) => new([.. items.Select(item => (JsonNode?)JsonValue.Create(item))]);

    public async Task<NuGetUpdateRun> ToolAsync(string[] arguments, CancellationToken token, Dictionary<string, string>? environment = null)
    {
        var startInfo = Git.CreateStartInfo(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", Root, [.. app, .. arguments]);
        startInfo.Environment["DOTNET_ROOT"] = DotnetRoot;
        foreach (var (key, value) in environment ?? [])
        {
            startInfo.Environment[key] = value;
        }

        var result = await Git.RunProcessAsync(startInfo, token);
        return new NuGetUpdateRun(result.Code, result.Output, result.Error);
    }

    /// <summary>
    /// Runs the tool while <paramref name="server"/> holds every feed answer, and releases them only once the tool's own
    /// progress file shows a heartbeat at least one second (the 1 s interval, above the tool's 0.9 x interval line
    /// threshold) after the first snapshot in which feed reading had begun. Nothing else prints while reads are held, so a
    /// heartbeat line is due by then unless --quiet or --no-heartbeat suppresses it. The wait is bounded.
    /// </summary>
    public async Task<NuGetUpdateRun> HeldUntilSilentAsync(FeedServer server, string progressFile, string[] arguments, CancellationToken token)
    {
        server.Hold();
        var tool = ToolAsync(arguments, token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            DateTime? readingSince = null;
            while (true)
            {
                Assert.False(tool.IsCompleted, $"the tool finished while its feed reads were held: {(tool.IsCompleted ? (await tool).Error : string.Empty)}");
                if (TryReadJson(progressFile) is { } snapshot && (int?)snapshot["counts"]?["total"] > 0)
                {
                    var updated = DateTime.Parse((string)snapshot["updatedUtc"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
                    readingSince ??= updated;
                    // A heartbeat refreshes the snapshot and names the active work "still ...", keeping the last event. Before
                    // the first read starts, work is counted but nothing is active, and the active list is empty.
                    var heartbeat = snapshot["active"] is JsonArray { Count: > 0 } active && ((string?)active[0]?["name"])?.StartsWith("still ", StringComparison.Ordinal) == true;
                    if (heartbeat && updated - readingSince >= TimeSpan.FromSeconds(1))
                    {
                        break;
                    }
                }

                try
                {
                    await Task.Delay(25, deadline.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Assert.Fail($"no silent heartbeat interval was recorded in {progressFile} within 60 s");
                }
            }
        }
        finally
        {
            server.Release();
        }

        return await tool;
    }

    /// <summary>A new folder holding the given files, relative path to content.</summary>
    public string Repo(Dictionary<string, string> files)
    {
        var directory = Path.Combine(Root, "repo-" + Interlocked.Increment(ref folders));
        foreach (var (relative, content) in files)
        {
            var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>A local folder feed: &lt;feed&gt;/&lt;lowercase id&gt;/index.json.</summary>
    public string Feed(Dictionary<string, string[]> packages) =>
        Repo(packages.ToDictionary(package => $"{package.Key}/index.json", package => new JsonObject { ["versions"] = JsonStrings(package.Value) }.ToJsonString()));

    public void Dispose() => workspace.Dispose();

    private static JsonNode? TryReadJson(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // The tool replaces the file atomically; a read that races the rename simply tries again.
            return null;
        }
    }
}

/// <summary>
/// A tiny HTTP/1.1 server on the loopback address. Each route answers with a status, a body and an optional delay; any
/// other path is a 404. It records the paths it was asked for and the most requests it held at once. A gated server
/// also holds every answer while <see cref="Hold"/> is in effect, until <see cref="Release"/>.
/// </summary>
internal sealed class FeedServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private readonly int delay;
    private readonly bool gated;
    private TaskCompletionSource released = CreateReleased();
    private int active;
    private int maximum;

    public FeedServer(int delayMilliseconds = 0, bool gated = false)
    {
        delay = delayMilliseconds;
        this.gated = gated;
        listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        loop = Task.Run(AcceptAsync);
    }

    public string Url { get; }

    public Dictionary<string, (int Status, string Body, int DelayMs)> Routes { get; } = new(StringComparer.Ordinal);

    /// <summary>Files served as they are, such as packages.</summary>
    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; private set; } = new();

    public void Package(string id, params string[] versions) => Routes[$"/flat/{id}/index.json"] = (200, new JsonObject { ["versions"] = NuGetUpdateFixture.JsonStrings(versions) }.ToJsonString(), delay);

    /// <summary>Holds every answer until <see cref="Release"/>.</summary>
    public void Hold()
    {
        if (!gated)
        {
            throw new InvalidOperationException("Only a gated feed server can hold its answers.");
        }

        Volatile.Write(ref released, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    public void Release() => Volatile.Read(ref released).TrySetResult();

    /// <summary>The most requests held at once since the last call; also clears the request log.</summary>
    public int TakeMaximum()
    {
        var value = Interlocked.Exchange(ref maximum, 0);
        Requests = new();
        return value;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        try
        {
            await loop;
        }
        catch (OperationCanceledException)
        {
        }

        stop.Dispose();
    }

    private static TaskCompletionSource CreateReleased()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completed.SetResult();
        return completed;
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => AnswerAsync(client));
        }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(stop.Token) ?? string.Empty;
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(stop.Token)))
                {
                }

                var path = requestLine.Split(' ') is [_, var target, ..] ? target : "/";
                Requests.Enqueue(path);
                var now = Interlocked.Increment(ref active);
                int seen;
                while ((seen = Volatile.Read(ref maximum)) < now && Interlocked.CompareExchange(ref maximum, now, seen) != seen)
                {
                }

                var file = Files.GetValueOrDefault(path);
                var (status, body, wait) = Routes.TryGetValue(path, out var route) ? route : (file is null ? 404 : 200, "not found", 0);
                try
                {
                    if (wait > 0)
                    {
                        await Task.Delay(wait, stop.Token);
                    }

                    if (gated)
                    {
                        await Volatile.Read(ref released).Task.WaitAsync(stop.Token);
                    }
                }
                finally
                {
                    // Leave the count before answering: a client that has its response may start its next read at once, and
                    // counting the answered read until its socket closes would report more reads at once than the client ran.
                    Interlocked.Decrement(ref active);
                }

                var bytes = file is null ? Encoding.UTF8.GetBytes(body) : await File.ReadAllBytesAsync(file, stop.Token);
                var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : status == 404 ? "Not Found" : "Error")}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), stop.Token);
                await stream.WriteAsync(bytes, stop.Token);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }
}
