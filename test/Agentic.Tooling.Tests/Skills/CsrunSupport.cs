using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Paths and inputs shared by the dotnet-csrun tests.</summary>
internal static class Csrun
{
    public const string Image = "codebeltnet/csrun:10";

    public const string EnginePayload = "param([string]$ManifestJson)\n# v0.2.1\n[Console]::Write($ManifestJson)";

    public static string Root { get; } = SkillScript.Path("skills/dotnet-csrun");

    public static string EngineSha256 { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(EnginePayload))).ToLowerInvariant();

    public static string Fixture(string name) => File.ReadAllText(Path.Combine(Root, "evals", "files", name));

    /// <summary>Every eval fixture that carries a manifest source, by file name.</summary>
    public static IEnumerable<string> SourceFixtures() =>
        Directory.EnumerateFiles(Path.Combine(Root, "evals", "files"), "*.json")
            .Where(static path =>
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                return document.RootElement.TryGetProperty("source", out _);
            })
            .Select(Path.GetFileName)
            .OfType<string>()
            .Order(StringComparer.Ordinal);

    /// <summary>A stand-in engine file for wrappers generated with <c>--engine-path</c>; it is never executed.</summary>
    public static string WriteFakeEngine(TempDirectory directory)
    {
        var path = directory.File("csrun-fake.ps1");
        File.WriteAllText(path, "param([string]$ManifestJson)\n[Console]::Write($ManifestJson)", new UTF8Encoding(false));
        return path;
    }

    public static string Lf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}

/// <summary>
/// A loopback stand-in for the GitHub "latest release" API and its csrun.ps1 asset. <see cref="Mode"/> selects the API
/// answer: <c>ok</c>, <c>304</c>, <c>403</c> or <c>429</c>. Downloads always return the configured payload.
/// </summary>
internal sealed class MockReleaseServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private readonly string payload;
    private readonly string tag;
    private readonly string etag;
    private int apiCalls;
    private int downloadCalls;

    public MockReleaseServer(string payload, string digest, string tag = "v0.2.1", string etag = "\"etag-v0.2.1\"")
    {
        this.payload = payload;
        Digest = digest;
        this.tag = tag;
        this.etag = etag;
        listener.Start();
        loop = Task.Run(AcceptAsync);
    }

    public static MockReleaseServer ForEngine() => new(Csrun.EnginePayload, $"sha256:{Csrun.EngineSha256}");

    public string ReleaseUrl => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/releases/latest";

    public string Etag => etag;

    public string Mode { get; set; } = "ok";

    public string Digest { get; set; }

    public string? DownloadUrlOverride { get; set; }

    public string? DownloadRedirectLocation { get; set; }

    public int ApiCalls => Volatile.Read(ref apiCalls);

    public int DownloadCalls => Volatile.Read(ref downloadCalls);

    public string? LastIfNoneMatch { get; private set; }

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
            string? ifNoneMatch = null;
            string? header;
            while (!string.IsNullOrEmpty(header = await reader.ReadLineAsync(stop.Token)))
            {
                if (header.StartsWith("If-None-Match:", StringComparison.OrdinalIgnoreCase))
                {
                    ifNoneMatch = header["If-None-Match:".Length..].Trim();
                }
            }

            var path = requestLine.Split(' ') is [_, var target, ..] ? target : "/";
            if (path == "/download/csrun.ps1")
            {
                Interlocked.Increment(ref downloadCalls);
                if (!string.IsNullOrEmpty(DownloadRedirectLocation))
                {
                    await WriteRedirectAsync(stream, DownloadRedirectLocation);
                    continue;
                }
                await WriteAsync(stream, "200 OK", null, Encoding.UTF8.GetBytes(payload));
                continue;
            }

            Interlocked.Increment(ref apiCalls);
            LastIfNoneMatch = ifNoneMatch;
            switch (Mode)
            {
                case "304":
                    await WriteAsync(stream, "304 Not Modified", etag, []);
                    break;
                case "403" or "429":
                    await WriteAsync(stream, Mode == "403" ? "403 Forbidden" : "429 Too Many Requests", null, Encoding.UTF8.GetBytes("{\"message\":\"API rate limit exceeded\"}"));
                    break;
                default:
                    var baseUrl = ReleaseUrl[..ReleaseUrl.IndexOf("/releases/", StringComparison.Ordinal)];
                    var downloadUrl = DownloadUrlOverride ?? $"{baseUrl}/download/csrun.ps1";
                    var json = JsonSerializer.Serialize(new
                    {
                        tag_name = tag,
                        assets = new[] { new { name = "csrun.ps1", digest = Digest, browser_download_url = downloadUrl } },
                    });
                    await WriteAsync(stream, "200 OK", etag, Encoding.UTF8.GetBytes(json));
                    break;
            }
        }
    }

    private async Task WriteRedirectAsync(NetworkStream stream, string location)
    {
        var head = $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), stop.Token);
    }

    private async Task WriteAsync(NetworkStream stream, string status, string? etagHeader, byte[] body)
    {
        var head = new StringBuilder($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n");
        if (etagHeader is not null)
        {
            head.Append($"ETag: {etagHeader}\r\n");
        }

        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), stop.Token);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, stop.Token);
        }
    }
}
