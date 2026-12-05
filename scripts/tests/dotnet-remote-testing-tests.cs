#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../skills/git-worktree-merge/scripts/GitProcess.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

// Deterministic structural, contract, and black-box CLI tests for dotnet-remote-testing.
// Ports validate-skill.ps1 and test-remote-testing.ps1 plus observability & progress-file checks.
if (args.Length < 2 || !File.Exists(args[0]) || !Directory.Exists(args[1]))
{
    throw new ArgumentException("Pass <built remote-test.dll> <skills/dotnet-remote-testing directory>.");
}

var app = Path.GetFullPath(args[0]);
var skillRoot = Path.GetFullPath(args[1]);
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var utf8NoBom = new UTF8Encoding(false);
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));

var pass = 0;
var fail = 0;

void Check(bool ok, string name, string detail = "")
{
    if (ok)
    {
        pass++;
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        fail++;
        Console.Error.WriteLine($"[FAIL] {name}");
        if (!string.IsNullOrWhiteSpace(detail)) Console.Error.WriteLine($"       {detail}");
    }
}

void AssertTrue(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

async Task<Git.Result> InvokeRunnerAsync(params string[] runnerArgs)
{
    var psi = Git.CreateStartInfo(dotnet, skillRoot, [app, .. runnerArgs]);
    return await Git.RunProcessAsync(psi, stop.Token);
}

JsonDocument ParseJson(string stdout)
{
    var start = stdout.IndexOf('{');
    AssertTrue(start >= 0, $"No JSON object in runner stdout: {stdout}");
    return JsonDocument.Parse(stdout[start..]);
}

// === 1. Skill structure & SKILL.md / FORMS.md contracts (from validate-skill.ps1) ===
string[] required =
[
    "SKILL.md", "FORMS.md", "evals/evals.json",
    "scripts/remote-test.cs", "scripts/ExecutableResolver.cs", "scripts/GitProcess.cs", "scripts/ProgressFile.cs", "scripts/windows-owned-process.cs",
    "references/testenvironments-json.md", "references/release-discovery.md", "references/docker-execution.md",
];
foreach (var rel in required)
{
    AssertTrue(File.Exists(Path.Combine(skillRoot, rel.Replace('/', Path.DirectorySeparatorChar))),
        $"Missing required dotnet-remote-testing file: {rel}");
}

var skill = File.ReadAllText(Path.Combine(skillRoot, "SKILL.md"));
string[] contracts =
[
    "testenvironments.json",
    "mcr.microsoft.com/dotnet/sdk",
    "remote-test.cs",
    "Choose a test environment",
    "Do not generate container plumbing",
    "Do not hardcode .NET versions",
    "never silently fall back to local",
    "reproduce",
    "Default action: run the tests",
    "Forbidden as a first response",
    "You were invoked. That is the request. Run the tests.",
    "SelectionRequired",
    "Branch on the exit code",
    "codebeltnet/ubuntu-testrunner",
    "ships exactly **one** runtime",
    "The staged workspace is still a repository",
    "Do not compress this into a bare count",
    "orchestration",
];
foreach (var needle in contracts)
{
    AssertTrue(skill.Contains(needle, StringComparison.Ordinal), $"SKILL.md is missing required contract: {needle}");
}

var bodyMatch = Regex.Match(skill, @"^---\r?\n.*?\r?\n---\r?\n", RegexOptions.Singleline);
var body = bodyMatch.Success ? skill[(bodyMatch.Index + bodyMatch.Length)..] : skill;
var doThisNow = body.IndexOf("## Do this now", StringComparison.Ordinal);
var commandsOffset = body.IndexOf("Commands: ", StringComparison.Ordinal);
AssertTrue(doThisNow >= 0, "SKILL.md must open with a \"## Do this now\" section so the default action is read first.");
AssertTrue(commandsOffset < 0 || commandsOffset > doThisNow, "SKILL.md lists the command surface before \"## Do this now\"; the imperative must come first.");
var opening = Regex.Replace(body[..doThisNow], @"^!\[[^\r\n]*\]\([^\r\n]*\)\r?\n", string.Empty, RegexOptions.Multiline);
AssertTrue(opening.Length <= 100, $"SKILL.md places '## Do this now' too late (body offset {doThisNow}); it must lead the document body.");

for (var code = 0; code <= 16; code++)
{
    AssertTrue(Regex.IsMatch(skill, $@"^\|\s*`{code}`\s*\|", RegexOptions.Multiline),
        $"SKILL.md exit-code decision table is missing exit code {code}.");
}

var forms = File.ReadAllText(Path.Combine(skillRoot, "FORMS.md"));
foreach (var needle in new[] { "Autonomy gate", "not an intake checklist" })
{
    AssertTrue(forms.Contains(needle, StringComparison.Ordinal), $"FORMS.md is missing required autonomy contract: {needle}");
}

var projectField = Regex.Match(forms, @"^### project\s*(?<body>.*?)(?=^### |\z)", RegexOptions.Multiline | RegexOptions.Singleline);
AssertTrue(projectField.Success
    && projectField.Groups["body"].Value.Contains("- **choices:**", StringComparison.Ordinal)
    && projectField.Groups["body"].Value.Contains("exact target returned by `remote-test.cs plan`", StringComparison.Ordinal),
    "FORMS.md must expose the computed project target as a selectable choice.");

// === 2. CLI & self-test harness (from test-remote-testing.ps1) ===
var workspace = Path.Combine(Path.GetTempPath(), "dotnet-remote-testing-harness-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workspace);

try
{
    var indexPath = Path.Combine(workspace, "releases-index.json");
    File.WriteAllText(indexPath, """
    {
      "releases-index": [
        { "channel-version": "11.0", "latest-sdk": "11.0.100-preview.6.26359.118", "support-phase": "preview", "release-type": "sts" },
        { "channel-version": "10.0", "latest-sdk": "10.0.302", "support-phase": "active", "release-type": "lts", "eol-date": "2028-11-14" },
        { "channel-version": "9.0", "latest-sdk": "9.0.316", "support-phase": "maintenance", "release-type": "sts", "eol-date": "2026-11-10" },
        { "channel-version": "7.0", "latest-sdk": "7.0.410", "support-phase": "eol", "release-type": "sts" }
      ]
    }
    """, utf8NoBom);

    // 1. Built-in self-test
    var selfTest = await InvokeRunnerAsync("--self-test");
    Check(selfTest.Code == 0 && Regex.IsMatch(selfTest.Output, @"Self-test: (\d+) passed, 0 failed"),
        "runner --self-test passes", $"exit={selfTest.Code}");

    // 2 & 3. Zero-configuration list from injected release metadata (offline)
    var emptyRoot = Path.Combine(workspace, "empty");
    Directory.CreateDirectory(emptyRoot);
    var list = await InvokeRunnerAsync("list", "--repo-root", emptyRoot, "--offline", "--releases-index-file", indexPath, "--json");
    Check(list.Code == 0, "absent testenvironments.json is not an error", $"exit={list.Code}");
    Check(list.Error.Contains("[START]", StringComparison.Ordinal) && list.Error.Contains("[COMPLETE]", StringComparison.Ordinal),
        "list emits START and COMPLETE on stderr while keeping stdout pure JSON", list.Error);
    using (var listDoc = ParseJson(list.Output))
    {
        var envs = listDoc.RootElement.GetProperty("environments").EnumerateArray().ToList();
        var names = envs.Select(e => e.GetProperty("name").GetString()!).ToList();
        Check(names.Contains("dotnet-10-lts"), "derives LTS environment name", string.Join(",", names));
        Check(names.Contains("dotnet-9-sts"), "derives STS environment name");
        Check(names.Contains("dotnet-11-preview"), "derives preview environment name");
        Check(!names.Contains("dotnet-7-sts"), "excludes EOL channel");
        var previewImg = envs.First(e => e.GetProperty("name").GetString() == "dotnet-11-preview").GetProperty("image").GetString();
        Check(previewImg == "mcr.microsoft.com/dotnet/sdk:11.0.100-preview.6", "preview image tag strips build metadata", previewImg ?? "");
        var ltsImg = envs.First(e => e.GetProperty("name").GetString() == "dotnet-10-lts").GetProperty("image").GetString();
        Check(ltsImg == "mcr.microsoft.com/dotnet/sdk:10.0.302", "stable image uses exact SDK tag", ltsImg ?? "");
    }

    // 4. testenvironments.json is authoritative and reports unsupported types
    var cfgRoot = Path.Combine(workspace, "configured");
    Directory.CreateDirectory(cfgRoot);
    File.WriteAllText(Path.Combine(cfgRoot, "testenvironments.json"), """
    {
      "version": "1",
      "environments": [
        { "name": "ci-docker", "type": "docker", "dockerImage": "mcr.microsoft.com/dotnet/sdk:10.0" },
        { "name": "wsl-env", "type": "wsl", "wslDistribution": "Ubuntu" }
      ]
    }
    """, utf8NoBom);
    var cfgList = await InvokeRunnerAsync("list", "--repo-root", cfgRoot, "--json");
    using (var cfgDoc = ParseJson(cfgList.Output))
    {
        var cfgNames = cfgDoc.RootElement.GetProperty("environments").EnumerateArray().Select(e => e.GetProperty("name").GetString()!).ToList();
        Check(cfgNames.Count == 1 && cfgNames[0] == "ci-docker", "lists only configured docker environments", string.Join(",", cfgNames));
        Check(!cfgNames.Contains("dotnet-10-lts"), "does not supplement config with generated envs");
        var unsupportedNames = cfgDoc.RootElement.GetProperty("unsupported").EnumerateArray().Select(e => e.GetProperty("name").GetString()!).ToList();
        Check(unsupportedNames.Contains("wsl-env"), "reports WSL as unsupported");
    }

    // 5. Naming an unsupported environment is reported, not converted
    var named = await InvokeRunnerAsync("plan", "--repo-root", cfgRoot, "-e", "wsl-env", "--offline", "--json");
    using (var namedDoc = ParseJson(named.Output))
    {
        var kind = namedDoc.RootElement.GetProperty("failureKind").GetString();
        Check(named.Code == 4 && kind == "UnsupportedEnvironment", "unsupported named env -> UnsupportedEnvironment", $"kind={kind} exit={named.Code}");
    }

    // 6. plan derives the image offline without pulling
    var projDir = Path.Combine(emptyRoot, "test", "Foo");
    Directory.CreateDirectory(projDir);
    File.WriteAllText(Path.Combine(projDir, "Foo.csproj"), "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", utf8NoBom);
    var plan = await InvokeRunnerAsync("plan", "--repo-root", emptyRoot, "-e", "dotnet-10-lts", "--offline", "--releases-index-file", indexPath, "--json");
    using (var planDoc = ParseJson(plan.Output))
    {
        var reference = planDoc.RootElement.GetProperty("image").GetProperty("reference").GetString();
        var runArgs = planDoc.RootElement.GetProperty("dockerRunArgs").EnumerateArray().Select(a => a.GetString()!).ToList();
        Check(reference == "mcr.microsoft.com/dotnet/sdk:10.0.302", "plan resolves the SDK image reference", reference ?? "");
        Check(runArgs.Contains("--rm") && !runArgs.Contains("--privileged"), "plan run args are --rm and not privileged");
        Check(!runArgs.Contains("/var/run/docker.sock") && !plan.Output.Contains("docker.sock", StringComparison.OrdinalIgnoreCase), "plan never mounts the docker socket");
    }

    // 7. Conflicting docker source is a configuration failure
    var badRoot = Path.Combine(workspace, "bad");
    Directory.CreateDirectory(badRoot);
    File.WriteAllText(Path.Combine(badRoot, "testenvironments.json"),
        """{ "version": "1", "environments": [ { "name": "x", "type": "docker", "dockerImage": "a", "dockerFile": "b" } ] }""", utf8NoBom);
    var bad = await InvokeRunnerAsync("list", "--repo-root", badRoot, "--json");
    using (var badDoc = ParseJson(bad.Output))
    {
        var codes = badDoc.RootElement.GetProperty("configDiagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()!).ToList();
        Check(codes.Contains("CONFLICTING_DOCKER_SOURCE"), "reports CONFLICTING_DOCKER_SOURCE", string.Join(",", codes));
    }

    // 8. Unattended selection: the repository answers the environment question
    var auto = await InvokeRunnerAsync("plan", "--repo-root", emptyRoot, "--offline", "--releases-index-file", indexPath, "--json");
    using (var autoDoc = ParseJson(auto.Output))
    {
        var envName = autoDoc.RootElement.GetProperty("environment").GetProperty("name").GetString();
        var reason = autoDoc.RootElement.GetProperty("environment").GetProperty("selectionReason").GetString() ?? "";
        Check(auto.Code == 0 && envName == "dotnet-10-lts", "target framework selects the channel with no --environment", $"exit={auto.Code} env={envName}");
        Check(!string.IsNullOrWhiteSpace(reason) && reason.Contains("net10.0", StringComparison.Ordinal), "automatic selection is explained in the output", reason);
    }

    // 9. Genuine ambiguity still stops with SelectionRequired and candidates
    var twoRoot = Path.Combine(workspace, "two-docker");
    Directory.CreateDirectory(twoRoot);
    File.WriteAllText(Path.Combine(twoRoot, "testenvironments.json"), """
    {
      "version": "1",
      "environments": [
        { "name": "noble", "type": "docker", "dockerImage": "mcr.microsoft.com/dotnet/sdk:10.0-noble" },
        { "name": "alpine", "type": "docker", "dockerImage": "mcr.microsoft.com/dotnet/sdk:10.0-alpine" }
      ]
    }
    """, utf8NoBom);
    var twoPlan = await InvokeRunnerAsync("plan", "--repo-root", twoRoot, "--offline", "--json");
    using (var twoDoc = ParseJson(twoPlan.Output))
    {
        var kind = twoDoc.RootElement.GetProperty("failureKind").GetString();
        var candidates = twoDoc.RootElement.GetProperty("candidates").EnumerateArray().Select(c => c.GetString()!).ToList();
        Check(twoPlan.Code == 16 && kind == "SelectionRequired", "two configured docker envs exit SelectionRequired (16)", $"exit={twoPlan.Code} kind={kind}");
        Check(candidates.Contains("noble") && candidates.Contains("alpine"), "SelectionRequired returns the candidate names to ask about", string.Join(",", candidates));
    }

    // 10. No .NET target framework means ask, never guess
    var nsRoot = Path.Combine(workspace, "netstandard-only");
    var nsProj = Path.Combine(nsRoot, "src", "Lib");
    Directory.CreateDirectory(nsProj);
    File.WriteAllText(Path.Combine(nsProj, "Lib.csproj"), "<Project><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>", utf8NoBom);
    var ns = await InvokeRunnerAsync("plan", "--repo-root", nsRoot, "--offline", "--releases-index-file", indexPath, "--json");
    using (var nsDoc = ParseJson(ns.Output))
    {
        var kind = nsDoc.RootElement.GetProperty("failureKind").GetString();
        Check(ns.Code == 16 && kind == "SelectionRequired", "netstandard-only repository does not get a guessed channel", $"exit={ns.Code} kind={kind}");
    }

    // 11. Multi-targeted repositories resolve to a multi-SDK runner
    var tagsPath = Path.Combine(workspace, "multi-sdk-tags.json");
    File.WriteAllText(tagsPath, """
    {
      "count": 4,
      "results": [
        { "name": "10" },
        { "name": "9-10" },
        { "name": "8-9-10-11" },
        { "name": "8.0-9.0-10.0-11.0" }
      ]
    }
    """, utf8NoBom);
    var multiRoot = Path.Combine(workspace, "multi-targeted");
    var multiProj = Path.Combine(multiRoot, "test", "Multi");
    Directory.CreateDirectory(multiProj);
    File.WriteAllText(Path.Combine(multiProj, "Multi.csproj"), "<Project><PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks></PropertyGroup></Project>", utf8NoBom);
    var multi = await InvokeRunnerAsync("plan", "--repo-root", multiRoot, "--offline", "--releases-index-file", indexPath, "--multi-sdk-tags-file", tagsPath, "--json");
    using (var multiDoc = ParseJson(multi.Output))
    {
        var envName = multiDoc.RootElement.GetProperty("environment").GetProperty("name").GetString();
        var imgRef = multiDoc.RootElement.GetProperty("image").GetProperty("reference").GetString();
        var compat = multiDoc.RootElement.GetProperty("compatibility").GetProperty("compatible").GetBoolean();
        Check(multi.Code == 0 && envName == "ubuntu-testrunner-9-10", "multi-targeted repo selects the tightest covering runner", $"exit={multi.Code} env={envName}");
        Check(imgRef == "codebeltnet/ubuntu-testrunner:9-10", "runner image reference comes from the publisher feed", imgRef ?? "");
        Check(compat, "every target framework is compatible with the runner");
    }

    // 12. --framework narrows the environment choice too
    var narrowed = await InvokeRunnerAsync("plan", "--repo-root", multiRoot, "-f", "net10.0", "--offline", "--releases-index-file", indexPath, "--multi-sdk-tags-file", tagsPath, "--json");
    using (var narrowedDoc = ParseJson(narrowed.Output))
    {
        var envName = narrowedDoc.RootElement.GetProperty("environment").GetProperty("name").GetString();
        Check(narrowed.Code == 0 && envName == "dotnet-10-lts", "restricting to one TFM resolves the matching single-SDK channel", $"exit={narrowed.Code} env={envName}");
    }

    // 13. Single-SDK image is reported incompatible with multi-targeted repo
    var forced = await InvokeRunnerAsync("plan", "--repo-root", multiRoot, "-e", "dotnet-10-lts", "--offline", "--releases-index-file", indexPath, "--json");
    using (var forcedDoc = ParseJson(forced.Output))
    {
        var compat = forcedDoc.RootElement.GetProperty("compatibility").GetProperty("compatible").GetBoolean();
        var reason = forcedDoc.RootElement.GetProperty("compatibility").GetProperty("reason").GetString() ?? "";
        Check(forced.Code == 7 && !compat, "naming a single-SDK env for a multi-targeted repo exits SdkIncompatibility (7)", $"exit={forced.Code} compatible={compat}");
        Check(reason.Contains("ubuntu-testrunner", StringComparison.Ordinal), "the incompatibility points at the multi-SDK remedy", reason);
    }

    // 14. Observability: --progress-file, --quiet, --no-heartbeat, and overlap guards
    var progressFile = Path.Combine(workspace, "remote-test-progress.json");
    var quietPlan = await InvokeRunnerAsync("plan", "--repo-root", emptyRoot, "--offline", "--releases-index-file", indexPath, "--json", "--quiet", "--no-heartbeat", "--progress-file", progressFile);
    Check(quietPlan.Code == 0, "quiet plan with --progress-file succeeds", $"exit={quietPlan.Code}");
    Check(!quietPlan.Error.Contains("[START]", StringComparison.Ordinal) && quietPlan.Error.Contains("[COMPLETE]", StringComparison.Ordinal),
        "--quiet suppresses START while keeping terminal COMPLETE on stderr", quietPlan.Error);
    Check(File.Exists(progressFile), "progress file is written");
    using (var progDoc = JsonDocument.Parse(File.ReadAllText(progressFile)))
    {
        Check(progDoc.RootElement.GetProperty("schema").GetString() == "codebeltnet/agentic/progress/1"
            && progDoc.RootElement.GetProperty("state").GetString() == "succeeded",
            "progress file records schema and terminal succeeded state");
    }

    // Overlap guard: refuse overwriting --releases-index-file or a foreign file
    var beforeIndex = File.ReadAllText(indexPath);
    var overlap = await InvokeRunnerAsync("list", "--repo-root", emptyRoot, "--offline", "--releases-index-file", indexPath, "--progress-file", indexPath);
    Check(overlap.Code == 2 && File.ReadAllText(indexPath) == beforeIndex,
        "--progress-file refuses overlapping --releases-index-file without mutating it", $"exit={overlap.Code}");

    var foreign = Path.Combine(workspace, "foreign.json");
    File.WriteAllText(foreign, """{"hello":"world"}""", utf8NoBom);
    var foreignRun = await InvokeRunnerAsync("list", "--repo-root", emptyRoot, "--offline", "--releases-index-file", indexPath, "--progress-file", foreign);
    Check(foreignRun.Code == 2 && File.ReadAllText(foreign) == """{"hello":"world"}""",
        "--progress-file refuses overwriting a foreign file", $"exit={foreignRun.Code}");

    var cacheDir = Path.Combine(workspace, "cache");
    var cacheOverlap = await InvokeRunnerAsync("list", "--repo-root", emptyRoot, "--offline", "--releases-index-file", indexPath, "--cache-root", cacheDir, "--progress-file", Path.Combine(cacheDir, "p.json"));
    Check(cacheOverlap.Code == 2, "--progress-file refuses path inside --cache-root", $"exit={cacheOverlap.Code}");
}
finally
{
    if (Directory.Exists(workspace))
    {
        Directory.Delete(workspace, recursive: true);
    }
}

Console.WriteLine($"Harness: {pass} passed, {fail} failed.");
if (fail > 0) return 1;
Console.WriteLine("dotnet-remote-testing skill validation: PASS");
return 0;
