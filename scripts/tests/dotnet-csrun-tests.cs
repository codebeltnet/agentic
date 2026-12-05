#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../skills/git-worktree-merge/scripts/GitProcess.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

// Black-box tests for skills/dotnet-csrun/scripts/sample-tools.cs and validate.cs.
if (args.Length < 3 || !File.Exists(args[0]) || !File.Exists(args[1]) || !Directory.Exists(args[2]))
{
    throw new ArgumentException("Pass <built sample-tools.dll> <built validate.dll> <skills/dotnet-csrun directory>.");
}

var sampleToolsApp = Path.GetFullPath(args[0]);
var validateApp = Path.GetFullPath(args[1]);
var root = Path.GetFullPath(args[2]);
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var checks = 0;
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));

var workRoot = Path.Combine(Path.GetTempPath(), "csrun-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workRoot);

void AssertTrue(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Interlocked.Increment(ref checks);
}

async Task<Git.Result> RunToolAsync(string appPath, params string[] toolArgs) =>
    await Git.RunProcessAsync(Git.CreateStartInfo(dotnet, workRoot, [appPath, .. toolArgs]), stop.Token);

async Task<JsonDocument> RunJsonAsync(params string[] toolArgs)
{
    var res = await RunToolAsync(sampleToolsApp, toolArgs);
    if (res.Code != 0) throw new InvalidOperationException($"sample-tools {string.Join(' ', toolArgs)} exited {res.Code}: {res.Error}");
    return JsonDocument.Parse(res.Output);
}

async Task<string> ExtractManifestAsync(string block)
{
    var file = Path.Combine(workRoot, $"block-{Guid.NewGuid():N}.ps1");
    File.WriteAllText(file, block, new UTF8Encoding(false));
    var res = await RunToolAsync(sampleToolsApp, "extract-manifest", "--block-file", file);
    if (res.Code != 0) throw new InvalidOperationException($"extract-manifest failed (exit {res.Code}): {res.Error}");
    return res.Output;
}

async Task<JsonDocument> IdentityAsync(string manifestJson)
{
    var file = Path.Combine(workRoot, $"manifest-{Guid.NewGuid():N}.json");
    File.WriteAllText(file, manifestJson, new UTF8Encoding(false));
    return await RunJsonAsync("identity", "--manifest-file", file);
}

async Task<JsonDocument> PairAsync(string manifestJson, string image, string? enginePath = null)
{
    var file = Path.Combine(workRoot, $"manifest-{Guid.NewGuid():N}.json");
    File.WriteAllText(file, manifestJson, new UTF8Encoding(false));
    List<string> toolArgs = ["pair", "--manifest-file", file, "--image", image];
    if (enginePath is not null) { toolArgs.Add("--engine-path"); toolArgs.Add(enginePath); }
    return await RunJsonAsync([.. toolArgs]);
}

try
{
    // 1. validate.cs --help no longer crashes (exit 0) and validates the skill tree cleanly.
    var validateHelp = await RunToolAsync(validateApp, "--help");
    AssertTrue(validateHelp.Code == 0 && validateHelp.Error.Contains("validate <skills/dotnet-csrun directory>", StringComparison.Ordinal), "validate.cs --help should exit 0 with usage on stderr.");
    var validateRun = await RunToolAsync(validateApp, root);
    AssertTrue(validateRun.Code == 0 && validateRun.Output.Contains("dotnet-csrun artifacts passed:", StringComparison.Ordinal), $"validate.cs failed: {validateRun.Error}");
    AssertTrue(validateRun.Error.Contains("[START]", StringComparison.Ordinal) && validateRun.Error.Contains("[COMPLETE]", StringComparison.Ordinal), "validate.cs should emit stderr observability lines.");

    // 2. Published standalone-example.md exact parity check.
    var fakeEngine = Path.Combine(workRoot, "csrun-fake.ps1");
    File.WriteAllText(fakeEngine, "param([string]$ManifestJson)\n[Console]::Write($ManifestJson)", new UTF8Encoding(false));

    var published = File.ReadAllText(Path.Combine(root, "references", "standalone-example.md"));
    var publishedBlocks = Regex.Matches(published, @"```powershell\r?\n(.*?)\r?\n```", RegexOptions.Singleline);
    var hostJson = File.ReadAllText(Path.Combine(root, "evals", "files", "standalone-host.json"));
    using var hostIdentity = await IdentityAsync(hostJson);
    using var hostPair = await PairAsync(hostJson, "codebeltnet/csrun:10");
    AssertTrue(publishedBlocks.Count == 2, "Standalone example must offer two independent blocks.");
    var expectedPairBlocks = new[] { hostPair.RootElement.GetProperty("Native").GetString()!, hostPair.RootElement.GetProperty("Docker").GetString()! };
    for (var i = 0; i < 2; i++)
    {
        var block = publishedBlocks[i].Groups[1].Value;
        AssertTrue(block.Replace("\r\n", "\n").TrimEnd('\n') == expectedPairBlocks[i].Replace("\r\n", "\n").TrimEnd('\n'), $"Published standalone block {i} drifted.");
        var extracted = await ExtractManifestAsync(block);
        using var extractedId = await IdentityAsync(extracted);
        AssertTrue(extractedId.RootElement.GetProperty("ManifestSha256").GetString() == hostIdentity.RootElement.GetProperty("ManifestSha256").GetString(), "Published standalone dependency/source parity failed.");
    }
    var publishedSource = Regex.Match(published, @"```csharp\r?\n(.*?)\r?\n```", RegexOptions.Singleline).Groups[1].Value;
    AssertTrue(publishedSource.Replace("\r\n", "\n") == hostIdentity.RootElement.GetProperty("Source").GetString()!.Replace("\r\n", "\n"), "Displayed C# differs from executed standalone source.");

    // 3. All eval fixtures round-trip identically through pair and extract-manifest.
    var fixtureFiles = Directory.EnumerateFiles(Path.Combine(root, "evals", "files"), "*.json").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
    var maxParallel = Math.Clamp(Environment.ProcessorCount, 2, 4);
    await Parallel.ForEachAsync(fixtureFiles, new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = stop.Token }, async (file, _) =>
    {
        var json = File.ReadAllText(file);
        using var itemDoc = JsonDocument.Parse(json);
        if (!itemDoc.RootElement.TryGetProperty("source", out var srcProp)) return;
        using var pair = await PairAsync(json, "codebeltnet/csrun:10", fakeEngine);
        var expectedSha = pair.RootElement.GetProperty("ManifestSha256").GetString()!;
        foreach (var transport in new[] { "Native", "Docker" })
        {
            var block = pair.RootElement.GetProperty(transport).GetString()!;
            AssertTrue(block.StartsWith("& {\n", StringComparison.Ordinal) && block.TrimEnd().EndsWith("\n}", StringComparison.Ordinal), $"Complete wrapper is not one outer script block: {Path.GetFileName(file)}");
            var extracted = await ExtractManifestAsync(block);
            using var actual = await IdentityAsync(extracted);
            AssertTrue(actual.RootElement.GetProperty("ManifestSha256").GetString() == expectedSha, $"Manifest semantics drifted: {Path.GetFileName(file)}");
            AssertTrue(actual.RootElement.GetProperty("Source").GetString() == srcProp.GetString(), $"Source drifted: {Path.GetFileName(file)}");
        }
    });

    // 4. Special characters, canonical key ordering, sensitivity, divergence, and literal-only extraction.
    var specialSource = "using System;\r\nConsole.WriteLine(\"\"\"\r\n'@\r\n$value æøå 世界 \"C#\"\r\n\"\"\" );";
    var specialObj = new JsonObject
    {
        ["schemaVersion"] = 1,
        ["mode"] = "console",
        ["framework"] = "net10.0",
        ["source"] = specialSource,
        ["sdk"] = "Microsoft.NET.Sdk.Web",
        ["frameworkReferences"] = new JsonArray("Microsoft.AspNetCore.App"),
        ["dependsOn"] = new JsonArray("xunit.v3@4.0.3"),
    };
    using var specialPair = await PairAsync(specialObj.ToJsonString(), "codebeltnet/csrun:10");
    var specialExtracted = await ExtractManifestAsync(specialPair.RootElement.GetProperty("Native").GetString()!);
    using var specialExtractedId = await IdentityAsync(specialExtracted);
    AssertTrue(specialExtractedId.RootElement.GetProperty("Source").GetString() == specialSource, "Special source text was corrupted.");

    var baseManifestSha = specialPair.RootElement.GetProperty("ManifestSha256").GetString()!;
    var baseSourceSha = specialPair.RootElement.GetProperty("SourceSha256").GetString()!;

    async Task AssertIdentityChanges(Action<JsonObject> mutate, string property, string message)
    {
        var clone = specialObj.DeepClone().AsObject();
        mutate(clone);
        using var id = await IdentityAsync(clone.ToJsonString());
        AssertTrue(id.RootElement.GetProperty(property).GetString() != (property == "SourceSha256" ? baseSourceSha : baseManifestSha), message);
    }

    await Task.WhenAll(
        AssertIdentityChanges(o => o["source"] = specialSource + " ", "SourceSha256", "Changed source reused an identity."),
        AssertIdentityChanges(o => o["framework"] = "net11.0", "ManifestSha256", "Changed framework reused an identity."),
        AssertIdentityChanges(o => o["dependsOn"] = new JsonArray("xunit.v3@4.0.4"), "ManifestSha256", "Changed dependencies reused an identity."),
        AssertIdentityChanges(o => o["sdk"] = "Microsoft.NET.Sdk", "ManifestSha256", "Changed SDK reused an identity."),
        AssertIdentityChanges(o => o["frameworkReferences"] = new JsonArray(), "ManifestSha256", "Changed references reused an identity."));

    var consoleJson = File.ReadAllText(Path.Combine(root, "evals", "files", "console.json"));
    using var consolePair = await PairAsync(consoleJson, "codebeltnet/csrun:10", fakeEngine);
    var consoleSource = JsonDocument.Parse(consoleJson).RootElement.GetProperty("source").GetString()!;
    var reordered = new JsonObject { ["source"] = consoleSource, ["mode"] = "console", ["schemaVersion"] = 1, ["framework"] = "net10.0" }.ToJsonString();
    using var reorderedId = await IdentityAsync(reordered);
    AssertTrue(reorderedId.RootElement.GetProperty("ManifestSha256").GetString() == consolePair.RootElement.GetProperty("ManifestSha256").GetString(), "Property order or JSON whitespace changed semantic identity.");

    var diverged = consolePair.RootElement.GetProperty("Docker").GetString()!.Replace("WriteLine(42)", "WriteLine(43)", StringComparison.Ordinal);
    using var divergedId = await IdentityAsync(await ExtractManifestAsync(diverged));
    AssertTrue(divergedId.RootElement.GetProperty("SourceSha256").GetString() != consolePair.RootElement.GetProperty("SourceSha256").GetString(), "Wrapper divergence went undetected.");

    // Nonliteral and multiple $manifest assignments must fail closed.
    var nonLiteral = await RunToolAsync(sampleToolsApp, "extract-manifest", "--block", "$manifest = $(throw \"must never execute\")");
    AssertTrue(nonLiteral.Code != 0, "Nonliteral wrapper was accepted.");
    var multipleFile = Path.Combine(workRoot, "multiple.ps1");
    File.WriteAllText(multipleFile, consolePair.RootElement.GetProperty("Native").GetString()! + "\n$manifest = '{}'", new UTF8Encoding(false));
    var multiple = await RunToolAsync(sampleToolsApp, "extract-manifest", "--block-file", multipleFile);
    AssertTrue(multiple.Code != 0, "Multiple manifest assignments were accepted.");

    // Wrapper transport and test verification markers.
    AssertTrue(consolePair.RootElement.GetProperty("Docker").GetString()!.Contains("$containerInput | & docker run --rm -i", StringComparison.Ordinal), "Docker no longer streams the manifest.");
    AssertTrue(consolePair.RootElement.GetProperty("Native").GetString()!.Contains("'-ManifestJson'", StringComparison.Ordinal), "Native invocation no longer uses -ManifestJson.");

    var testManifest = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "test", ["source"] = "using Xunit;" }.ToJsonString();
    using var testPair = await PairAsync(testManifest, "codebeltnet/csrun:10", fakeEngine);
    using var remotePair = await PairAsync(testManifest, "codebeltnet/csrun:10");
    foreach (var transport in new[] { "Native", "Docker" })
    {
        var remoteText = remotePair.RootElement.GetProperty(transport).GetString()!;
        AssertTrue(remoteText.Contains("releases/latest", StringComparison.Ordinal) && remoteText.Contains("Get-FileHash", StringComparison.Ordinal), $"{transport} does not verify latest release asset.");
        var localText = testPair.RootElement.GetProperty(transport).GetString()!;
        AssertTrue(localText.Contains("Assert-CsrunTestOutput", StringComparison.Ordinal), $"{transport} lacks generated verification.");
        AssertTrue(!Regex.IsMatch(localText, "RequirePassingTests|ManifestStdin"), $"{transport} uses undocumented parameters.");
        AssertTrue(await ExtractManifestAsync(localText) == testPair.RootElement.GetProperty("ManifestJson").GetString(), $"{transport} changed manifest v1.");
    }
    var remoteDocker = remotePair.RootElement.GetProperty("Docker").GetString()!;
    AssertTrue(remoteDocker.Contains("--entrypoint pwsh", StringComparison.Ordinal) && remoteDocker.Contains("WriteAllBytes($enginePath, $engineBytes)", StringComparison.Ordinal) && remoteDocker.Contains("& $enginePath -ManifestJson", StringComparison.Ordinal), "Docker does not execute the verified release asset.");

    // 5. replace-region preserves encoding, BOM, CRLF, and rejects stale regions.
    var repairOriginal = File.ReadAllText(Path.Combine(root, "evals", "files", "repair.md")).Replace("\r\n", "\n").Replace("\n", "\r\n");
    await Task.WhenAll(new Encoding[] { new UTF8Encoding(true), new UTF8Encoding(false), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true) }.Select(async encoding =>
    {
        var samplePath = Path.Combine(workRoot, $"sample-{Guid.NewGuid():N}.md");
        File.WriteAllText(samplePath, repairOriginal, encoding);
        const string oldText = "Console.WriteLine(DateTime.UnixEpoch.Year)";
        const string newText = "Console.WriteLine(DateTime.UnixEpoch.Year);";
        var start = repairOriginal.IndexOf(oldText, StringComparison.Ordinal);
        var replace = await RunToolAsync(sampleToolsApp, "replace-region", "--path", samplePath, "--start", start.ToString(), "--expected-source", oldText, "--replacement-source", newText);
        AssertTrue(replace.Code == 0, $"replace-region failed: {replace.Error}");
        var expected = repairOriginal.Replace(oldText, newText, StringComparison.Ordinal);
        var expectedBytes = encoding.GetPreamble().Concat(encoding.GetBytes(expected)).ToArray();
        AssertTrue(expectedBytes.SequenceEqual(File.ReadAllBytes(samplePath)), "Repair changed surrounding content, BOM, encoding, or CRLF.");

        var snapshot = File.ReadAllBytes(samplePath);
        var stale = await RunToolAsync(sampleToolsApp, "replace-region", "--path", samplePath, "--start", start.ToString(), "--expected-source", "stale source", "--replacement-source", newText);
        AssertTrue(stale.Code != 0, "A stale repair overwrote source.");
        AssertTrue(snapshot.SequenceEqual(File.ReadAllBytes(samplePath)), "Rejected repair modified the document.");
    }));

    // 6. Offline loopback HTTP tests for resolve-engine: caching, TTL, ETag 304, 403/429 fallback, tamper, bad digest, symlink/ACL checks, progress file & overlap guard.
    var enginePayloadV1 = "param([string]$ManifestJson)\n# v0.2.1\n[Console]::Write($ManifestJson)";
    var engineShaV1 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(enginePayloadV1))).ToLowerInvariant();
    await using var server = new MockReleaseServer(enginePayloadV1, $"sha256:{engineShaV1}", "v0.2.1", "\"etag-v0.2.1\"");
    var cacheDir = Path.Combine(workRoot, "cache");
    var progressPath = Path.Combine(workRoot, "resolve-progress.json");

    var firstRun = await RunToolAsync(sampleToolsApp, "resolve-engine", "--cache-directory", cacheDir, "--release-api-url", $"{server.BaseUrl}/releases/latest", "--progress-file", progressPath);
    AssertTrue(firstRun.Code == 0, $"Initial resolve-engine failed: {firstRun.Error}");
    AssertTrue(firstRun.Error.Contains("[START]", StringComparison.Ordinal) && firstRun.Error.Contains("[COMPLETE]", StringComparison.Ordinal), "resolve-engine did not emit stderr progress lines.");
    using var firstDoc = JsonDocument.Parse(firstRun.Output);
    var firstPath = firstDoc.RootElement.GetProperty("Path").GetString()!;
    var firstSha = firstDoc.RootElement.GetProperty("Sha256").GetString()!;
    AssertTrue(firstDoc.RootElement.GetProperty("Source").GetString() == "GitHub" && firstDoc.RootElement.GetProperty("Tag").GetString() == "v0.2.1" && firstSha == engineShaV1.ToUpperInvariant(), "Initial resolve-engine did not fetch and verify release.");
    AssertTrue(server.ApiCalls == 1 && server.DownloadCalls == 1, "Initial resolve-engine made unexpected network calls.");
    using (var progDoc = JsonDocument.Parse(File.ReadAllText(progressPath)))
    {
        AssertTrue(progDoc.RootElement.GetProperty("state").GetString() == "succeeded", "resolve-engine progress file did not record succeeded state.");
    }

    // Warm cache hit without hitting server.
    using var secondDoc = await RunJsonAsync("resolve-engine", "--cache-directory", cacheDir, "--release-api-url", $"{server.BaseUrl}/releases/latest", "--quiet", "--no-heartbeat");
    AssertTrue(secondDoc.RootElement.GetProperty("Source").GetString() == "Cache" && secondDoc.RootElement.GetProperty("Path").GetString() == firstPath && secondDoc.RootElement.GetProperty("Sha256").GetString() == firstSha, "Warm cache call did not reuse verified engine.");
    AssertTrue(server.ApiCalls == 1 && server.DownloadCalls == 1, "Warm cache call still hit server.");

    // ETag 304 Not Modified revalidation.
    server.Mode = "304";
    using var revalidated = await RunJsonAsync("resolve-engine", "--cache-directory", cacheDir, "--force-refresh", "--release-api-url", $"{server.BaseUrl}/releases/latest");
    AssertTrue(revalidated.RootElement.GetProperty("Source").GetString() == "NotModified" && server.LastIfNoneMatch == "\"etag-v0.2.1\"", "ForceRefresh did not revalidate with cached ETag.");
    AssertTrue(server.ApiCalls == 2 && server.DownloadCalls == 1, "HTTP 304 re-downloaded csrun.ps1 unnecessarily.");

    // Rate-limit 403/429 fallback to verified cache with warning.
    foreach (var code in new[] { "403", "429" })
    {
        server.Mode = code;
        var fb = await RunToolAsync(sampleToolsApp, "resolve-engine", "--cache-directory", cacheDir, "--force-refresh", "--release-api-url", $"{server.BaseUrl}/releases/latest");
        AssertTrue(fb.Code == 0 && fb.Error.Contains("[WARNING]", StringComparison.Ordinal), $"HTTP {code} did not fall back cleanly with warning.");
        using var fbDoc = JsonDocument.Parse(fb.Output);
        AssertTrue(fbDoc.RootElement.GetProperty("Source").GetString() == "StaleCacheFallback" && fbDoc.RootElement.GetProperty("Sha256").GetString() == firstSha, $"HTTP {code} fallback returned wrong payload.");
    }

    // Rate-limit cold cache fails closed.
    server.Mode = "403";
    var coldLimit = await RunToolAsync(sampleToolsApp, "resolve-engine", "--cache-directory", Path.Combine(workRoot, "empty-cache"), "--release-api-url", $"{server.BaseUrl}/releases/latest");
    AssertTrue(coldLimit.Code != 0, "Rate-limited cold cache succeeded unexpectedly.");

    // Tampered cache file is re-fetched.
    server.Mode = "ok";
    File.WriteAllText(firstPath, "# tampered", new UTF8Encoding(false));
    using var repaired = await RunJsonAsync("resolve-engine", "--cache-directory", cacheDir, "--release-api-url", $"{server.BaseUrl}/releases/latest");
    AssertTrue(repaired.RootElement.GetProperty("Source").GetString() == "GitHub" && server.DownloadCalls == 2 && File.ReadAllText(firstPath) == enginePayloadV1, "Tampered cache file was trusted instead of re-fetched.");

    // Checksum mismatch fails without leaving csrun.ps1 behind.
    var badCacheDir = Path.Combine(workRoot, "bad-digest");
    server.Digest = "sha256:" + new string('0', 64);
    var badRes = await RunToolAsync(sampleToolsApp, "resolve-engine", "--cache-directory", badCacheDir, "--release-api-url", $"{server.BaseUrl}/releases/latest");
    AssertTrue(badRes.Code != 0 && !File.Exists(Path.Combine(badCacheDir, "csrun.ps1")), "Checksum mismatch was accepted or left csrun.ps1 behind.");
    server.Digest = $"sha256:{engineShaV1}";

    // Progress file overlap with cache directory rejected.
    var overlapRes = await RunToolAsync(sampleToolsApp, "resolve-engine", "--cache-directory", cacheDir, "--progress-file", Path.Combine(cacheDir, "engine.json"));
    AssertTrue(overlapRes.Code == 2, $"Progress file overlapping cache directory should exit 2, got {overlapRes.Code}");

    // Symlink / junction cache directory rejected.
    var linkedCacheDir = Path.Combine(workRoot, "linked-cache");
    if (OperatingSystem.IsWindows())
    {
        var linkStart = Git.CreateStartInfo("pwsh", workRoot, ["-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path $env:CSRUN_LINK_PATH -Target $env:CSRUN_LINK_TARGET | Out-Null"]);
        linkStart.Environment["CSRUN_LINK_PATH"] = linkedCacheDir;
        linkStart.Environment["CSRUN_LINK_TARGET"] = cacheDir;
        var linkRes = await Git.RunProcessAsync(linkStart, stop.Token);
        AssertTrue(linkRes.Code == 0 && (File.GetAttributes(linkedCacheDir) & FileAttributes.ReparsePoint) != 0, $"Failed to create Windows junction for test: {linkRes.Output} {linkRes.Error}");
    }
    else
    {
        Directory.CreateSymbolicLink(linkedCacheDir, cacheDir);
    }
    var linkedRes = await RunToolAsync(sampleToolsApp, "resolve-engine", "--cache-directory", linkedCacheDir, "--release-api-url", $"{server.BaseUrl}/releases/latest");
    AssertTrue(linkedRes.Code != 0, "Linked cache directory was accepted.");

    if (OperatingSystem.IsWindows())
    {
        await RunWindowsAclChecksAsync(cacheDir, server);
    }

    Console.Out.WriteLine($"dotnet-csrun sample tools passed: {checks} checks (offline transport doubles are not sample verification).");
    return 0;
}
finally
{
    if (Directory.Exists(workRoot))
    {
        try { Directory.Delete(workRoot, recursive: true); } catch { }
    }
}

[SupportedOSPlatform("windows")]
async Task RunWindowsAclChecksAsync(string cacheDir, MockReleaseServer server)
{
    var createdAcl = new DirectoryInfo(cacheDir).GetAccessControl();
    AssertTrue(createdAcl.AreAccessRulesProtected, "Newly created Windows cache directory did not disable ACL inheritance.");

    var sharedParent = Path.Combine(workRoot, "shared-parent");
    var inheritedCacheDir = Path.Combine(sharedParent, "inherited-cache");
    Directory.CreateDirectory(inheritedCacheDir);
    var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
    var parentInfo = new DirectoryInfo(sharedParent);
    var parentAcl = parentInfo.GetAccessControl(AccessControlSections.Access);
    parentAcl.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    parentInfo.SetAccessControl(parentAcl);
    var inheritedRes = await RunToolAsync(sampleToolsApp, "resolve-engine", "--cache-directory", inheritedCacheDir, "--release-api-url", $"{server.BaseUrl}/releases/latest");
    AssertTrue(inheritedRes.Code != 0, "Windows cache directory inheriting write access for BUILTIN\\Users was accepted.");

    var fileAclTestDir = Path.Combine(workRoot, "file-acl-cache");
    using var firstAclDoc = await RunJsonAsync("resolve-engine", "--cache-directory", fileAclTestDir, "--release-api-url", $"{server.BaseUrl}/releases/latest");
    var fileInfo = new FileInfo(firstAclDoc.RootElement.GetProperty("Path").GetString()!);
    var fileAcl = fileInfo.GetAccessControl(AccessControlSections.Access);
    fileAcl.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.Write, AccessControlType.Allow));
    fileInfo.SetAccessControl(fileAcl);
    var callsBefore = server.ApiCalls;
    using var secondAclDoc = await RunJsonAsync("resolve-engine", "--cache-directory", fileAclTestDir, "--release-api-url", $"{server.BaseUrl}/releases/latest");
    AssertTrue(secondAclDoc.RootElement.GetProperty("Source").GetString() == "GitHub" && server.ApiCalls > callsBefore, "Cached csrun.ps1 writable by BUILTIN\\Users was trusted on cache hit.");
}

internal sealed class MockReleaseServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;
    private readonly string payload;
    private readonly string tag;
    private readonly string etag;

    public MockReleaseServer(string payload, string digest, string tag, string etag)
    {
        this.payload = payload;
        Digest = digest;
        this.tag = tag;
        this.etag = etag;
        listener.Start();
        loop = Task.Run(AcceptAsync);
    }

    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    public string Mode { get; set; } = "ok";
    public string Digest { get; set; }
    public int ApiCalls { get; private set; }
    public int DownloadCalls { get; private set; }
    public string? LastIfNoneMatch { get; private set; }

    private async Task AcceptAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(cts.Token) ?? string.Empty;
            string? ifNoneMatch = null;
            string? headerLine;
            while (!string.IsNullOrEmpty(headerLine = await reader.ReadLineAsync(cts.Token)))
            {
                if (headerLine.StartsWith("If-None-Match:", StringComparison.OrdinalIgnoreCase))
                    ifNoneMatch = headerLine["If-None-Match:".Length..].Trim();
            }

            var path = requestLine.Split(' ') is [_, var target, ..] ? target : "/";
            if (path == "/download/csrun.ps1")
            {
                DownloadCalls++;
                var body = Encoding.UTF8.GetBytes(payload);
                await WriteResponseAsync(stream, "200 OK", "text/plain", null, body);
                continue;
            }

            ApiCalls++;
            LastIfNoneMatch = ifNoneMatch;
            if (Mode == "304")
            {
                await WriteResponseAsync(stream, "304 Not Modified", "application/json", etag, []);
                continue;
            }
            if (Mode is "403" or "429")
            {
                var status = Mode == "403" ? "403 Forbidden" : "429 Too Many Requests";
                await WriteResponseAsync(stream, status, "application/json", null, Encoding.UTF8.GetBytes("{\"message\":\"API rate limit exceeded\"}"));
                continue;
            }

            var json = JsonSerializer.Serialize(new
            {
                tag_name = tag,
                assets = new[]
                {
                    new { name = "csrun.ps1", digest = Digest, browser_download_url = $"{BaseUrl}/download/csrun.ps1" },
                },
            });
            await WriteResponseAsync(stream, "200 OK", "application/json", etag, Encoding.UTF8.GetBytes(json));
        }
    }

    private async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, string? etagHeader, byte[] body)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n");
        if (etagHeader is not null) sb.Append($"ETag: {etagHeader}\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), cts.Token);
        if (body.Length > 0) await stream.WriteAsync(body, cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync();
        listener.Stop();
        try { await loop; } catch { }
        cts.Dispose();
    }
}
