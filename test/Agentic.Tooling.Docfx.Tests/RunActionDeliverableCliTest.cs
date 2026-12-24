using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

internal static class RunActionDeliverableSupport
{
    public const string Interim = "INTERIM_ARTIFACT_IN_WORKTREE";
    public const string Settings = ".docfx/run-actions.settings.json";
    public const string Manifest = ".docfx/run-actions.manifest.json";
    public const string FirstPage = ".docfx/api/types/Acme.P00.Box00.md";
    public const string WrapperPath = ".docfx/run-actions/0123456789abcdef01234567/native.ps1";
    public static readonly string[] Csrun = ["--operation", "repair-csrun"];


    public static JsonObject ValidateInProcess(string repo, params string[] args)
    {
        var outputText = ConsoleCapture.Run(() =>
            DocfxValidator.Run(["--repo-root", repo, .. args, "--json", "--quiet"]));
        return (JsonNode.Parse(outputText) ?? throw new InvalidOperationException("Expected JSON output from DocfxValidator.")).AsObject();
    }

    public static async Task<JsonObject> ValidateCliAsync(string repo, params string[] args)
    {
        var assembly = await BuiltDocfxApp.DocfxAsync();
        var result = await BuiltDocfxApp.RunAsync(
            "dotnet",
            [assembly, "docfx", "--repo-root", repo, .. args, "--json", "--quiet"],
            repo,
            TestContext.Current.CancellationToken);
        return (JsonNode.Parse(result.StdOut) ?? throw new InvalidOperationException(result.StdErr)).AsObject();
    }

    public static Task<CliRunResult> GenerateAsync(string repo, params string[] args) =>
        DocfxEnvironment.RunGenerateRunActionsAsync(repo, args, TestContext.Current.CancellationToken);

    /// <summary>Black-box run of the built <c>docfx.cs --generate-run-actions</c> entry point.</summary>
    public static async Task<CliRunResult> GenerateCliAsync(string repo, params string[] args)
    {
        var assembly = await BuiltDocfxApp.DocfxAsync().ConfigureAwait(false);
        return await BuiltDocfxApp.RunAsync(
            DocfxEnvironment.DotnetPath,
            [assembly, "docfx", "--generate-run-actions", "--repo-root", repo, .. args],
            repo,
            TestContext.Current.CancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> GitAsync(string repo, params string[] args)
    {
        var result = await BuiltDocfxApp.RunAsync(
            "git",
            ["-c", "core.autocrlf=false", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "-c", "maintenance.auto=false", .. args],
            repo,
            TestContext.Current.CancellationToken);
        return result.ExitCode == 0 ? result.StdOut.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)}: {result.StdErr}");
    }

    public static async Task InitializeGitAsync(string repo)
    {
        await GitAsync(repo, "init", "--quiet");
        await CommitAsync(repo);
    }

    public static async Task CommitAsync(string repo)
    {
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "--quiet", "--message", "fixture");
    }

    public static async Task CreateRepositoryAsync(string repo, string? template = null)
    {
        CliFixtureRepositories.CreateAcmeRepository(repo, projects: 1, examplesPerProject: 2);
        if (template is not null)
        {
            EditConfig(repo, config => config["build"]!["template"]!.AsArray().Add(template));
        }

        await InitializeGitAsync(repo);
    }

    public static void EditConfig(string repo, Action<JsonNode> edit)
    {
        var path = Full(repo, ".docfx/docfx.json");
        var config = JsonNode.Parse(File.ReadAllText(path))!;
        edit(config);
        File.WriteAllText(path, config.ToJsonString());
    }

    public static void WriteSettings(string repo, params string[] types) => WriteSettingsVersion(repo, "1.0.0", types);

    public static void WriteSettingsVersion(string repo, string version, params string[] types)
    {
        var recipes = types.Select(type =>
        {
            var page = File.ReadAllText(Full(repo, $".docfx/api/types/Acme.P00.{type}.md"));
            var start = page.IndexOf("```csharp\n", StringComparison.Ordinal) + "```csharp\n".Length;
            var code = page[start..page.IndexOf("\n```", start, StringComparison.Ordinal)];
            return Recipe($"Acme.P00.{type}", 1, code, version);
        }).ToArray();
        File.WriteAllText(Full(repo, Settings), new JsonObject { ["examples"] = new JsonArray(recipes) }.ToJsonString());
    }

    public static JsonNode Recipe(string uid, int ordinal, string code, string version) => new JsonObject
    {
        ["uid"] = uid,
        ["exampleId"] = $"{uid}#{ordinal}",
        ["fenceOrdinal"] = ordinal,
        ["sourceSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))),
        ["manifest"] = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["mode"] = "console",
            ["framework"] = "net10.0",
            ["dependsOn"] = new JsonArray($"Acme.P00@{version}")
        }
    };

    public static string Entry(string repo, string type) =>
        JsonNode.Parse(File.ReadAllText(Full(repo, Manifest)))!["examples"]!.AsArray().Single(e => Text(e!, "uid") == $"Acme.P00.{type}")!.ToJsonString();

    public static void Write(string repo, string path, string content)
    {
        var full = Full(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public static string Full(string repo, string path) => Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));

    public static List<JsonNode> Errors(JsonObject report, string level = "errors") => report[level]!.AsArray().Select(e => e!).ToList();

    public static string Paths(JsonObject report, string code, string level = "errors") =>
        string.Join("|", Errors(report, level).Where(e => Text(e, "code") == code).Select(e => Text(e, "path").Replace('\\', '/')).Distinct().Order(StringComparer.Ordinal));

    public static string RunActionCodes(JsonObject report) =>
        string.Join("|", Errors(report).Concat(Errors(report, "warnings"))
            .Where(e => Text(e, "code").StartsWith("RUN_ACTION_", StringComparison.Ordinal)).Select(e => $"{Text(e, "code")}: {Text(e, "message")}"));

    public static string Text(JsonNode node, string name) => node[name]?.GetValue<string>() ?? string.Empty;

    public static bool CanClaimCompletion(JsonObject report) => report["summary"]!["canClaimCompletion"]!.GetValue<bool>();
}

/// <summary>
/// Deliverable hygiene and broken-content validation matrix. Runs the 30+ repeated validator assertions in-process
/// while verifying the run-action generator, <c>BuildRunActions.ps1</c>, and black-box <c>docfx.cs</c> checks.
/// </summary>
public sealed class RunActionDeliverableValidationTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task FirstRunFailureResumeScratchBrokenContentAndCommittedWrappers_ShouldEnforceDeliverableContract()
    {
        var repo = _temp.Combine("first-run");
        var clone = _temp.Combine("clone");
        await RunActionDeliverableSupport.CreateRepositoryAsync(repo);

        // 1. Valid recipes may exist before the first manifest.
        RunActionDeliverableSupport.WriteSettings(repo, "Box00", "Box01");
        var first = RunActionDeliverableSupport.ValidateInProcess(repo);
        Assert.Equal("", RunActionDeliverableSupport.Paths(first, RunActionDeliverableSupport.Interim));
        Assert.Equal(RunActionDeliverableSupport.Manifest, RunActionDeliverableSupport.Paths(first, "RUN_ACTION_MANIFEST_MISSING", "warnings"));
        Assert.Equal(RunActionDeliverableSupport.Manifest, RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun), "RUN_ACTION_MANIFEST_MISSING"));

        // 2. A failed first generation leaves the recipes and nothing that looks like success.
        var failed = await RunActionDeliverableSupport.GenerateCliAsync(repo, "--verify", "Native", "--engine-path", Path.Combine(repo, "..", "no-engine.ps1"));
        Assert.Equal(1, failed.ExitCode);
        Assert.False(File.Exists(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest)));
        var afterFailure = RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun);
        Assert.Equal("", RunActionDeliverableSupport.Paths(afterFailure, RunActionDeliverableSupport.Interim));
        Assert.Equal(RunActionDeliverableSupport.Manifest, RunActionDeliverableSupport.Paths(afterFailure, "RUN_ACTION_MANIFEST_MISSING"));
        Assert.False(RunActionDeliverableSupport.CanClaimCompletion(afterFailure));

        // 3. Resuming succeeds, and every generated source file is accepted (verified via real docfx.cs CLI).
        File.WriteAllText(RunActionDeliverableSupport.Full(repo, ".gitignore"), "# Build-time run scripts\n/.docfx/run-actions/\n");
        var resumed = await RunActionDeliverableSupport.GenerateCliAsync(repo);
        Assert.True(resumed.ExitCode == 0, "generation resumes: " + resumed.StdErr + resumed.StdOut);
        var untracked = (await RunActionDeliverableSupport.GitAsync(repo, "ls-files", "--others", "--exclude-standard"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(
            ".docfx/BuildRunActions.ps1|.docfx/run-actions.manifest.json|.docfx/run-actions.settings.json|.docfx/templates/modern/public/main.js|.docfx/templates/modern/public/run-actions.js|.gitignore",
            string.Join("|", untracked.Order(StringComparer.Ordinal)));
        var complete = await RunActionDeliverableSupport.ValidateCliAsync(repo, RunActionDeliverableSupport.Csrun);
        Assert.Equal("", RunActionDeliverableSupport.Paths(complete, RunActionDeliverableSupport.Interim));
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(complete));

        // 4. An enriched repository updates its recipes.
        await RunActionDeliverableSupport.CommitAsync(repo);
        RunActionDeliverableSupport.WriteSettingsVersion(repo, "1.0.1", "Box00", "Box01");
        var genResult = await RunActionDeliverableSupport.GenerateAsync(repo);
        Assert.True(genResult.ExitCode == 0, $"GenerateAsync failed (exit {genResult.ExitCode}): {genResult.StdErr}{genResult.StdOut}");
        Assert.Contains("Acme.P00@1.0.1", File.ReadAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest)), StringComparison.Ordinal);
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun)));
        await RunActionDeliverableSupport.CommitAsync(repo);

        // A clean checkout can create the run scripts from source alone.
        await RunActionDeliverableSupport.GitAsync(Path.GetDirectoryName(repo)!, "clone", "--quiet", repo, clone);
        var materialized = await BuiltDocfxApp.RunAsync(
            "pwsh",
            ["-NoProfile", "-NonInteractive", "-File", RunActionDeliverableSupport.Full(clone, ".docfx/BuildRunActions.ps1")],
            clone,
            TestContext.Current.CancellationToken);
        Assert.True(materialized.ExitCode == 0, "a clean checkout materializes: " + materialized.StdErr);
        Assert.Equal(4, Directory.GetFiles(RunActionDeliverableSupport.Full(clone, ".docfx/run-actions"), "*.ps1", SearchOption.AllDirectories).Length);
        Assert.Equal("", await RunActionDeliverableSupport.GitAsync(clone, "status", "--porcelain"));
        Assert.Equal("", RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(clone), RunActionDeliverableSupport.Interim));

        // 6 & 7. Classification must not become a blanket exemption.
        string[] scratch =
        [
            ".docfx/BuildRunActions.cs",
            ".docfx/helper.ps1",
            ".docfx/notes.json",
            ".docfx/notes.md",
            ".docfx/run-actions.settings.backup.json",
            ".docfx/templates/modern/public/helper.js",
            ".docfx/templates/other/public/main.js",
            ".docfx/templates/other/public/run-actions.js",
            ".docfx/tools/run-actions.settings.json",
            "run-actions.settings.json",
            "_site/index.html",
            ".docfx/.gitignore"
        ];
        foreach (var path in scratch)
        {
            RunActionDeliverableSupport.Write(repo, path, path.EndsWith(".gitignore", StringComparison.Ordinal) ? "run-actions/\n*.log\n" : "{}");
        }

        RunActionDeliverableSupport.EditConfig(repo, config => config["build"]!["dest"] = "../_site");
        RunActionDeliverableSupport.Write(repo, RunActionDeliverableSupport.WrapperPath, "'native'");
        RunActionDeliverableSupport.Write(repo, ".docfx/run-actions/index.json", "{}");
        await RunActionDeliverableSupport.GitAsync(repo, "add", "--force", RunActionDeliverableSupport.WrapperPath, ".docfx/run-actions/index.json");
        var expectedScratch = string.Join("|", scratch.Append(RunActionDeliverableSupport.WrapperPath).Append(".docfx/run-actions/index.json").Order(StringComparer.Ordinal));
        var scratchReport = RunActionDeliverableSupport.ValidateInProcess(repo);
        Assert.Equal(expectedScratch, RunActionDeliverableSupport.Paths(scratchReport, RunActionDeliverableSupport.Interim));
        Assert.Contains("DocFX build time", RunActionDeliverableSupport.Errors(scratchReport).First(e => RunActionDeliverableSupport.Text(e, "path") == RunActionDeliverableSupport.WrapperPath)["message"]!.GetValue<string>(), StringComparison.Ordinal);

        // 8. A UID scope does not hide scratch files.
        Assert.Equal(expectedScratch, RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo, "--uid", "Acme.P00.Box00"), RunActionDeliverableSupport.Interim));

        await RunActionDeliverableSupport.GitAsync(repo, "reset", "--hard", "--quiet");
        await RunActionDeliverableSupport.GitAsync(repo, "clean", "-fdq");
        RunActionDeliverableSupport.Write(repo, ".docfx/.gitignore", "run-actions/\n");
        Assert.Equal("", RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo), RunActionDeliverableSupport.Interim));
        await RunActionDeliverableSupport.GitAsync(repo, "clean", "-fdq");

        // 10. A legitimate file with wrong content is not scratch, and blocks completion under its own code.
        var settingsText = File.ReadAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Settings));
        foreach (var (content, problem) in new[]
                 {
                     ("{ not json", "cannot be read"),
                     ("[]", "'examples' array"),
                     ("{\"examples\":[{\"uid\":\"Acme.P00.Box00\",\"sourceSha256\":\"abc\",\"manifest\":{}}]}", "sourceSha256"),
                     (settingsText.Replace("\"manifest\"", "\"harness\"", StringComparison.Ordinal), "'harness' is no longer supported"),
                     (settingsText.Replace("\"manifest\"", "\"unknown\"", StringComparison.Ordinal), "a recipe needs"),
                     (settingsText.Replace("\"manifest\"", "\"intrinsicLimitation\":\"none\",\"manifest\"", StringComparison.Ordinal), "cannot be combined")
                 })
        {
            File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Settings), content);
            foreach (var arguments in (string[][])[[], RunActionDeliverableSupport.Csrun])
            {
                var report = RunActionDeliverableSupport.ValidateInProcess(repo, arguments);
                Assert.Equal("", RunActionDeliverableSupport.Paths(report, RunActionDeliverableSupport.Interim));
                Assert.Contains(problem, RunActionDeliverableSupport.Errors(report).First(e => RunActionDeliverableSupport.Text(e, "code") == "RUN_ACTION_SETTINGS_INVALID")["message"]!.GetValue<string>(), StringComparison.Ordinal);
                Assert.False(RunActionDeliverableSupport.CanClaimCompletion(report));
            }
        }

        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Settings), settingsText);
        var manifestText = File.ReadAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest));
        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest), "{");
        Assert.Equal(RunActionDeliverableSupport.Manifest, RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo), "RUN_ACTION_MANIFEST_INVALID"));

        var partial = JsonNode.Parse(manifestText)!;
        var removed = partial["examples"]!.AsArray().Single(e => RunActionDeliverableSupport.Text(e!, "uid") == "Acme.P00.Box00")!;
        partial["examples"]!.AsArray().Remove(removed);
        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest), partial.ToJsonString());
        var missingEntry = RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun);
        Assert.Equal(RunActionDeliverableSupport.FirstPage, RunActionDeliverableSupport.Paths(missingEntry, "RUN_ACTION_ENTRY_MISSING"));
        Assert.Equal(RunActionDeliverableSupport.FirstPage, RunActionDeliverableSupport.Paths(missingEntry, "RUN_ACTION_ASSOCIATION_STALE"));
        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest), manifestText.Replace("box.Read(3)", "box.Read(4)", StringComparison.Ordinal));
        Assert.Contains(RunActionDeliverableSupport.FirstPage, RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun), "RUN_ACTION_ENTRY_STALE"), StringComparison.Ordinal);

        var older = JsonNode.Parse(manifestText)!;
        foreach (var entry in older["examples"]!.AsArray())
        {
            entry!.AsObject().Remove("exampleId");
        }

        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest), older.ToJsonString());
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun)));
        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest), manifestText);

        foreach (var path in (string[])[".docfx/BuildRunActions.ps1", ".docfx/templates/modern/public/run-actions.js"])
        {
            File.Delete(RunActionDeliverableSupport.Full(repo, path));
            Assert.Equal(path, RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun), "RUN_ACTION_SOURCE_MISSING"));
            Assert.Equal(path, RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo), "RUN_ACTION_SOURCE_MISSING", "warnings"));
            await RunActionDeliverableSupport.GitAsync(repo, "checkout", "--quiet", "--", path);
        }

        RunActionDeliverableSupport.Write(repo, ".docfx/templates/modern/public/main.js", "export default {};\n");
        Assert.Equal(".docfx/templates/modern/public/main.js", RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun), "RUN_ACTION_SOURCE_MISSING"));
        await RunActionDeliverableSupport.GitAsync(repo, "checkout", "--quiet", "--", ".docfx/templates/modern/public/main.js");
        RunActionDeliverableSupport.EditConfig(repo, config => config["build"]!.AsObject().Remove("resource"));
        Assert.Equal(".docfx/docfx.json", RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun), "RUN_ACTION_SOURCE_MISSING"));
        await RunActionDeliverableSupport.GitAsync(repo, "checkout", "--quiet", "--", ".");
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(RunActionDeliverableSupport.ValidateInProcess(repo, RunActionDeliverableSupport.Csrun)));

        // Committed wrappers alongside a manifest vs legacy layout without manifest.
        RunActionDeliverableSupport.Write(repo, RunActionDeliverableSupport.WrapperPath, "'native'");
        await RunActionDeliverableSupport.GitAsync(repo, "add", "--force", RunActionDeliverableSupport.WrapperPath);
        await RunActionDeliverableSupport.CommitAsync(repo);
        var enriched = RunActionDeliverableSupport.ValidateInProcess(repo);
        Assert.Equal(".docfx/run-actions", RunActionDeliverableSupport.Paths(enriched, "RUN_ACTION_WRAPPER_COMMITTED"));
        await RunActionDeliverableSupport.GitAsync(repo, "rm", "--quiet", "--cached", "-r", ".docfx/run-actions");
        Assert.Equal("", RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo), "RUN_ACTION_WRAPPER_COMMITTED"));

        await RunActionDeliverableSupport.GitAsync(repo, "reset", "--hard", "--quiet");
        File.Delete(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Manifest));
        var legacy = RunActionDeliverableSupport.ValidateInProcess(repo);
        Assert.Equal("", RunActionDeliverableSupport.Paths(legacy, "RUN_ACTION_WRAPPER_COMMITTED"));
        Assert.Equal(".docfx/run-actions", RunActionDeliverableSupport.Paths(legacy, "RUN_ACTION_WRAPPER_COMMITTED", "warnings"));
        Assert.Equal("", RunActionDeliverableSupport.Paths(legacy, RunActionDeliverableSupport.Interim));
    }

    [Fact]
    public async Task RootWorkspace_ShouldDetectGeneratedOutputsAtRepoRoot()
    {
        var repo = _temp.Combine("root-workspace");
        RunActionDeliverableSupport.Write(repo, "src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        RunActionDeliverableSupport.Write(repo, "src/Lib/Thing.cs", "namespace Lib; public sealed class Thing { }");
        RunActionDeliverableSupport.Write(repo, "docfx.json", "{\"metadata\":[{\"src\":[{\"files\":[\"src/**/*.csproj\"]}],\"dest\":\"api\"}],\"build\":{\"content\":[{\"files\":[\"api/**/*.yml\"]}],\"dest\":\"_site\"}}");
        await RunActionDeliverableSupport.InitializeGitAsync(repo);
        RunActionDeliverableSupport.Write(repo, "run-actions.settings.json", "{\"examples\":[]}");
        RunActionDeliverableSupport.Write(repo, "run-actions/0123456789abcdef01234567/docker.ps1", "'docker'");
        RunActionDeliverableSupport.Write(repo, "_site/index.html", "<html></html>");
        RunActionDeliverableSupport.Write(repo, "samples/unrelated.ps1", "'consumer file'");

        Assert.Equal(
            "_site/index.html|run-actions/0123456789abcdef01234567/docker.ps1",
            RunActionDeliverableSupport.Paths(RunActionDeliverableSupport.ValidateInProcess(repo), RunActionDeliverableSupport.Interim));
    }
}

/// <summary>Black-box CLI test: scoped UID and example-ordinal run-action generation preserves untouched entries and ignores sibling stale links.</summary>
public sealed class RunActionDeliverableScopedCliTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task UidScope_ShouldPreserveOtherManifestEntries()
    {
        var repo = _temp.Combine("uid");
        await RunActionDeliverableSupport.CreateRepositoryAsync(repo);
        RunActionDeliverableSupport.WriteSettings(repo, "Box00", "Box01");
        var genResult = await RunActionDeliverableSupport.GenerateAsync(repo);
        Assert.True(genResult.ExitCode == 0, $"GenerateAsync failed (exit {genResult.ExitCode}): {genResult.StdErr}{genResult.StdOut}");
        await RunActionDeliverableSupport.CommitAsync(repo);

        var before = RunActionDeliverableSupport.Entry(repo, "Box01");
        RunActionDeliverableSupport.WriteSettingsVersion(repo, "2.0.0", "Box00", "Box01");
        Assert.Equal(0, (await RunActionDeliverableSupport.GenerateAsync(repo, "--uid=Acme.P00.Box00")).ExitCode);
        Assert.Contains("Acme.P00@2.0.0", RunActionDeliverableSupport.Entry(repo, "Box00"), StringComparison.Ordinal);
        Assert.Equal(before, RunActionDeliverableSupport.Entry(repo, "Box01"));

        var report = await RunActionDeliverableSupport.ValidateCliAsync(repo, [.. RunActionDeliverableSupport.Csrun, "--uid", "Acme.P00.Box00"]);
        Assert.Equal("", RunActionDeliverableSupport.Paths(report, RunActionDeliverableSupport.Interim));
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(report));
    }

    [Fact]
    public async Task UidExampleScope_ShouldIgnoreSiblingStaleAssociation()
    {
        var repo = _temp.Combine("uid-sibling");
        await RunActionDeliverableSupport.CreateRepositoryAsync(repo);
        RunActionDeliverableSupport.Write(repo, RunActionDeliverableSupport.FirstPage, """
            ---
            uid: Acme.P00.Box00
            example:
            - *content
            ---
            The following program creates a `Box00`, reads `3`, and prints the value to standard output.

            ```csharp
            // Program.cs
            using System;
            using Acme.P00;

            var box = new Box00();
            Console.WriteLine($"Value={box.Read(3)}");
            ```

            A second example reads `7` from `Box00`.

            ```csharp
            // Program.cs
            using System;
            using Acme.P00;

            var box = new Box00();
            Console.WriteLine($"Value={box.Read(7)}");
            ```
            """);
        var pageText = File.ReadAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.FirstPage)).Replace("\r\n", "\n", StringComparison.Ordinal);
        var firstStart = pageText.IndexOf("```csharp\n", StringComparison.Ordinal) + "```csharp\n".Length;
        var firstCode = pageText[firstStart..pageText.IndexOf("\n```", firstStart, StringComparison.Ordinal)];
        var secondStart = pageText.IndexOf("```csharp\n", firstStart, StringComparison.Ordinal) + "```csharp\n".Length;
        var secondCode = pageText[secondStart..pageText.IndexOf("\n```", secondStart, StringComparison.Ordinal)];
        var box01Page = File.ReadAllText(RunActionDeliverableSupport.Full(repo, ".docfx/api/types/Acme.P00.Box01.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var box01Start = box01Page.IndexOf("```csharp\n", StringComparison.Ordinal) + "```csharp\n".Length;
        var box01Code = box01Page[box01Start..box01Page.IndexOf("\n```", box01Start, StringComparison.Ordinal)];
        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.Settings), new JsonObject
        {
            ["examples"] = new JsonArray(
                RunActionDeliverableSupport.Recipe("Acme.P00.Box00", 1, firstCode, "1.0.0"),
                RunActionDeliverableSupport.Recipe("Acme.P00.Box00", 2, secondCode, "1.0.0"),
                RunActionDeliverableSupport.Recipe("Acme.P00.Box01", 1, box01Code, "1.0.0"))
        }.ToJsonString());
        await RunActionDeliverableSupport.CommitAsync(repo);

        var enriched = await RunActionDeliverableSupport.GenerateAsync(repo);
        Assert.True(enriched.ExitCode == 0, "both examples on the page are enriched: " + enriched.StdErr + enriched.StdOut);
        await RunActionDeliverableSupport.CommitAsync(repo);

        var enrichedPage = File.ReadAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.FirstPage));
        var secondAttr = enrichedPage.LastIndexOf("data-example-id=\"", StringComparison.Ordinal);
        var secondValueStart = secondAttr + "data-example-id=\"".Length;
        var secondValueEnd = enrichedPage.IndexOf('"', secondValueStart);
        var mutated = enrichedPage[..secondValueStart] + "deadbeefdeadbeefdeadbeef" + enrichedPage[secondValueEnd..];
        File.WriteAllText(RunActionDeliverableSupport.Full(repo, RunActionDeliverableSupport.FirstPage), mutated);

        var scopedGen = await RunActionDeliverableSupport.GenerateAsync(repo, "--uid=Acme.P00.Box00#1");
        Assert.True(scopedGen.ExitCode == 0, "scoped generation for #1 succeeds: " + scopedGen.StdErr + scopedGen.StdOut);
        var scopedFirst = await RunActionDeliverableSupport.ValidateCliAsync(repo, [.. RunActionDeliverableSupport.Csrun, "--uid", "Acme.P00.Box00#1"]);
        Assert.Equal("", RunActionDeliverableSupport.Paths(scopedFirst, "RUN_ACTION_ASSOCIATION_STALE"));
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(scopedFirst));

        Assert.Equal(RunActionDeliverableSupport.FirstPage, RunActionDeliverableSupport.Paths(await RunActionDeliverableSupport.ValidateCliAsync(repo, [.. RunActionDeliverableSupport.Csrun, "--uid", "Acme.P00.Box00#2"]), "RUN_ACTION_ASSOCIATION_STALE"));
        Assert.Equal(RunActionDeliverableSupport.FirstPage, RunActionDeliverableSupport.Paths(await RunActionDeliverableSupport.ValidateCliAsync(repo, [.. RunActionDeliverableSupport.Csrun, "--uid", "Acme.P00.Box00"]), "RUN_ACTION_ASSOCIATION_STALE"));
    }
}

/// <summary>Black-box CLI test: consumer templates inside and outside <c>.docfx</c> are reused for the run-actions toolbar.</summary>
public sealed class RunActionDeliverableTemplateCliTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task ExistingTemplate_ShouldBeReusedInsideDocfxFolder()
    {
        var repo = _temp.Combine("template");
        await RunActionDeliverableSupport.CreateRepositoryAsync(repo, "templates/brand");
        RunActionDeliverableSupport.Write(repo, ".docfx/templates/brand/public/main.js", "export default { start() {} };\n");
        await RunActionDeliverableSupport.CommitAsync(repo);
        RunActionDeliverableSupport.WriteSettings(repo, "Box00", "Box01");

        var genResult = await RunActionDeliverableSupport.GenerateAsync(repo);
        Assert.True(genResult.ExitCode == 0, $"GenerateAsync failed (exit {genResult.ExitCode}): {genResult.StdErr}{genResult.StdOut}");
        Assert.True(File.Exists(RunActionDeliverableSupport.Full(repo, ".docfx/templates/brand/public/run-actions.js")));
        var report = await RunActionDeliverableSupport.ValidateCliAsync(repo, RunActionDeliverableSupport.Csrun);
        Assert.Equal("", RunActionDeliverableSupport.Paths(report, RunActionDeliverableSupport.Interim));
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(report));

        RunActionDeliverableSupport.Write(repo, ".docfx/templates/modern/public/main.js", "import './run-actions.js';\n");
        Assert.Equal(".docfx/templates/modern/public/main.js", RunActionDeliverableSupport.Paths(await RunActionDeliverableSupport.ValidateCliAsync(repo), RunActionDeliverableSupport.Interim));
    }

    [Fact]
    public async Task ExistingTemplate_ShouldBeReusedOutsideDocfxFolder()
    {
        var repo = _temp.Combine("repo-template");
        await RunActionDeliverableSupport.CreateRepositoryAsync(repo, "../templates/brand");
        RunActionDeliverableSupport.Write(repo, "templates/brand/public/main.js", "export default { start() {} };\n");
        await RunActionDeliverableSupport.CommitAsync(repo);
        RunActionDeliverableSupport.WriteSettings(repo, "Box00", "Box01");

        var genResult = await RunActionDeliverableSupport.GenerateAsync(repo);
        Assert.True(genResult.ExitCode == 0, $"GenerateAsync failed (exit {genResult.ExitCode}): {genResult.StdErr}{genResult.StdOut}");
        Assert.True(File.Exists(RunActionDeliverableSupport.Full(repo, "templates/brand/public/run-actions.js")));
        var report = await RunActionDeliverableSupport.ValidateCliAsync(repo, RunActionDeliverableSupport.Csrun);
        Assert.Equal("", RunActionDeliverableSupport.Paths(report, RunActionDeliverableSupport.Interim));
        Assert.Equal("", RunActionDeliverableSupport.RunActionCodes(report));

        File.Delete(RunActionDeliverableSupport.Full(repo, "templates/brand/public/run-actions.js"));
        Assert.Equal("templates/brand/public/run-actions.js", RunActionDeliverableSupport.Paths(await RunActionDeliverableSupport.ValidateCliAsync(repo, RunActionDeliverableSupport.Csrun), "RUN_ACTION_SOURCE_MISSING"));
    }
}

/// <summary>Black-box CLI test: <c>agents.cs</c> refreshes only the managed block and leaves unmanaged guidance byte-identical.</summary>
public sealed class AgentsCliTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    [Fact]
    public async Task AgentsCli_ShouldRefreshOnlyManagedBlock()
    {
        var repo = _temp.Combine("agents");
        Directory.CreateDirectory(repo);
        var agents = await BuiltDocfxApp.AgentsAsync();
        var path = Path.Combine(repo, "AGENTS.md");
        const string before = "# House rules\r\n\r\nKeep this.\r\n\r\n";
        const string after = "\r\n\r\n## More rules\r\n\r\nrun-actions.settings.json is ours.\r\n";
        File.WriteAllText(path, before + "<!-- dotnet-docfx-digest:start -->\r\nOld managed text.\r\n<!-- dotnet-docfx-digest:end -->" + after);

        var refreshed = await BuiltDocfxApp.RunAsync("dotnet", [agents, "docfx-agents", "--repo-root", repo], repo, TestContext.Current.CancellationToken);
        Assert.True(refreshed.ExitCode == 0, "the managed block is refreshed: " + refreshed.StdErr + refreshed.StdOut);
        var text = File.ReadAllText(path);
        Assert.StartsWith(before, text, StringComparison.Ordinal);
        Assert.EndsWith(after, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Old managed text.", text, StringComparison.Ordinal);
        var managed = text[before.Length..^after.Length];
        foreach (var name in (string[])["run-actions.settings.json", "run-actions.manifest.json", "BuildRunActions.ps1", "run-actions/"])
        {
            Assert.Contains(name, managed, StringComparison.Ordinal);
        }

        var check = await BuiltDocfxApp.RunAsync("dotnet", [agents, "docfx-agents", "--repo-root", repo, "--check"], repo, TestContext.Current.CancellationToken);
        Assert.Equal(0, check.ExitCode);
    }

    [Theory]
    [InlineData("<!-- dotnet-docfx-digest:start -->\nOrphaned.\n", "only one of the start/end markers")]
    [InlineData("Orphaned.\n<!-- dotnet-docfx-digest:end -->\n", "only one of the start/end markers")]
    [InlineData("<!-- dotnet-docfx-digest:end -->\nSwapped.\n<!-- dotnet-docfx-digest:start -->\n", "the end marker appears before the start marker")]
    public async Task AgentsCli_ShouldRejectACorruptManagedBlockWithoutChangingTheFile(string content, string expected)
    {
        var repo = _temp.Combine("agents-corrupt");
        Directory.CreateDirectory(repo);
        var agents = await BuiltDocfxApp.AgentsAsync();
        var path = Path.Combine(repo, "AGENTS.md");
        File.WriteAllText(path, content);

        var result = await BuiltDocfxApp.RunAsync("dotnet", [agents, "docfx-agents", "--repo-root", repo], repo, TestContext.Current.CancellationToken);

        Assert.Equal(4, result.ExitCode);
        Assert.Contains(expected, result.StdOut + result.StdErr, StringComparison.Ordinal);
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public async Task AgentsCli_ShouldNameTheCompletionFieldAndScopedStatusesTheCliReports()
    {
        var repo = _temp.Combine("agents-scoped");
        Directory.CreateDirectory(repo);
        var agents = await BuiltDocfxApp.AgentsAsync();

        var created = await BuiltDocfxApp.RunAsync("dotnet", [agents, "docfx-agents", "--repo-root", repo], repo, TestContext.Current.CancellationToken);
        Assert.True(created.ExitCode == 0, "agents.cs failed: " + created.StdErr + created.StdOut);

        var text = File.ReadAllText(Path.Combine(repo, "AGENTS.md"));
        Assert.Contains("scoped-passed", text, StringComparison.Ordinal);
        Assert.Contains("dry-run-passed", text, StringComparison.Ordinal);
        Assert.Contains("framework-scoped-passed", text, StringComparison.Ordinal);
        Assert.Contains("summary.canClaimCompletion", text, StringComparison.Ordinal);
    }
}
