using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal sealed class MockCsrunHttpServer : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _apiCalls;
    private int _assetCalls;

    private MockCsrunHttpServer(HttpListener listener, string prefix, int apiStatus, string assetContent, string assetSha)
    {
        _listener = listener;
        Url = prefix + "releases/latest";
        _loop = Task.Run(() => ServeAsync(prefix, apiStatus, assetContent, assetSha, _cts.Token));
    }

    public string Url { get; }
    public int ApiCalls => Volatile.Read(ref _apiCalls);
    public int AssetCalls => Volatile.Read(ref _assetCalls);

    public static MockCsrunHttpServer Start(int apiStatus = 200, string assetContent = "", string assetSha = "")
    {
        int port;
        using (var tcp = new TcpListener(IPAddress.Loopback, 0))
        {
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        var prefix = $"http://127.0.0.1:{port}/";
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        return new MockCsrunHttpServer(listener, prefix, apiStatus, assetContent, assetSha);
    }

    private async Task ServeAsync(string prefix, int apiStatus, string assetContent, string assetSha, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            try
            {
                var path = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                var res = ctx.Response;
                if (path == "/csrun.ps1")
                {
                    Interlocked.Increment(ref _assetCalls);
                    var bytes = Encoding.UTF8.GetBytes(assetContent);
                    res.StatusCode = 200;
                    res.ContentType = "text/plain; charset=utf-8";
                    res.ContentLength64 = bytes.Length;
                    await res.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                }
                else
                {
                    Interlocked.Increment(ref _apiCalls);
                    res.StatusCode = apiStatus;
                    res.ContentType = "application/json; charset=utf-8";
                    string body;
                    if (apiStatus == 200)
                    {
                        res.Headers.Add("ETag", "\"mock-etag\"");
                        body = new JsonObject
                        {
                            ["tag_name"] = "v0.2.1",
                            ["assets"] = new JsonArray(new JsonObject
                            {
                                ["name"] = "csrun.ps1",
                                ["digest"] = $"sha256:{assetSha}",
                                ["browser_download_url"] = $"{prefix}csrun.ps1",
                            }),
                        }.ToJsonString();
                    }
                    else
                    {
                        body = "{\"message\":\"API rate limit exceeded\"}";
                    }

                    var bytes = Encoding.UTF8.GetBytes(body);
                    res.ContentLength64 = bytes.Length;
                    await res.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                }

                res.OutputStream.Close();
            }
            catch
            {
                // Best-effort mock teardown
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch
        {
            // ignore
        }

        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }

        _cts.Dispose();
    }
}

internal static class RunActionsTestSupport
{
    public const string CompleteScriptPattern = @"\A& \{\r?\n#requires -Version 7\.0\r?\n[\s\S]*\r?\n\}\r?\n?\z";

    public static string Sha256Upper(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string Sha256FileUpper(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public static JsonObject[] ToObjectArray(JsonNode? node) => node switch
    {
        null => [],
        JsonArray arr => arr.Select(static n => n!.AsObject()).ToArray(),
        JsonObject obj => [obj],
        _ => throw new InvalidOperationException($"Unexpected JSON node kind: {node.GetType().Name}"),
    };

    /// <summary>Parses with the PowerShell 7 language parser in-process: syntax needs no <c>pwsh</c> process.</summary>
    public static Task AssertValidPowerShellSyntaxAsync(string scriptText, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        System.Management.Automation.Language.Parser.ParseInput(scriptText, out _, out var errors);
        Assert.True(errors.Length == 0, $"{label} is not valid PowerShell: {string.Join("; ", errors.Select(e => e.ToString()))}");
        return Task.CompletedTask;
    }

    public static async Task<CliRunResult> RunBuildRunActionsAsync(string scriptPath, string workingDirectory, CancellationToken ct, params string[] extraArgs)
    {
        var args = new List<string>(extraArgs.Length + 4) { "-NoProfile", "-NonInteractive", "-File", scriptPath };
        args.AddRange(extraArgs);
        return await BuiltDocfxApp.RunAsync(DocfxEnvironment.PwshPath, args, workingDirectory, ct, TimeSpan.FromMinutes(2)).ConfigureAwait(false);
    }
}

/// <summary>
/// The repository of the run-action delivery scenarios: a recipe-backed integration page, console, partial, test and package examples.
/// Every scenario class owns one, so they can run in parallel.
/// </summary>
internal sealed partial class RunActionsDeliveryScenario : IDisposable
{
    public const string Uid = "Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1";
    public const string PackageUid = "Samples.CorrelationStore";

    // Exact mixed line endings that delivery must preserve.
    public const string ConsoleContent = "# Console\r\n\n```csharp\n// Program.cs\r\nSystem.Console.WriteLine(42);\n```";
    public const string PartialContent = "# Partial\r\n\n```csharp\nvar fixture = new ManagedApplicationFixture<Program>();\r\n```\n";

    public const string PackageSource = """
        using Codebelt.Extensions.Xunit;
        using Cuemon.Messaging;
        using Microsoft.Extensions.DependencyInjection;
        using Xunit;

        namespace Samples;

        public class CorrelationStore
        {
            public string Resolve()
            {
                var services = new ServiceCollection();
                var store = new InMemoryTestStore<CorrelationToken>();
                store.Add(new CorrelationToken("inventory"));
                services.AddSingleton(store);
                using var provider = services.BuildServiceProvider();
                return System.Linq.Enumerable.Single(provider.GetRequiredService<InMemoryTestStore<CorrelationToken>>().Query()).CorrelationId;
            }
        }

        public sealed class CorrelationStoreTests
        {
            [Fact]
            public void ResolvesTaggedInventory()
            {
                Assert.Equal("inventory", new CorrelationStore().Resolve());
            }
        }
        """;

    public static readonly string[] PackagePins =
    [
        "Codebelt.Extensions.Xunit@13.0.0",
        "Cuemon.Core@11.0.0",
        "Microsoft.Extensions.DependencyInjection@10.0.15",
        "xunit.v3@4.0.3",
    ];

    [GeneratedRegex(@"```csharp\r?\n(.*?)\r?\n```", RegexOptions.Singleline)]
    private static partial Regex CSharpBlockRegex();

    public TempDirectory WorkDir { get; } = new();

    public string Source { get; private set; } = string.Empty;

    public JsonObject PackageRecipe { get; } = new()
    {
        ["uid"] = PackageUid,
        ["sourceSha256"] = RunActionsTestSupport.Sha256Upper(PackageSource.Replace("\r\n", "\n", StringComparison.Ordinal)),
        ["manifest"] = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["mode"] = "test",
            ["framework"] = "net10.0",
            ["dependsOn"] = new JsonArray(PackagePins.Select(p => JsonValue.Create(p)).ToArray()),
        },
        ["explanation"] = "The test runs the displayed method and checks the correlation identifier returned from the DI container.",
    };

    /// <summary>The results of the first generation, once <see cref="DeliverAsync"/> has run.</summary>
    public JsonObject[] First { get; private set; } = [];

    public JsonObject Entry => First.Single(e => (e["uid"]?.GetValue<string>() ?? string.Empty).Contains("ManagedApplicationFixture", StringComparison.Ordinal) &&
                                                 e["file"]!.GetValue<string>().Replace('\\', '/').EndsWith("/docs/integration.md", StringComparison.Ordinal));

    public string EntryId => Entry["id"]!.GetValue<string>();

    public string ResolvedId => First.Single(e => e["uid"]?.GetValue<string>() == PackageUid)["id"]!.GetValue<string>();

    /// <summary>Writes the repository without settings and without running the generator.</summary>
    public static async Task<RunActionsDeliveryScenario> CreateAsync(CancellationToken ct)
    {
        var scenario = new RunActionsDeliveryScenario();
        var workDir = scenario.WorkDir;
        var reference = await File.ReadAllTextAsync(Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "references", "one-shot-examples.md"), ct);
        scenario.Source = CSharpBlockRegex().Match(reference).Groups[1].Value.Replace("\r\n", "\n", StringComparison.Ordinal);

        var page = $"---\nuid: {Uid}\n---\n# Actual worker startup\n\nMaintained functional test and [entry point](https://github.com/codebeltnet/xunit/blob/84b13767cb9484f8f3a36a71875662edfdb3e511/app/Codebelt.Extensions.Xunit.Hosting.BootstrapperMinimalWorker.App/Program.cs).\n\n```csharp\n{scenario.Source}\n```\n";
        workDir.Write("docs/integration.md", page);

        // Preserve exact mixed line endings on console.md and partial.md
        Directory.CreateDirectory(workDir.Combine("docs"));
        await File.WriteAllTextAsync(workDir.Combine("docs", "console.md"), ConsoleContent, new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(workDir.Combine("docs", "partial.md"), PartialContent, new UTF8Encoding(false), ct);

        workDir.Write("template/public/main.js", "// Context7 customization\nexport default { start() { window.context7 = true; } };\n");
        workDir.Write("BuildDocfxImage.ps1", "$version = minver -i -t v -v w\ndocfx metadata docfx.json\ndocker buildx build -t xunit-docfx:$version --platform linux/arm64,linux/amd64 --load -f Dockerfile.docfx .\nget-childItem -recurse -path api -include *.yml, .manifest | remove-item\n");
        workDir.Write("docs/test.md", "# Test\n\n```csharp\nusing Xunit;\npublic class ExampleTest { [Fact] public void ParsesInventoryCount() { Assert.Equal(42, int.Parse(\"42\")); } }\n```\n");

        workDir.Write("docs/packages.md", $"---\nuid: {PackageUid}\n---\n# Correlation store\n\n```csharp\n{PackageSource}\n```\n");
        workDir.Write("src/Samples.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Codebelt.Extensions.Xunit" />
                <PackageReference Include="Cuemon.Core" />
                <PackageReference Include="Microsoft.Extensions.DependencyInjection" />
                <PackageReference Include="xunit.v3.assert" />
              </ItemGroup>
            </Project>
            """);
        workDir.Write("Directory.Packages.props", """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Codebelt.Extensions.Xunit" Version="13.0.0" />
                <PackageVersion Include="Cuemon.Core" Version="11.0.0" />
                <PackageVersion Include="Microsoft.Extensions.DependencyInjection" Version="10.0.15" />
                <PackageVersion Include="xunit.v3.assert" Version="4.0.3" />
              </ItemGroup>
            </Project>
            """);
        workDir.Write("src/CorrelationStore.cs", PackageSource);

        // Overwrite file with UTF-8 BOM and CRLF
        Directory.CreateDirectory(workDir.Combine("api", "types"));
        var overwrite = $"---\nuid: {Uid}\nexample:\n  - *content\n---\n\n```csharp\n{scenario.Source}\n```\n\nRead the maintained functional test and application sources.";
        await File.WriteAllTextAsync(workDir.Combine("api", "types", "ManagedApplicationFixture-1.md"), overwrite.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal), new UTF8Encoding(true), ct);
        workDir.Write("api/fixture.yml", $"### YamlMime:ManagedReference\nitems:\n- uid: {Uid}\n  id: ManagedApplicationFixture`1\n  name: ManagedApplicationFixture<TEntryPoint>\n  fullName: {Uid}\n  type: Class\n  langs:\n  - csharp\n  syntax:\n    content: public class ManagedApplicationFixture<TEntryPoint>\n");
        workDir.Write("docfx.json", """
            {
              "metadata": [
                {
                  "src": [{ "files": ["src/Samples.csproj"] }],
                  "properties": { "TargetFramework": "net10.0" }
                }
              ],
              "build": {
                "content": [{ "files": ["docs/*.md"] }, { "files": ["api/*.yml"] }],
                "overwrite": [{ "files": ["api/types/*.md"] }],
                "template": ["default", "modern", "template"],
                "dest": "_site"
              }
            }
            """);
        return scenario;
    }

    /// <summary>Writes the repository and delivers its run actions once.</summary>
    public static async Task<RunActionsDeliveryScenario> CreateDeliveredAsync(CancellationToken ct)
    {
        var scenario = await CreateAsync(ct);
        await scenario.DeliverAsync(ct);
        return scenario;
    }

    /// <summary>Adds the package recipe, then generates and materializes the run actions.</summary>
    public async Task DeliverAsync(CancellationToken ct)
    {
        var workDir = WorkDir;
        var work = workDir.Path;
        workDir.Write("run-actions.settings.json", new JsonObject { ["examples"] = new JsonArray(PackageRecipe.DeepClone()) }.ToJsonString());

        var firstRes = await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct);
        var first = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(firstRes, "first gen"));
        Assert.Equal(2, firstRes.ExitCode);
        Assert.Equal(5, first.Count(e => e["coverage"]!.GetValue<string>() == "Paired"));
        Assert.Equal(1, first.Count(e => e["coverage"]!.GetValue<string>() == "Unresolved"));
        Assert.False(Directory.Exists(workDir.Combine("run-actions")), "Generator must not materialize run-actions/ directly.");

        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(workDir.Combine("BuildRunActions.ps1"), work, ct)).ExitCode);
        First = first;
    }

    /// <summary>Replaces the settings with recipes under which the integration example does not support Docker.</summary>
    public void WriteLimitedSettings()
    {
        var limitedSettings = new JsonObject
        {
            ["examples"] = new JsonArray(
                PackageRecipe.DeepClone(),
                new JsonObject
                {
                    ["uid"] = Entry["uid"]!.GetValue<string>(),
                    ["sourceSha256"] = Entry["sourceSha256"]!.GetValue<string>(),
                    ["repository"] = "codebeltnet/xunit",
                    ["commit"] = "84b13767cb9484f8f3a36a71875662edfdb3e511",
                    ["project"] = "test/Codebelt.Extensions.Xunit.Hosting.FunctionalTests/Codebelt.Extensions.Xunit.Hosting.FunctionalTests.csproj",
                    ["test"] = "Codebelt.Extensions.Xunit.Hosting.BootstrapperMinimalWorkerApplicationTestTest.ShouldBootstrapMinimalWorkerProgram",
                    ["framework"] = "net11.0",
                    ["image"] = "mcr.microsoft.com/dotnet/sdk:11.0",
                    ["unsupportedTransports"] = new JsonObject { ["docker"] = "Synthetic platform limitation for deterministic transport-selection regression." },
                }),
        };
        WorkDir.Write("run-actions.settings.json", limitedSettings.ToJsonString());
    }

    public void Dispose() => WorkDir.Dispose();
}

/// <summary>Section A1: paired delivery references, inventory, recipe-backed generation, materialized scripts, page associations and incremental idempotence.</summary>
public sealed partial class RunActionsCoreDeliveryTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"^## Native:[^\r\n]*\r?\n.*?(?=^## Docker:)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex NativeSectionRegex();

    [GeneratedRegex(@"^## Docker:[^\r\n]*\r?\n.*?(?=^## Further exploration)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex DockerSectionRegex();

    [GeneratedRegex(@"```powershell\r?\n(?<script>.*?)\r?\n```", RegexOptions.Singleline)]
    private static partial Regex PowerShellBlockRegex();

    [GeneratedRegex(@"\A& \{\r?\n#requires -Version 7\.0\r?\n")]
    private static partial Regex BlockHeaderRegex();

    [GeneratedRegex(RunActionsTestSupport.CompleteScriptPattern)]
    private static partial Regex CompleteScriptRegex();

    [GeneratedRegex(@"RequirePassingTests|ManifestStdin")]
    private static partial Regex UnsupportedEngineParamRegex();

    [GeneratedRegex(@"data-transport=""(native|docker)""")]
    private static partial Regex DataTransportRegex();

    [Fact]
    public async Task CoreRunActionDelivery_ShouldMaterializePairedScriptsAndStayIdempotentAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var refsDir = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "references");
        var reference = await File.ReadAllTextAsync(Path.Combine(refsDir, "one-shot-examples.md"), ct);
        var delivery = await File.ReadAllTextAsync(Path.Combine(refsDir, "csrun-composition.md"), ct);

        Assert.Contains("Whenever a runnable example is delivered, surface both complete Native and Docker execution options together", delivery, StringComparison.Ordinal);
        Assert.Contains("never extract `## Native` alone when the corresponding `## Docker` option exists", delivery, StringComparison.Ordinal);
        Assert.Contains("Whenever DocFX Digest delivers a runnable example, deliver the complete Native and Docker options together", reference, StringComparison.Ordinal);
        Assert.Contains("Keep verification independent: mark a transport `Verified` only after that transport passes", reference, StringComparison.Ordinal);

        var nativeSection = NativeSectionRegex().Match(reference);
        var dockerSection = DockerSectionRegex().Match(reference);
        Assert.True(nativeSection.Success && dockerSection.Success);
        var nativeScript = PowerShellBlockRegex().Match(nativeSection.Value);
        var dockerScript = PowerShellBlockRegex().Match(dockerSection.Value);
        Assert.True(nativeScript.Success && dockerScript.Success);
        Assert.Matches(BlockHeaderRegex(), nativeScript.Groups["script"].Value);
        Assert.Matches(BlockHeaderRegex(), dockerScript.Groups["script"].Value);
        await RunActionsTestSupport.AssertValidPowerShellSyntaxAsync(nativeScript.Groups["script"].Value, "reference native", ct);
        await RunActionsTestSupport.AssertValidPowerShellSyntaxAsync(dockerScript.Groups["script"].Value, "reference docker", ct);

        using var scenario = await RunActionsDeliveryScenario.CreateAsync(ct);
        var workDir = scenario.WorkDir;
        var work = workDir.Path;

        // Inventory check in-process
        var inv = DocfxInProcess.RunInventory(work).Report;
        var pkgEx = inv["examples"]!.AsArray().Single(e => e!["uid"]?.GetValue<string>() == RunActionsDeliveryScenario.PackageUid)!.AsObject();
        Assert.Contains("src/Samples.csproj", pkgEx["ownerProjects"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("Directory.Packages.props", inv["projects"]![0]!["buildInputs"]!.AsArray().Select(n => n!.GetValue<string>()));

        var discRes = await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct);
        var discovery = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(discRes, "discovery"));
        Assert.Equal(2, discRes.ExitCode);
        Assert.Equal(2, discovery.Count(e => e["coverage"]!.GetValue<string>() == "Unresolved"));

        await scenario.DeliverAsync(ct);
        var first = scenario.First;

        var resolved = first.Single(e => e["uid"]?.GetValue<string>() == RunActionsDeliveryScenario.PackageUid);
        var resolvedId = scenario.ResolvedId;
        var manifests = new List<string>(2);
        foreach (var transport in new[] { "native", "docker" })
        {
            var scriptText = await File.ReadAllTextAsync(workDir.Combine("run-actions", resolvedId, $"{transport}.ps1"), ct);
            Assert.Matches(CompleteScriptRegex(), scriptText);
            Assert.Contains("Assert-CsrunTestOutput", scriptText, StringComparison.Ordinal);
            Assert.DoesNotMatch(UnsupportedEngineParamRegex(), scriptText);
            manifests.Add(await DocfxEnvironment.ExtractCsrunWrapperManifestAsync(scriptText, ct));
        }

        Assert.Equal(manifests[0], manifests[1]);
        var resolvedManifest = JsonNode.Parse(manifests[0])!.AsObject();
        Assert.Equal(pkgEx["sourceSha256"]!.GetValue<string>(), resolved["sourceSha256"]!.GetValue<string>());
        Assert.Equal(resolved["sourceSha256"]!.GetValue<string>(), resolved["executionSourceSha256"]!.GetValue<string>());
        Assert.Equal(RunActionsDeliveryScenario.PackageSource.Replace("\r\n", "\n", StringComparison.Ordinal), resolvedManifest["source"]!.GetValue<string>());
        Assert.Contains("Assert.Equal(\"inventory\", new CorrelationStore().Resolve())", resolvedManifest["source"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(RunActionsDeliveryScenario.PackagePins, resolvedManifest["dependsOn"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        Assert.Equal(RunActionsDeliveryScenario.PartialContent, await File.ReadAllTextAsync(workDir.Combine("docs", "partial.md"), ct));
        Assert.StartsWith(RunActionsDeliveryScenario.ConsoleContent + "\n\n<!-- docfx-run-actions:start -->", await File.ReadAllTextAsync(workDir.Combine("docs", "console.md"), ct), StringComparison.Ordinal);

        var entry = scenario.Entry;
        var entryId = scenario.EntryId;
        foreach (var transport in new[] { "native", "docker" })
        {
            var script = await File.ReadAllTextAsync(workDir.Combine("run-actions", entryId, $"{transport}.ps1"), ct);
            Assert.Matches(CompleteScriptRegex(), script);
            Assert.Contains("84b13767cb9484f8f3a36a71875662edfdb3e511", script, StringComparison.Ordinal);
            Assert.Contains("ShouldBootstrapMinimalWorkerProgram", script, StringComparison.Ordinal);
            Assert.Equal("Unverified", entry[transport]!.GetValue<string>());
        }

        var updatedIntegration = await File.ReadAllTextAsync(workDir.Combine("docs", "integration.md"), ct);
        Assert.Contains(scenario.Source, updatedIntegration, StringComparison.Ordinal);
        Assert.Contains("[entry point]", updatedIntegration, StringComparison.Ordinal);
        var assocMatch = Regex.Match(updatedIntegration, $"(?s)<div class=\"docfx-run-actions\" data-example-id=\"{Regex.Escape(entryId)}\">(?<links>.*?)</div>");
        Assert.True(assocMatch.Success);
        var transports = DataTransportRegex().Matches(assocMatch.Groups["links"].Value).Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(2, transports.Length);
        Assert.Contains("native", transports);
        Assert.Contains("docker", transports);

        Assert.Contains("window.context7 = true", await File.ReadAllTextAsync(workDir.Combine("template", "public", "main.js"), ct), StringComparison.Ordinal);
        var buildImageText = await File.ReadAllTextAsync(workDir.Combine("BuildDocfxImage.ps1"), ct);
        const string expectedBuildImage = """
            $version = minver -i -t v -v w
            docfx metadata docfx.json
            & (Join-Path $PSScriptRoot 'BuildRunActions.ps1')
            try {
                docker buildx build -t xunit-docfx:$version --platform linux/arm64,linux/amd64 --load -f Dockerfile.docfx .
            }
            finally {
                get-childItem -recurse -path api -include *.yml, .manifest | remove-item
                if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {
                    Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force
                }
            }
            """;
        Assert.Equal(expectedBuildImage.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", buildImageText);
        await RunActionsTestSupport.AssertValidPowerShellSyntaxAsync(buildImageText, "BuildDocfxImage.ps1", ct);

        // Incremental idempotence: zero hash or timestamp drift
        var beforeMeta = Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => (Hash: RunActionsTestSupport.Sha256FileUpper(f), Ticks: File.GetLastWriteTimeUtc(f).Ticks), StringComparer.OrdinalIgnoreCase);
        var secondRes = await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct);
        var second = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(secondRes, "second gen"));
        Assert.Equal(5, second.Count(e => e["status"]!.GetValue<string>() == "unchanged"));
        foreach (var f in Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories))
        {
            Assert.Equal(beforeMeta[f], (RunActionsTestSupport.Sha256FileUpper(f), File.GetLastWriteTimeUtc(f).Ticks));
        }
    }
}

/// <summary>Section A2: Native-only verification with single-fetch engine caching, preserved evidence, untrusted and hard-linked logs, an explicit engine and retargeting.</summary>
public sealed class RunActionsVerificationEvidenceTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task VerificationEvidence_ShouldBeReusedOnlyWhileTrustedAndCurrentAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scenario = await RunActionsDeliveryScenario.CreateDeliveredAsync(ct);
        var workDir = scenario.WorkDir;
        var work = workDir.Path;
        var entryId = scenario.EntryId;
        var beforeMeta = Directory.EnumerateFiles(workDir.Combine("run-actions"), "*.ps1", SearchOption.AllDirectories)
            .ToDictionary(f => f, f => (Hash: RunActionsTestSupport.Sha256FileUpper(f), Ticks: File.GetLastWriteTimeUtc(f).Ticks), StringComparer.OrdinalIgnoreCase);

        // Mock GitHub HTTP single-fetch cache + mocked pwsh verifying Native only
        const string mockEngineContent = "param([string]$ManifestJson)\n[Console]::Write($ManifestJson)";
        var mockEngineSha = RunActionsTestSupport.Sha256Upper(mockEngineContent).ToLowerInvariant();
        var mockCacheDir = workDir.Combine("mock-csrun-cache");
        using var captureDir = new TempDirectory();
        var capturedStandaloneDir = captureDir.Combine("standalone");
        Directory.CreateDirectory(capturedStandaloneDir);

        JsonObject[] nativeOnly;
        await using (var server = MockCsrunHttpServer.Start(200, mockEngineContent, mockEngineSha))
        {
            int CaptureNativeOnly(RunActionScriptExecution execution, CancellationToken _)
            {
                if (!Regex.IsMatch(execution.ScriptPath, @"-native-[a-f0-9]{32}\.ps1$")) throw new InvalidOperationException("The focused verification should invoke Native only.");
                var executedText = File.ReadAllText(execution.ScriptPath);
                if (executedText.Contains("Assert-CsrunTestOutput", StringComparison.Ordinal))
                {
                    File.WriteAllText(Path.Combine(capturedStandaloneDir, Guid.NewGuid().ToString("N") + ".ps1"), executedText, new UTF8Encoding(false));
                }

                return 0;
            }

            var res = await DocfxEnvironment.RunGenerateRunActionsAsync(
                work,
                ["--verify", "Native"],
                ct,
                environment: new Dictionary<string, string>
                {
                    ["CSRUN_CACHE_DIR"] = mockCacheDir,
                    ["CSRUN_RELEASE_API_URL"] = server.Url,
                },
                scriptRunner: CaptureNativeOnly);
            nativeOnly = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(res, "native only verify"));
            Assert.Equal(1, server.ApiCalls);
            Assert.Equal(1, server.AssetCalls);
        }

        if (Directory.Exists(mockCacheDir))
        {
            Directory.Delete(mockCacheDir, recursive: true);
        }

        var capturedStandalone = Directory.GetFiles(capturedStandaloneDir, "*.ps1").Select(File.ReadAllText).ToArray();
        Assert.True(capturedStandalone.Length >= 3, $"Expected >=3 standalone executions, got {capturedStandalone.Length}");
        foreach (var executed in capturedStandalone)
        {
            Assert.DoesNotContain("api.github.com/repos/codebeltnet/csrun/releases/latest", executed, StringComparison.Ordinal);
            Assert.Contains("csrun.ps1", executed, StringComparison.Ordinal);
        }

        var consoleId = nativeOnly.Single(e => e["file"]!.GetValue<string>().EndsWith("console.md", StringComparison.Ordinal))["id"]!.GetValue<string>();
        Assert.Contains("https://api.github.com/repos/codebeltnet/csrun/releases/latest",
            await File.ReadAllTextAsync(workDir.Combine("run-actions", consoleId, "native.ps1"), ct), StringComparison.Ordinal);

        var nativeOnlyEntry = nativeOnly.Single(e => e["id"]!.GetValue<string>() == entryId);
        Assert.Equal("Verified", nativeOnlyEntry["native"]!.GetValue<string>());
        Assert.Equal("Unverified", nativeOnlyEntry["docker"]!.GetValue<string>());

        // Toolbar refresh preserves evidence and scripts
        var toolbarSource = Path.Combine(RepositoryPaths.DocfxAssets, "run-actions.js");
        var toolbarModule = workDir.Combine("template", "public", "run-actions.js");
        var toolbarHash = RunActionsTestSupport.Sha256FileUpper(toolbarSource);
        await File.WriteAllTextAsync(toolbarModule, "// Stale toolbar from a previous skill revision.", new UTF8Encoding(false), ct);
        var refreshRes = await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct);
        var refresh = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(refreshRes, "toolbar refresh"));
        Assert.Equal(toolbarHash, RunActionsTestSupport.Sha256FileUpper(toolbarModule));
        Assert.Equal(5, refresh.Count(e => e["status"]!.GetValue<string>() == "unchanged"));

        var refreshEntry = refresh.Single(e => e["id"]!.GetValue<string>() == entryId);
        var nativeEvidence = refreshEntry["nativeEvidence"]!.GetValue<string>();
        Assert.Equal("Verified", refreshEntry["native"]!.GetValue<string>());
        Assert.Equal("Unverified", refreshEntry["docker"]!.GetValue<string>());
        Assert.Equal(nativeOnlyEntry["nativeEvidence"]!.GetValue<string>(), nativeEvidence);
        Assert.True(File.Exists(nativeEvidence));

        var cacheDirectory = Path.GetDirectoryName(nativeEvidence)!;
        var cacheRecord = Directory.EnumerateFiles(cacheDirectory, $"*-{entryId}-native-{refreshEntry["nativeSha256"]!.GetValue<string>()}.json")
            .First(p => JsonNode.Parse(File.ReadAllText(p))!["log"]?.GetValue<string>() == Path.GetFileName(nativeEvidence));
        var consoleVerified = refresh.Single(e => e["file"]!.GetValue<string>().EndsWith("console.md", StringComparison.Ordinal));
        var consoleEvidence = consoleVerified["nativeEvidence"]!.GetValue<string>();
        var consoleRecord = Directory.EnumerateFiles(cacheDirectory, $"*-{consoleVerified["id"]!.GetValue<string>()}-native-{consoleVerified["nativeSha256"]!.GetValue<string>()}.json")
            .First(p => JsonNode.Parse(File.ReadAllText(p))!["log"]?.GetValue<string>() == Path.GetFileName(consoleEvidence));
        var consoleMeta = JsonNode.Parse(await File.ReadAllTextAsync(consoleRecord, ct))!.AsObject();
        Assert.Equal("v0.2.1", consoleMeta["engineTag"]!.GetValue<string>());
        Assert.Equal(mockEngineSha.ToUpperInvariant(), consoleMeta["engineSha256"]!.GetValue<string>());

        // Untrusted log outside private cache & hard-linked log must both invalidate verification
        var originalRecord = await File.ReadAllTextAsync(cacheRecord, ct);
        var outsideLog = workDir.Combine(Path.GetFileName(nativeEvidence));
        await File.WriteAllTextAsync(outsideLog, "untrusted verification log", new UTF8Encoding(false), ct);
        try
        {
            await File.WriteAllTextAsync(cacheRecord, new JsonObject { ["state"] = "Verified", ["log"] = outsideLog }.ToJsonString(), new UTF8Encoding(false), ct);
            var untrusted = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct), "untrusted"))
                .Single(e => e["id"]!.GetValue<string>() == entryId);
            Assert.Equal("Unverified", untrusted["native"]!.GetValue<string>());
            Assert.True(string.IsNullOrEmpty(untrusted["nativeEvidence"]?.GetValue<string>()));

            await File.WriteAllTextAsync(cacheRecord, originalRecord, new UTF8Encoding(false), ct);
            var linkedLog = Path.Combine(cacheDirectory, $"linked-{Guid.NewGuid():N}.log");
            var hl = await BuiltDocfxApp.RunAsync(
                DocfxEnvironment.PwshPath,
                ["-NoProfile", "-NonInteractive", "-Command", $"New-Item -ItemType HardLink -Path '{linkedLog.Replace("'", "''", StringComparison.Ordinal)}' -Target '{nativeEvidence.Replace("'", "''", StringComparison.Ordinal)}' | Out-Null"],
                cacheDirectory, ct, TimeSpan.FromSeconds(15));
            Assert.Equal(0, hl.ExitCode);
            try
            {
                var untrustedLink = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct), "hardlink"))
                    .Single(e => e["id"]!.GetValue<string>() == entryId);
                Assert.Equal("Unverified", untrustedLink["native"]!.GetValue<string>());
                Assert.True(string.IsNullOrEmpty(untrustedLink["nativeEvidence"]?.GetValue<string>()));
            }
            finally
            {
                File.Delete(linkedLog);
            }
        }
        finally
        {
            await File.WriteAllTextAsync(cacheRecord, originalRecord, new UTF8Encoding(false), ct);
            File.Delete(outsideLog);
        }

        // Explicit -EnginePath runs with zero GitHub API calls
        var explicitEnginePath = workDir.Write("explicit-csrun.ps1", mockEngineContent);
        await using (var explicitServer = MockCsrunHttpServer.Start(500))
        {
            var escapedEngine = explicitEnginePath.Replace("'", "''", StringComparison.Ordinal);
            int RequireExplicitEngine(RunActionScriptExecution execution, CancellationToken _)
            {
                var executedText = File.ReadAllText(execution.ScriptPath);
                if (executedText.Contains("Assert-CsrunTestOutput", StringComparison.Ordinal) && !executedText.Contains(escapedEngine, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Explicit --engine-path was not passed to standalone verification.");
                }

                return 0;
            }

            var expRes = await DocfxEnvironment.RunGenerateRunActionsAsync(
                work, ["--verify", "Native", "--engine-path", explicitEnginePath], ct,
                environment: new Dictionary<string, string> { ["CSRUN_RELEASE_API_URL"] = explicitServer.Url },
                scriptRunner: RequireExplicitEngine);
            _ = DocfxEnvironment.ParseJsonOutput(expRes, "explicit engine");
            Assert.Equal(0, explicitServer.ApiCalls);
        }
        File.Delete(explicitEnginePath);

        foreach (var psFile in Directory.EnumerateFiles(workDir.Combine("run-actions"), "*.ps1", SearchOption.AllDirectories))
        {
            Assert.Equal(beforeMeta[psFile], (RunActionsTestSupport.Sha256FileUpper(psFile), File.GetLastWriteTimeUtc(psFile).Ticks));
        }

        // Changed script under same example ID discards verification
        var retargeted = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(await DocfxEnvironment.RunGenerateRunActionsAsync(work, ["--framework", "net9.0"], ct), "retargeted"));
        var verifiedConsole = nativeOnly.Single(e => e["file"]!.GetValue<string>().EndsWith("console.md", StringComparison.Ordinal));
        var retargetedConsole = retargeted.Single(e => e["id"]!.GetValue<string>() == verifiedConsole["id"]!.GetValue<string>());
        Assert.NotEqual(verifiedConsole["nativeSha256"]!.GetValue<string>(), retargetedConsole["nativeSha256"]!.GetValue<string>());
        Assert.Equal("Unverified", retargetedConsole["native"]!.GetValue<string>());
        Assert.True(string.IsNullOrEmpty(retargetedConsole["nativeEvidence"]?.GetValue<string>()));
    }
}

/// <summary>Section A3: the real DocFX HTML render, its toolbar in a real browser, and the preserved BOM and line endings.</summary>
public sealed class RunActionsRenderedSiteTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task RenderedSite_ShouldOfferBothTransportsInARealBrowserAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        DocfxEnvironment.RequireDocfxCli();
        using var scenario = await RunActionsDeliveryScenario.CreateDeliveredAsync(ct);
        var workDir = scenario.WorkDir;
        var work = workDir.Path;
        var entryId = scenario.EntryId;
        var toolbarHash = RunActionsTestSupport.Sha256FileUpper(Path.Combine(RepositoryPaths.DocfxAssets, "run-actions.js"));

        // Real DocFX HTML render.
        var renderRes = await BuiltDocfxApp.RunAsync(DocfxEnvironment.DocfxCliPath, ["build", workDir.Combine("docfx.json"), "--disableGitFeatures"], work, ct);
        Assert.True(renderRes.ExitCode == 0, $"DocFX render failed: {renderRes.StdOut}{renderRes.StdErr}");
        var html = await File.ReadAllTextAsync(workDir.Combine("_site", "docs", "integration.html"), ct);
        Assert.Contains("data-example-id=", html, StringComparison.Ordinal);
        Assert.Contains("View Native Script", html, StringComparison.Ordinal);
        Assert.Contains("View Docker Script", html, StringComparison.Ordinal);
        Assert.True(File.Exists(workDir.Combine("_site", "run-actions", entryId, "native.ps1")));
        Assert.True(File.Exists(workDir.Combine("_site", "run-actions", entryId, "docker.ps1")));
        Assert.Contains("import './run-actions.js'", await File.ReadAllTextAsync(workDir.Combine("_site", "public", "main.js"), ct), StringComparison.Ordinal);
        Assert.Equal(toolbarHash, RunActionsTestSupport.Sha256FileUpper(workDir.Combine("_site", "public", "run-actions.js")));
        var apiHtml = await File.ReadAllTextAsync(Directory.EnumerateFiles(workDir.Combine("_site", "api"), "*.html").First(), ct);
        Assert.Contains("View Native Script", apiHtml, StringComparison.Ordinal);
        Assert.Contains("View Docker Script", apiHtml, StringComparison.Ordinal);
        Assert.Contains("ShouldBootstrapMinimalWorkerProgram", apiHtml, StringComparison.Ordinal);

        // The toolbar in a real browser, against this rendered site rather than a second build of the fixture.
        await RunActionsBrowserChecks.RunAsync(workDir.Combine("_site"), TestOutput.WriteLine, ct);

        // Overwrite BOM and CRLF preserved
        var owBytes = await File.ReadAllBytesAsync(workDir.Combine("api", "types", "ManagedApplicationFixture-1.md"), ct);
        Assert.Equal("EFBBBF", Convert.ToHexString(owBytes[..3]));
        var owText = await File.ReadAllTextAsync(workDir.Combine("api", "types", "ManagedApplicationFixture-1.md"), ct);
        Assert.DoesNotContain("\n", owText.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("example:\r\n  - *content", owText, StringComparison.Ordinal);
    }
}

/// <summary>Section A4: single-transport suppression, standalone materialization, stale pruning and preserved unrelated files.</summary>
public sealed class RunActionsMaterializationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Materialization_ShouldPruneOnlyStaleScriptsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scenario = await RunActionsDeliveryScenario.CreateDeliveredAsync(ct);
        var workDir = scenario.WorkDir;
        var work = workDir.Path;
        var entryId = scenario.EntryId;
        var resolvedId = scenario.ResolvedId;

        // Single-transport limitation suppresses only Docker
        scenario.WriteLimitedSettings();
        var limited = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct), "limited"));
        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(workDir.Combine("BuildRunActions.ps1"), work, ct)).ExitCode);
        var limitedEntry = limited.Single(e => e["id"]!.GetValue<string>() == entryId);
        Assert.Equal("Partially supported", limitedEntry["coverage"]!.GetValue<string>());
        Assert.Equal("Unsupported", limitedEntry["docker"]!.GetValue<string>());
        Assert.True(File.Exists(workDir.Combine("run-actions", entryId, "native.ps1")));
        Assert.False(File.Exists(workDir.Combine("run-actions", entryId, "docker.ps1")));
        Assert.DoesNotContain("View Docker Script", await File.ReadAllTextAsync(workDir.Combine("docs", "integration.md"), ct), StringComparison.Ordinal);

        var limitedAgain = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct), "limited again"));
        Assert.Equal("unchanged", limitedAgain.Single(e => e["id"]!.GetValue<string>() == entryId)["status"]!.GetValue<string>());

        // Standalone BuildRunActions.ps1 materialization, stale pruning, unrelated file preservation, no-manifest no-op
        Assert.True(File.Exists(workDir.Combine("run-actions.manifest.json")));
        Assert.True(File.Exists(workDir.Combine("BuildRunActions.ps1")));
        var expectedHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ex in limitedAgain)
        {
            foreach (var transport in new[] { "native", "docker" })
            {
                var hash = ex[$"{transport}Sha256"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(hash))
                {
                    expectedHashes[$"{ex["id"]!.GetValue<string>()}/{transport}.ps1"] = hash;
                }
            }
        }
        Assert.True(expectedHashes.ContainsKey($"{resolvedId}/native.ps1"));
        Assert.True(expectedHashes.ContainsKey($"{resolvedId}/docker.ps1"));
        Assert.True(expectedHashes.ContainsKey($"{entryId}/native.ps1"));
        Assert.False(expectedHashes.ContainsKey($"{entryId}/docker.ps1"));

        var pageBefore = await File.ReadAllTextAsync(workDir.Combine("docs", "console.md"), ct);
        var configBefore = await File.ReadAllTextAsync(workDir.Combine("docfx.json"), ct);
        foreach (var sub in Directory.GetDirectories(workDir.Combine("run-actions")))
        {
            Directory.Delete(sub, recursive: true);
        }
        var staleExampleDir = workDir.Combine("run-actions", "deadbeefdeadbeefdeadbeef");
        Directory.CreateDirectory(staleExampleDir);
        await File.WriteAllTextAsync(Path.Combine(staleExampleDir, "native.ps1"), "# stale native", ct);
        await File.WriteAllTextAsync(Path.Combine(staleExampleDir, "docker.ps1"), "# stale docker", ct);
        var staleTransportPath = workDir.Write($"run-actions/{entryId}/docker.ps1", "# stale transport");
        var unrelatedRootFile = workDir.Write("run-actions/unrelated.txt", "keep root");
        var unrelatedDirScript = workDir.Write("run-actions/custom/native.ps1", "# unrelated script");
        var mixedNative = workDir.Write("run-actions/0123456789abcdef01234567/native.ps1", "# stale mixed native");
        var mixedKeep = workDir.Write("run-actions/0123456789abcdef01234567/keep.txt", "keep inside example dir");

        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(workDir.Combine("BuildRunActions.ps1"), work, ct)).ExitCode);
        Assert.False(Directory.Exists(staleExampleDir));
        Assert.False(File.Exists(staleTransportPath));
        Assert.False(File.Exists(mixedNative));
        Assert.True(File.Exists(unrelatedRootFile));
        Assert.True(File.Exists(unrelatedDirScript));
        Assert.True(File.Exists(mixedKeep));

        File.Delete(unrelatedRootFile);
        Directory.Delete(workDir.Combine("run-actions", "custom"), recursive: true);
        Directory.Delete(workDir.Combine("run-actions", "0123456789abcdef01234567"), recursive: true);
        var actualPs1 = Directory.GetFiles(workDir.Combine("run-actions"), "*.ps1", SearchOption.AllDirectories);
        Assert.Equal(expectedHashes.Count, actualPs1.Length);
        foreach (var psFile in actualPs1)
        {
            var rel = Path.GetRelativePath(workDir.Combine("run-actions"), psFile).Replace('\\', '/');
            Assert.Equal(expectedHashes[rel], RunActionsTestSupport.Sha256FileUpper(psFile));
        }
        Assert.Equal(pageBefore, await File.ReadAllTextAsync(workDir.Combine("docs", "console.md"), ct));
        Assert.Equal(configBefore, await File.ReadAllTextAsync(workDir.Combine("docfx.json"), ct));

        var noManifestDir = workDir.Combine("no-manifest");
        Directory.CreateDirectory(noManifestDir);
        File.Copy(workDir.Combine("BuildRunActions.ps1"), Path.Combine(noManifestDir, "BuildRunActions.ps1"));
        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(Path.Combine(noManifestDir, "BuildRunActions.ps1"), noManifestDir, ct)).ExitCode);
        Assert.False(Directory.Exists(Path.Combine(noManifestDir, "run-actions")));
    }
}

/// <summary>Section A5: source mutation, fence deletion, malformed recipes and intrinsic limitations.</summary>
public sealed partial class RunActionsInvalidationTest(ITestOutputHelper output) : Test(output)
{
    [GeneratedRegex(@"```csharp.*?```", RegexOptions.Singleline)]
    private static partial Regex AnyCSharpFenceRegex();

    [Fact]
    public async Task ChangedOrInvalidExamples_ShouldLoseOnlyTheirOwnDeliverablesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scenario = await RunActionsDeliveryScenario.CreateDeliveredAsync(ct);
        var workDir = scenario.WorkDir;
        var work = workDir.Path;
        var entryId = scenario.EntryId;
        var resolvedId = scenario.ResolvedId;
        var updatedIntegration = await File.ReadAllTextAsync(workDir.Combine("docs", "integration.md"), ct);
        scenario.WriteLimitedSettings();

        // Mutating principal source invalidates recipe and removes associations & assets
        await File.WriteAllTextAsync(workDir.Combine("docs", "integration.md"), updatedIntegration.Replace("Bootstrapper Minimal Worker", "Changed assertion", StringComparison.Ordinal), new UTF8Encoding(false), ct);
        _ = await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct);
        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(workDir.Combine("BuildRunActions.ps1"), work, ct)).ExitCode);
        Assert.False(File.Exists(workDir.Combine("run-actions", entryId, "native.ps1")));
        Assert.DoesNotContain("data-example-id", await File.ReadAllTextAsync(workDir.Combine("docs", "integration.md"), ct), StringComparison.Ordinal);

        // Deleting only fence removes stale association
        var consolePagePath = workDir.Combine("docs", "console.md");
        var consoleWithActions = await File.ReadAllTextAsync(consolePagePath, ct);
        await File.WriteAllTextAsync(consolePagePath, AnyCSharpFenceRegex().Replace(consoleWithActions, string.Empty), new UTF8Encoding(false), ct);
        var withoutConsole = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(await DocfxEnvironment.RunGenerateRunActionsAsync(work, [], ct), "without console"));
        Assert.DoesNotContain(withoutConsole, e => string.Equals(e["file"]?.GetValue<string>(), consolePagePath, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("docfx-run-actions:start", await File.ReadAllTextAsync(consolePagePath, ct), StringComparison.Ordinal);
        await File.WriteAllTextAsync(consolePagePath, consoleWithActions, new UTF8Encoding(false), ct);

        // Legacy hidden harness fails the recipe: a hard failure without --verify preserves every previous deliverable
        var manifestBeforeInvalid = await File.ReadAllTextAsync(workDir.Combine("run-actions.manifest.json"), ct);
        var packagesPageBeforeInvalid = await File.ReadAllTextAsync(workDir.Combine("docs", "packages.md"), ct);
        var invalidRecipe = scenario.PackageRecipe.DeepClone().AsObject();
        invalidRecipe["harness"] = new JsonObject { ["members"] = "public sealed class HiddenTest { [Fact] public void Hidden() {} }" };
        var partialResult = scenario.First.Single(e => e["file"]!.GetValue<string>().Replace('\\', '/').EndsWith("/partial.md", StringComparison.Ordinal));
        var intrinsic = new JsonObject
        {
            ["uid"] = partialResult["uid"]?.GetValue<string>(),
            ["sourceSha256"] = partialResult["sourceSha256"]!.GetValue<string>(),
            ["intrinsicLimitation"] = "Synthetic limitation for coverage classification.",
        };
        var customSettings = workDir.Write("custom-settings.json", new JsonObject { ["examples"] = new JsonArray(invalidRecipe, intrinsic) }.ToJsonString());
        var classRes = await DocfxEnvironment.RunGenerateRunActionsAsync(work, ["--settings", customSettings], ct);
        var classified = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(classRes, "classified"));
        var invalid = classified.Single(e => e["id"]!.GetValue<string>() == resolvedId);
        Assert.Equal(1, classRes.ExitCode);
        Assert.Equal("failed", invalid["status"]!.GetValue<string>());
        Assert.Equal("Unresolved", invalid["coverage"]!.GetValue<string>());
        Assert.Contains("Move the executable C# into the displayed sample", invalid["reason"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(manifestBeforeInvalid, await File.ReadAllTextAsync(workDir.Combine("run-actions.manifest.json"), ct));
        Assert.Equal(packagesPageBeforeInvalid, await File.ReadAllTextAsync(workDir.Combine("docs", "packages.md"), ct));
        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(workDir.Combine("BuildRunActions.ps1"), work, ct)).ExitCode);
        Assert.True(File.Exists(workDir.Combine("run-actions", resolvedId, "native.ps1")));
        Assert.True(File.Exists(workDir.Combine("run-actions", resolvedId, "docker.ps1")));

        // Without the failing recipe the run succeeds: the intrinsic limitation gets Unsupported with no assets
        var intrinsicSettings = workDir.Write("intrinsic-settings.json", new JsonObject { ["examples"] = new JsonArray(scenario.PackageRecipe.DeepClone(), intrinsic.DeepClone()) }.ToJsonString());
        var intrinsicRes = await DocfxEnvironment.RunGenerateRunActionsAsync(work, ["--settings", intrinsicSettings], ct);
        var intrinsicResults = RunActionsTestSupport.ToObjectArray(DocfxEnvironment.ParseJsonOutput(intrinsicRes, "intrinsic"));
        Assert.NotEqual(1, intrinsicRes.ExitCode);
        Assert.DoesNotContain(intrinsicResults, e => e["status"]!.GetValue<string>() == "failed");
        Assert.Equal(0, (await RunActionsTestSupport.RunBuildRunActionsAsync(workDir.Combine("BuildRunActions.ps1"), work, ct)).ExitCode);
        var limitedPartial = intrinsicResults.Single(e => e["id"]!.GetValue<string>() == partialResult["id"]!.GetValue<string>());
        Assert.Equal("Intrinsically non-executable", limitedPartial["coverage"]!.GetValue<string>());
        Assert.Equal("Unsupported", limitedPartial["native"]!.GetValue<string>());
        Assert.Equal("Unsupported", limitedPartial["docker"]!.GetValue<string>());
        Assert.False(File.Exists(workDir.Combine("run-actions", limitedPartial["id"]!.GetValue<string>(), "native.ps1")));
    }
}

/// <summary>Section A6: a page outside the requested repository is refused, also when only the case of the path differs.</summary>
public sealed class RunActionsPathGuardTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task ExternalPage_ShouldBeRefusedAndLeftUnchangedAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var workDir = new TempDirectory();

        // External DocFX path guard with case-only sibling path
        var guardRoot = workDir.Combine("repo");
        var otherRoot = workDir.Combine("Repo");
        Directory.CreateDirectory(guardRoot);
        Directory.CreateDirectory(otherRoot);
        var guardConfig = Path.Combine(guardRoot, "docfx.json");
        var externalPage = Path.Combine(otherRoot, "external.md");
        await File.WriteAllTextAsync(guardConfig, "{\"build\":{\"template\":[\"default\",\"modern\"]}}", new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(externalPage, RunActionsDeliveryScenario.ConsoleContent, new UTF8Encoding(false), ct);
        var overrideJson = new JsonObject
        {
            ["config"] = guardConfig,
            ["examples"] = new JsonArray(new JsonObject
            {
                ["file"] = externalPage,
                ["code"] = "System.Console.WriteLine(42);",
                ["startLine"] = 3,
                ["standalone"] = true,
                ["eligible"] = true,
            }),
        }.ToJsonString();
        var guardRes = await DocfxEnvironment.RunGenerateRunActionsAsync(guardRoot, [], ct, inventoryOverrideJson: overrideJson);
        Assert.NotEqual(0, guardRes.ExitCode);
        Assert.Contains($"Path outside requested repository: {externalPage}", guardRes.StdOut + guardRes.StdErr, StringComparison.Ordinal);
        Assert.Equal(RunActionsDeliveryScenario.ConsoleContent, await File.ReadAllTextAsync(externalPage, ct));
    }
}

/// <summary>
/// Section B of run-actions delivery: all 7 <c>BuildDocfxImage.ps1</c> rewrite/preservation variants
/// (plus idempotence and PowerShell AST syntax) and all 4 <c>docfx.json</c> template-ordering rules.
/// </summary>
public sealed class RunActionsBuildImageAndTemplatesTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task BuildDocfxImageVariants_ShouldRewritePreserveIdempotentlyAndRemainValidPowerShellAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        (string Name, string Input, string Expected)[] variants =
        [
            (
                "already-try-finally",
                "$version = minver -i -t v -v w\ndocfx metadata docfx.json\ntry {\n    docker buildx build -t sample-docfx:$version --platform linux/arm64,linux/amd64 --load -f Dockerfile.docfx .\n}\nfinally {\n    Get-ChildItem -Recurse -Path api -Include *.yml, .manifest | Remove-Item\n}\n",
                "$version = minver -i -t v -v w\ndocfx metadata docfx.json\n& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\ntry {\n    docker buildx build -t sample-docfx:$version --platform linux/arm64,linux/amd64 --load -f Dockerfile.docfx .\n}\nfinally {\n    Get-ChildItem -Recurse -Path api -Include *.yml, .manifest | Remove-Item\n    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {\n        Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force\n    }\n}\n"
            ),
            (
                "partially-wired-crlf",
                "$version = minver -i -t v -v w\r\ndocfx metadata docfx.json\r\n& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\r\ndocker buildx build -t xunit-docfx:$version --platform linux/arm64,linux/amd64 --load -f Dockerfile.docfx .\r\nget-childItem -recurse -path api -include *.yml, .manifest | remove-item\r\n",
                "$version = minver -i -t v -v w\r\ndocfx metadata docfx.json\r\n& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\r\ntry {\r\n    docker buildx build -t xunit-docfx:$version --platform linux/arm64,linux/amd64 --load -f Dockerfile.docfx .\r\n}\r\nfinally {\r\n    get-childItem -recurse -path api -include *.yml, .manifest | remove-item\r\n    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {\r\n        Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force\r\n    }\r\n}\r\n"
            ),
            (
                "customized-flat",
                "param([string] $Registry = 'ghcr.io/example')\n$version = minver -i -t v -v w\nWrite-Host \"Building $Registry/docs:$version\"\n# & (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\ndocfx metadata docfx.json\ndocker buildx build -t \"$Registry/docs:$version\" -f Dockerfile.docfx .\nget-childItem -recurse -path api -include *.yml, .manifest | remove-item\n",
                "param([string] $Registry = 'ghcr.io/example')\n$version = minver -i -t v -v w\nWrite-Host \"Building $Registry/docs:$version\"\n# & (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\ndocfx metadata docfx.json\n& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\ntry {\n    docker buildx build -t \"$Registry/docs:$version\" -f Dockerfile.docfx .\n}\nfinally {\n    get-childItem -recurse -path api -include *.yml, .manifest | remove-item\n    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {\n        Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force\n    }\n}\n"
            ),
            (
                "customized-try-finally",
                "param([string] $Tag = 'dev')\ndocfx metadata docfx.json\ntry {\n    Write-Host \"Start $Tag\"\n    docker buildx build -t \"custom:$Tag\" -f Dockerfile.docfx .\n}\nfinally {\n    get-childItem -recurse -path api -include *.yml, .manifest | remove-item\n    Write-Host 'Done'\n}\n",
                "param([string] $Tag = 'dev')\ndocfx metadata docfx.json\n& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\ntry {\n    Write-Host \"Start $Tag\"\n    docker buildx build -t \"custom:$Tag\" -f Dockerfile.docfx .\n}\nfinally {\n    get-childItem -recurse -path api -include *.yml, .manifest | remove-item\n    Write-Host 'Done'\n    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {\n        Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force\n    }\n}\n"
            ),
            (
                "customized-try-catch",
                "$version = minver -i -t v -v w\ndocfx metadata docfx.json\ntry {\n    docker buildx build -t custom-docfx:$version -f Dockerfile.docfx .\n}\ncatch {\n    Write-Error $_\n    throw\n}\n",
                "$version = minver -i -t v -v w\ndocfx metadata docfx.json\n& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\ntry {\n    docker buildx build -t custom-docfx:$version -f Dockerfile.docfx .\n}\ncatch {\n    Write-Error $_\n    throw\n}\nfinally {\n    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {\n        Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force\n    }\n}\n"
            ),
            (
                "customized-multiline-poststep",
                "param([string] $Tag = 'latest')\ndocfx metadata docfx.json\ndocker buildx build `\n    -t \"custom-docs:$Tag\" `\n    -f Dockerfile.docfx .\nWrite-Host \"Built $Tag\"\n",
                "param([string] $Tag = 'latest')\ndocfx metadata docfx.json\n& (Join-Path $PSScriptRoot 'BuildRunActions.ps1')\ntry {\n    docker buildx build `\n        -t \"custom-docs:$Tag\" `\n        -f Dockerfile.docfx .\n}\nfinally {\n    if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'run-actions')) {\n        Remove-Item -LiteralPath (Join-Path $PSScriptRoot 'run-actions') -Recurse -Force\n    }\n}\nWrite-Host \"Built $Tag\"\n"
            ),
            (
                "customized-non-docker",
                "param([string] $Env = 'prod')\n& (Join-Path $PSScriptRoot 'CustomPipeline.ps1') -Env $Env\n",
                "param([string] $Env = 'prod')\n& (Join-Path $PSScriptRoot 'CustomPipeline.ps1') -Env $Env\n"
            ),
        ];

        using var root = new TempDirectory();
        foreach (var (name, input, expected) in variants)
        {
            var variantRoot = root.Combine("build-image-" + name);
            Directory.CreateDirectory(variantRoot);
            var variantConfig = Path.Combine(variantRoot, "docfx.json");
            var variantScript = Path.Combine(variantRoot, "BuildDocfxImage.ps1");
            await File.WriteAllTextAsync(variantConfig, "{\"build\":{\"template\":[\"default\",\"modern\"]}}", new UTF8Encoding(false), ct);
            await File.WriteAllTextAsync(variantScript, input, new UTF8Encoding(false), ct);

            var overrideJson = new JsonObject { ["config"] = variantConfig, ["examples"] = new JsonArray() }.ToJsonString();
            var run1 = await DocfxEnvironment.RunGenerateRunActionsAsync(variantRoot, [], ct, inventoryOverrideJson: overrideJson);
            Assert.True(run1.ExitCode == 0, $"Variant {name} failed: {run1.StdOut}{run1.StdErr}");
            var actual = await File.ReadAllTextAsync(variantScript, ct);
            Assert.Equal(expected, actual);
            await RunActionsTestSupport.AssertValidPowerShellSyntaxAsync(actual, name, ct);

            var beforeHash = RunActionsTestSupport.Sha256FileUpper(variantScript);
            var beforeTicks = File.GetLastWriteTimeUtc(variantScript).Ticks;
            var run2 = await DocfxEnvironment.RunGenerateRunActionsAsync(variantRoot, [], ct, inventoryOverrideJson: overrideJson);
            Assert.Equal(0, run2.ExitCode);
            Assert.Equal(beforeHash, RunActionsTestSupport.Sha256FileUpper(variantScript));
            Assert.Equal(beforeTicks, File.GetLastWriteTimeUtc(variantScript).Ticks);
        }
    }

    [Fact]
    public async Task DocfxTemplateOrdering_ShouldPlaceModernBeforeMsStyleAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        (string Name, string?[]? Initial, bool CreateModernMain, string[] Expected)[] cases =
        [
            ("implicit-default", null, false, ["default", "templates/modern"]),
            ("previous-null-base", [null, "templates/modern"], true, ["default", "templates/modern"]),
            ("ms-style-without-modern", ["default", "modern", "templates/ms-style"], false, ["default", "modern", "templates/modern", "templates/ms-style"]),
            ("ms-style-before-existing-modern", ["default", "modern", "templates/ms-style", "templates/modern"], true, ["default", "modern", "templates/modern", "templates/ms-style"]),
        ];

        using var root = new TempDirectory();
        foreach (var (name, initial, createModernMain, expected) in cases)
        {
            var caseRoot = root.Combine("template-order-" + name);
            Directory.CreateDirectory(caseRoot);
            var caseConfig = Path.Combine(caseRoot, "docfx.json");
            var buildObj = new JsonObject { ["dest"] = "_site" };
            if (initial is not null)
            {
                buildObj["template"] = new JsonArray(initial.Select(t => t is null ? null : JsonValue.Create(t)).ToArray());
            }
            await File.WriteAllTextAsync(caseConfig, new JsonObject { ["build"] = buildObj }.ToJsonString(), new UTF8Encoding(false), ct);
            if (createModernMain)
            {
                var modernPublic = Path.Combine(caseRoot, "templates", "modern", "public");
                Directory.CreateDirectory(modernPublic);
                await File.WriteAllTextAsync(Path.Combine(modernPublic, "main.js"), "export default {};\n", new UTF8Encoding(false), ct);
            }

            var overrideJson = new JsonObject { ["config"] = caseConfig, ["examples"] = new JsonArray() }.ToJsonString();
            var run = await DocfxEnvironment.RunGenerateRunActionsAsync(caseRoot, [], ct, inventoryOverrideJson: overrideJson);
            Assert.True(run.ExitCode == 0, $"Template order case {name} failed: {run.StdOut}{run.StdErr}");
            var actual = JsonNode.Parse(await File.ReadAllTextAsync(caseConfig, ct))!["build"]!["template"]!.AsArray()
                .Select(n => n!.GetValue<string>()).ToArray();
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task BuildRunActions_ShouldEnforceCaseSensitiveLowercaseTransportNamesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var scriptPath = Path.Combine(RepositoryPaths.DocfxAssets, "BuildRunActions.ps1");
        using var root = new TempDirectory();

        static JsonObject CreateManifest(string id, string framework, params JsonNode?[] transports) => new()
        {
            ["schemaVersion"] = 1,
            ["examples"] = new JsonArray(new JsonObject
            {
                ["id"] = id,
                ["exampleId"] = "Demo.Example#1",
                ["uid"] = "Demo.Example",
                ["fenceOrdinal"] = 1,
                ["strategy"] = "standalone",
                ["transports"] = new JsonArray(transports),
                ["image"] = "codebeltnet/csrun:10",
                ["manifest"] = new JsonObject
                {
                    ["schemaVersion"] = 1,
                    ["mode"] = "console",
                    ["framework"] = framework,
                    ["dependsOn"] = new JsonArray(),
                    ["source"] = "using System;\nConsole.WriteLine(\"ok\");"
                }
            })
        };

        // Mixed-case transport names must be rejected consistently across modern and .NET Framework targets.
        (string CaseName, string Framework, JsonNode?[] Transports, string ExpectedRejected)[] invalidCases =
        [
            ("mixed-native-net10", "net10.0", [JsonValue.Create("Native")], "Native"),
            ("mixed-docker-net10", "net10.0", [JsonValue.Create("native"), JsonValue.Create("Docker")], "Docker"),
            ("upper-docker-net10", "net10.0", [JsonValue.Create("DOCKER")], "DOCKER"),
            ("mixed-docker-net48", "net48", [JsonValue.Create("native"), JsonValue.Create("Docker")], "Docker"),
            ("non-string-transport", "net10.0", [JsonValue.Create(42)], "42"),
        ];

        const string id = "0123456789abcdef01234567";
        foreach (var (caseName, framework, transports, expectedRejected) in invalidCases)
        {
            var caseDir = root.Combine(caseName);
            Directory.CreateDirectory(caseDir);
            var manifestPath = Path.Combine(caseDir, "run-actions.manifest.json");
            var outputRoot = Path.Combine(caseDir, "run-actions");
            await File.WriteAllTextAsync(manifestPath, CreateManifest(id, framework, transports).ToJsonString(), new UTF8Encoding(false), ct);

            var run = await RunActionsTestSupport.RunBuildRunActionsAsync(scriptPath, caseDir, ct, "-ManifestPath", manifestPath, "-OutputRoot", outputRoot);
            Assert.NotEqual(0, run.ExitCode);
            Assert.Contains($"Unsupported transport '{expectedRejected}' for {id}", run.StdErr + run.StdOut, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(outputRoot, id, "Docker.ps1")), $"{caseName} must not materialize mixed-case Docker.ps1.");
            Assert.False(File.Exists(Path.Combine(outputRoot, id, "docker.ps1")), $"{caseName} must not materialize docker.ps1.");
        }

        // Canonical lowercase transport names succeed on both net10.0 (paired) and net48 (native-only).
        var validNet10Dir = root.Combine("valid-net10");
        Directory.CreateDirectory(validNet10Dir);
        var validNet10Manifest = Path.Combine(validNet10Dir, "run-actions.manifest.json");
        var validNet10Out = Path.Combine(validNet10Dir, "run-actions");
        await File.WriteAllTextAsync(validNet10Manifest, CreateManifest(id, "net10.0", JsonValue.Create("native"), JsonValue.Create("docker")).ToJsonString(), new UTF8Encoding(false), ct);
        var validNet10Run = await RunActionsTestSupport.RunBuildRunActionsAsync(scriptPath, validNet10Dir, ct, "-ManifestPath", validNet10Manifest, "-OutputRoot", validNet10Out);
        Assert.True(validNet10Run.ExitCode == 0, validNet10Run.StdOut + validNet10Run.StdErr);
        Assert.True(File.Exists(Path.Combine(validNet10Out, id, "native.ps1")));
        Assert.True(File.Exists(Path.Combine(validNet10Out, id, "docker.ps1")));

        var validNet48Dir = root.Combine("valid-net48");
        Directory.CreateDirectory(validNet48Dir);
        var validNet48Manifest = Path.Combine(validNet48Dir, "run-actions.manifest.json");
        var validNet48Out = Path.Combine(validNet48Dir, "run-actions");
        await File.WriteAllTextAsync(validNet48Manifest, CreateManifest(id, "net48", JsonValue.Create("native"), JsonValue.Create("docker")).ToJsonString(), new UTF8Encoding(false), ct);
        var validNet48Run = await RunActionsTestSupport.RunBuildRunActionsAsync(scriptPath, validNet48Dir, ct, "-ManifestPath", validNet48Manifest, "-OutputRoot", validNet48Out);
        Assert.True(validNet48Run.ExitCode == 0, validNet48Run.StdOut + validNet48Run.StdErr);
        Assert.True(File.Exists(Path.Combine(validNet48Out, id, "native.ps1")));
        Assert.False(File.Exists(Path.Combine(validNet48Out, id, "docker.ps1")));
    }
}
