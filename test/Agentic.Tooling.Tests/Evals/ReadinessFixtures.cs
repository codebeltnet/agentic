using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Readiness cases built from the maintained DocFX eval declarations (evals 138 and 139). Network assets and external
/// services are replaced with offline fixtures while the declared commands and output patterns stay as they are.
/// </summary>
internal static class ReadinessFixtures
{
    internal sealed record Arm(TestRun Run, JsonObject Contract, string? DownloadPath);

    /// <summary>Offline stand-ins for the executables the declarations probe, written first on the test's PATH.</summary>
    public static void AddExecutables(string bin)
    {
        FakeHarness.WriteFixedOutputCommand(bin, "dotnet",
            [("--info", ".NET SDK fixture"), ("--list-sdks", "10.0.404 [fixture]"), ("--list-runtimes", "Microsoft.NETCore.App 10.0.0 [fixture]"), ("restore", "restored"), ("build", "built")]);
        FakeHarness.WriteFixedOutputCommand(bin, "docfx", [("--version", "2.81.0")]);
        FakeHarness.WriteFixedOutputCommand(bin, "docker", [("info", "29.0.0/linux")]);
        FakeHarness.WriteFixedOutputCommand(bin, "rg", [("--version", "ripgrep fixture")]);
    }

    public static Arm Create(TestRun run, int evalId)
    {
        var cases = EvalPaths.ReadJsonNode(SkillScript.Path("skills/dotnet-docfx-digest/evals/evals.json"));
        var declared = (cases["evals"] as JsonArray)!.OfType<JsonObject>().Single(e => EvalPaths.ReadInt(e["id"]) == evalId)["prerequisites"]!.AsObject();
        var contract = EvalPaths.ReadJsonNode(run.Path).AsObject();
        contract["evalId"] = evalId;
        contract["skillExposure"] = "entrypoint";
        var probes = (JsonArray)declared["probes"]!.DeepClone();
        // These tests verify the probe outcomes, not their speed: starting pwsh can exceed the default deadline on a busy CI runner.
        foreach (var probe in probes.OfType<JsonObject>().Where(probe => probe["timeoutMs"] is null)) probe["timeoutMs"] = 30000;
        var requirements = new JsonObject
        {
            ["executables"] = declared["executables"]!.DeepClone(),
            ["probes"] = probes,
            ["dotnetTools"] = new JsonArray((declared["dotnetTools"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(t => (JsonNode?)new JsonObject { ["executable"] = t["executable"]!.DeepClone(), ["source"] = "installed", ["requested_version"] = t["version"]!.DeepClone() }).ToArray()),
            ["skills"] = new JsonArray(),
            ["downloads"] = new JsonArray(),
            ["stagedHome"] = new JsonArray(),
        };

        var restoreDirectory = Directory.CreateDirectory(Path.Combine(run.Root, "home", "restore-probe")).FullName;
        File.WriteAllText(Path.Combine(restoreDirectory, "Probe.csproj"), $"<Project><TargetFramework>{PackageIntegrity.JsonText(declared["restore"]!["framework"])}</TargetFramework></Project>");
        File.WriteAllText(Path.Combine(restoreDirectory, "NuGet.Config"), "<configuration/>");
        ((JsonArray)requirements["stagedHome"]!).Add(new JsonObject { ["path"] = "home/restore-probe", ["sha256"] = EvalReadiness.HashTree(restoreDirectory, []) });
        probes.Add(new JsonObject { ["id"] = "nuget-restore", ["command"] = new JsonArray("dotnet", "restore", "{run}/home/restore-probe/Probe.csproj", "--configfile", "{run}/home/restore-probe/NuGet.Config"), ["timeoutMs"] = 45000 });
        probes.Add(new JsonObject { ["id"] = "dotnet-build", ["command"] = new JsonArray("dotnet", "build", "{run}/home/restore-probe/Probe.csproj", "--no-restore", "--nologo"), ["timeoutMs"] = 45000 });

        string? downloadPath = null;
        if (evalId == 139)
        {
            var dependencies = Path.Combine(run.Root, "dependencies");
            var tools = Directory.CreateDirectory(Path.Combine(dependencies, "tools")).FullName;
            foreach (var name in (declared["skills"] as JsonArray ?? []).Select(n => PackageIntegrity.JsonText(n)))
            {
                var path = Directory.CreateDirectory(Path.Combine(dependencies, name)).FullName;
                File.Copy(SkillScript.Path($"skills/{name}/SKILL.md"), Path.Combine(path, "SKILL.md"));
                ((JsonArray)requirements["skills"]!).Add(new JsonObject { ["path"] = $"dependencies/{name}", ["sha256"] = EvalReadiness.HashTree(path, []) });
            }

            var downloadName = PackageIntegrity.JsonText(declared["downloads"]![0]!["file"]);
            downloadPath = Path.Combine(tools, downloadName);
            // The declared engine download, replaced offline by a script that proves the probe's isolated environment.
            File.WriteAllText(downloadPath, """
                param($Framework, $Source)
                if ($Framework -ne 'net10.0' -or $Source -notmatch 'agentic-csrun-ready') { throw 'Incorrect engine arguments.' }
                if ($env:OPENAI_API_KEY -or $env:ANTHROPIC_API_KEY -or $env:CLAUDE_CONFIG_DIR -or $env:CODEX_HOME -or $env:AGENTIC_GLOBAL_SECRET) { throw 'Readiness inherited credentials or ambient configuration.' }
                $projection = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
                if ((Get-Location).Path -ne (Join-Path $projection 'repo') -or $env:HOME -ne (Join-Path $projection 'home')) { throw 'Readiness used the wrong working directory or home.' }
                if (-not (Test-Path -LiteralPath '../dependencies/dotnet-csrun/SKILL.md') -or (Test-Path -LiteralPath '../eval-metadata.json')) { throw 'Readiness has the wrong staged inputs.' }
                Write-Output 'agentic-csrun-ready'

                """);
            ((JsonArray)requirements["downloads"]!).Add(new JsonObject { ["path"] = $"dependencies/tools/{downloadName}", ["sha256"] = EvalPaths.FileSha256Hex(downloadPath) });
            if (PackageIntegrity.JsonText(contract["mode"]) == "with_skill")
            {
                var target = $"dependencies/{PackageIntegrity.JsonText(contract["candidateSkillName"])}";
                Directory.Move(Path.Combine(run.Root, PackageIntegrity.JsonText(contract["skillDirectory"])), Path.Combine(run.Root, target));
                contract["skillDirectory"] = target;
            }
        }

        contract["prerequisites"] = requirements;
        EvalPaths.WriteJsonFile(run.Path, contract);
        return new Arm(run, contract, downloadPath);
    }

    /// <summary>Both arms declare the same prerequisites, and each preflight verifies every one of them through <paramref name="transport"/>.</summary>
    public static async Task AssertPreflightsAsync(IReadOnlyList<Arm> arms, Func<string, Task<JsonObject>> preflight, string transport)
    {
        Assert.Equal(EvalPaths.JsonFingerprint(arms[0].Contract["prerequisites"]), EvalPaths.JsonFingerprint(arms[1].Contract["prerequisites"]));
        // The arms are independent, so their preflights (each running every declared probe) run concurrently.
        var results = await Task.WhenAll(arms.Select(arm => preflight(arm.Run.Path)));
        foreach (var (arm, result) in arms.Zip(results))
        {
            var label = $"Eval {EvalPaths.ReadInt(arm.Contract["evalId"])} {PackageIntegrity.JsonText(arm.Contract["mode"])}";
            Assert.True(PackageIntegrity.JsonText(result["status"]) == "compatible", $"{label} preflight failed: {result["reasons"]?.ToJsonString()}");
            var requirements = arm.Contract["prerequisites"]!;
            var expected = new List<string> { "isolated-shell-environment" };
            expected.AddRange((requirements["executables"] as JsonArray ?? []).Select(n => "executable:" + PackageIntegrity.JsonText(n)));
            expected.AddRange((requirements["probes"] as JsonArray ?? []).Select(n => PackageIntegrity.JsonText(n!["id"])));
            expected.Add("tool-version:docfx");
            var checks = (result["readiness"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            Assert.Equal(expected.Order(StringComparer.Ordinal), checks.Select(c => PackageIntegrity.JsonText(c["id"])).Order(StringComparer.Ordinal));
            Assert.All(checks, c =>
            {
                Assert.Equal(transport, PackageIntegrity.JsonText(c["transport"]));
                Assert.Equal("ready", PackageIntegrity.JsonText(c["status"]));
            });
        }
    }
}
