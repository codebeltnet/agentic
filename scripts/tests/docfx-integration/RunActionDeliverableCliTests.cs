using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

// Black-box tests of which run-action files may stay in a consuming repository. Everything runs offline: generation
// needs no network without --verify, and the failing verification uses an engine path that does not exist.
internal static class RunActionDeliverableCliTests
{
    private const string Interim = "INTERIM_ARTIFACT_IN_WORKTREE";
    private const string Settings = ".docfx/run-actions.settings.json";
    private const string Manifest = ".docfx/run-actions.manifest.json";
    private const string FirstPage = ".docfx/api/types/Acme.P00.Box00.md";
    private const string WrapperPath = ".docfx/run-actions/0123456789abcdef01234567/native.ps1";

    private sealed record CliResult(int ExitCode, string StdOut, string StdErr);

    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-run-action-deliverables");
        try
        {
            FirstRunFailureAndResume(h, Path.Combine(root, "first-run"), Path.Combine(root, "clone"));
            UidScopeKeepsOtherEntries(h, Path.Combine(root, "uid"));
            UidExampleScopeIgnoresSiblingStaleAssociation(h, Path.Combine(root, "uid-sibling"));
            ExistingTemplateIsReused(h, Path.Combine(root, "template"));
            TemplateOutsideDocfxFolderIsReused(h, Path.Combine(root, "repo-template"));
            RootWorkspace(h, Path.Combine(root, "root-workspace"));
            ManagedBlockIsRefreshed(h, Path.Combine(root, "agents"), BuildAgents(h, Path.Combine(root, "agents-build")));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    private static void FirstRunFailureAndResume(DocfxTestHost h, string repo, string clone)
    {
        CreateRepository(repo);

        // 1. Valid recipes may exist before the first manifest.
        WriteSettings(repo, "Box00", "Box01");
        var first = Validate(h, repo);
        h.Equal("", Paths(first, Interim), "recipes are documentation source before any manifest exists");
        h.Equal(Manifest, Paths(first, "RUN_ACTION_MANIFEST_MISSING", "warnings"), "missing generation is reported on its own");
        h.Equal(Manifest, Paths(Validate(h, repo, Csrun), "RUN_ACTION_MANIFEST_MISSING"), "repair-csrun cannot finish without generation");

        // 2. A failed first generation leaves the recipes and nothing that looks like success.
        var failed = Generate(repo, "--verify", "Native", "--engine-path", Path.Combine(repo, "..", "no-engine.ps1"));
        h.Equal(1, failed.ExitCode, "a missing engine fails verification");
        h.False(File.Exists(Full(repo, Manifest)), "a failed first generation publishes no manifest");
        var afterFailure = Validate(h, repo, Csrun);
        h.Equal("", Paths(afterFailure, Interim), "recipes stay legitimate after a failed generation");
        h.Equal(Manifest, Paths(afterFailure, "RUN_ACTION_MANIFEST_MISSING"), "a failed generation stays visible");
        h.False(CanClaimCompletion(afterFailure), "a failed generation cannot be reported as complete");

        // 3. Resuming succeeds, and every generated source file is accepted.
        File.WriteAllText(Full(repo, ".gitignore"), "# Build-time run scripts\n/.docfx/run-actions/\n");
        var resumed = Generate(repo);
        h.Equal(0, resumed.ExitCode, "generation resumes: " + resumed.StdErr + resumed.StdOut);
        var untracked = Git(repo, "ls-files", "--others", "--exclude-standard").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        h.Equal(".docfx/BuildRunActions.ps1|.docfx/run-actions.manifest.json|.docfx/run-actions.settings.json|.docfx/templates/modern/public/main.js|.docfx/templates/modern/public/run-actions.js|.gitignore",
            string.Join("|", untracked.Order(StringComparer.Ordinal)), "the complete new documentation source");
        var complete = Validate(h, repo, Csrun);
        h.Equal("", Paths(complete, Interim), "generated source is accepted");
        h.Equal("", RunActionCodes(complete), "a complete delivery reports no run-action problem");

        // 4. An enriched repository updates its recipes.
        Commit(repo);
        WriteSettingsVersion(repo, "1.0.1", "Box00", "Box01");
        h.Equal(0, Generate(repo).ExitCode, "updated recipes regenerate");
        h.Contains("Acme.P00@1.0.1", File.ReadAllText(Full(repo, Manifest)), "the manifest follows the recipe");
        h.Equal("", RunActionCodes(Validate(h, repo, Csrun)), "the update is consistent");
        Commit(repo);

        // A clean checkout can create the run scripts from source alone.
        Git(Path.GetDirectoryName(repo)!, "clone", "--quiet", repo, clone);
        var materialized = Start("pwsh", clone, "-NoProfile", "-NonInteractive", "-File", Full(clone, ".docfx/BuildRunActions.ps1"));
        h.Equal(0, materialized.ExitCode, "a clean checkout materializes: " + materialized.StdErr);
        h.Equal(4, Directory.GetFiles(Full(clone, ".docfx/run-actions"), "*.ps1", SearchOption.AllDirectories).Length, "both transports of both examples exist");
        h.Equal("", Git(clone, "status", "--porcelain"), "ignored scripts leave the checkout clean");
        h.Equal("", Paths(Validate(h, clone), Interim), "ignored scripts are not reported");

        ScratchStaysRejected(h, repo);
        BrokenContentStaysVisible(h, repo);
        CommittedWrappers(h, repo);
    }

    // 6 and 7. Classification must not become a blanket exemption.
    private static void ScratchStaysRejected(DocfxTestHost h, string repo)
    {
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
            Write(repo, path, path.EndsWith(".gitignore", StringComparison.Ordinal) ? "run-actions/\n*.log\n" : "{}");
        }

        // The configured build output is outside the DocFX folder here.
        EditConfig(repo, config => config["build"]!["dest"] = "../_site");
        Write(repo, WrapperPath, "'native'");
        Write(repo, ".docfx/run-actions/index.json", "{}");
        Git(repo, "add", "--force", WrapperPath, ".docfx/run-actions/index.json");
        var expected = scratch.Append(WrapperPath).Append(".docfx/run-actions/index.json").Order(StringComparer.Ordinal);
        var report = Validate(h, repo);
        h.Equal(string.Join("|", expected), Paths(report, Interim), "every unexpected file is still rejected");
        h.Contains("DocFX build time", Errors(report).First(e => Text(e, "path") == WrapperPath)["message"]!.GetValue<string>(), "a wrapper explains its origin");

        // 8. A UID scope does not hide scratch files.
        h.Equal(string.Join("|", expected), Paths(Validate(h, repo, "--uid", "Acme.P00.Box00"), Interim), "a UID scope keeps the hygiene check");

        Git(repo, "reset", "--hard", "--quiet");
        Git(repo, "clean", "-fdq");
        Write(repo, ".docfx/.gitignore", "run-actions/\n");
        h.Equal("", Paths(Validate(h, repo), Interim), "an ignore file that covers only run scripts is accepted");
        Git(repo, "clean", "-fdq");
    }

    // 10. A legitimate file with wrong content is not scratch, and it blocks completion under its own code.
    private static void BrokenContentStaysVisible(DocfxTestHost h, string repo)
    {
        var settings = File.ReadAllText(Full(repo, Settings));
        foreach (var (content, problem) in new[]
                 {
                     ("{ not json", "cannot be read"),
                     ("[]", "'examples' array"),
                     ("{\"examples\":[{\"uid\":\"Acme.P00.Box00\",\"sourceSha256\":\"abc\",\"manifest\":{}}]}", "sourceSha256"),
                     (settings.Replace("\"manifest\"", "\"harness\"", StringComparison.Ordinal), "'harness' is no longer supported"),
                     (settings.Replace("\"manifest\"", "\"unknown\"", StringComparison.Ordinal), "a recipe needs"),
                     (settings.Replace("\"manifest\"", "\"intrinsicLimitation\":\"none\",\"manifest\"", StringComparison.Ordinal), "cannot be combined")
                 })
        {
            File.WriteAllText(Full(repo, Settings), content);
            foreach (var arguments in (string[][])[[], Csrun])
            {
                var report = Validate(h, repo, arguments);
                h.Equal("", Paths(report, Interim), "invalid recipes are not scratch");
                h.Contains(problem, Errors(report).First(e => Text(e, "code") == "RUN_ACTION_SETTINGS_INVALID")["message"]!.GetValue<string>(), "the recipe problem is named");
                h.False(CanClaimCompletion(report), "invalid recipes block completion");
            }
        }

        File.WriteAllText(Full(repo, Settings), settings);
        var manifest = File.ReadAllText(Full(repo, Manifest));
        File.WriteAllText(Full(repo, Manifest), "{");
        h.Equal(Manifest, Paths(Validate(h, repo), "RUN_ACTION_MANIFEST_INVALID"), "an unreadable manifest is an error");

        var partial = JsonNode.Parse(manifest)!;
        var removed = partial["examples"]!.AsArray().Single(e => Text(e!, "uid") == "Acme.P00.Box00")!;
        partial["examples"]!.AsArray().Remove(removed);
        File.WriteAllText(Full(repo, Manifest), partial.ToJsonString());
        var missingEntry = Validate(h, repo, Csrun);
        h.Equal(FirstPage, Paths(missingEntry, "RUN_ACTION_ENTRY_MISSING"), "a runnable example without an entry is an error");
        h.Equal(FirstPage, Paths(missingEntry, "RUN_ACTION_ASSOCIATION_STALE"), "links without an entry are an error");
        File.WriteAllText(Full(repo, Manifest), manifest.Replace("box.Read(3)", "box.Read(4)", StringComparison.Ordinal));
        h.True(Paths(Validate(h, repo, Csrun), "RUN_ACTION_ENTRY_STALE").Contains(FirstPage, StringComparison.Ordinal), "an entry from other C# is an error");

        var older = JsonNode.Parse(manifest)!;
        foreach (var entry in older["examples"]!.AsArray())
        {
            entry!.AsObject().Remove("exampleId");
        }

        File.WriteAllText(Full(repo, Manifest), older.ToJsonString());
        h.Equal("", RunActionCodes(Validate(h, repo, Csrun)), "an older manifest without example ids is recognized by its code");
        File.WriteAllText(Full(repo, Manifest), manifest);

        foreach (var path in (string[])[".docfx/BuildRunActions.ps1", ".docfx/templates/modern/public/run-actions.js"])
        {
            File.Delete(Full(repo, path));
            h.Equal(path, Paths(Validate(h, repo, Csrun), "RUN_ACTION_SOURCE_MISSING"), "repair-csrun needs the complete source");
            h.Equal(path, Paths(Validate(h, repo), "RUN_ACTION_SOURCE_MISSING", "warnings"), "other operations only warn");
            Git(repo, "checkout", "--quiet", "--", path);
        }

        Write(repo, ".docfx/templates/modern/public/main.js", "export default {};\n");
        h.Equal(".docfx/templates/modern/public/main.js", Paths(Validate(h, repo, Csrun), "RUN_ACTION_SOURCE_MISSING"), "the toolbar must be imported");
        Git(repo, "checkout", "--quiet", "--", ".docfx/templates/modern/public/main.js");
        EditConfig(repo, config => config["build"]!.AsObject().Remove("resource"));
        h.Equal(".docfx/docfx.json", Paths(Validate(h, repo, Csrun), "RUN_ACTION_SOURCE_MISSING"), "the scripts must be published");
        Git(repo, "checkout", "--quiet", "--", ".");
        h.Equal("", RunActionCodes(Validate(h, repo, Csrun)), "the restored source is complete again");
    }

    private static void CommittedWrappers(DocfxTestHost h, string repo)
    {
        Write(repo, WrapperPath, "'native'");
        Git(repo, "add", "--force", WrapperPath);
        Commit(repo);
        var enriched = Validate(h, repo);
        h.Equal(".docfx/run-actions", Paths(enriched, "RUN_ACTION_WRAPPER_COMMITTED"), "a committed wrapper is an error beside a manifest");
        Git(repo, "rm", "--quiet", "--cached", "-r", ".docfx/run-actions");
        h.Equal("", Paths(Validate(h, repo), "RUN_ACTION_WRAPPER_COMMITTED"), "the suggested command resolves it");

        // The older layout without a manifest keeps working until it is regenerated.
        Git(repo, "reset", "--hard", "--quiet");
        File.Delete(Full(repo, Manifest));
        var legacy = Validate(h, repo);
        h.Equal("", Paths(legacy, "RUN_ACTION_WRAPPER_COMMITTED"), "the older layout is not an error");
        h.Equal(".docfx/run-actions", Paths(legacy, "RUN_ACTION_WRAPPER_COMMITTED", "warnings"), "the older layout is still reported");
        h.Equal("", Paths(legacy, Interim), "tracked files are not new files");
    }

    private static void UidScopeKeepsOtherEntries(DocfxTestHost h, string repo)
    {
        CreateRepository(repo);
        WriteSettings(repo, "Box00", "Box01");
        h.Equal(0, Generate(repo).ExitCode, "the repository is enriched");
        Commit(repo);
        var before = Entry(repo, "Box01");
        WriteSettingsVersion(repo, "2.0.0", "Box00", "Box01");
        h.Equal(0, Generate(repo, "--uid=Acme.P00.Box00").ExitCode, "one UID is regenerated");
        h.Contains("Acme.P00@2.0.0", Entry(repo, "Box00"), "the selected entry changes");
        h.Equal(before, Entry(repo, "Box01"), "the other entry is preserved");
        var report = Validate(h, repo, [.. Csrun, "--uid", "Acme.P00.Box00"]);
        h.Equal("", Paths(report, Interim), "scoped generation adds no scratch files");
        h.Equal("", RunActionCodes(report), "the scoped delivery is complete");
    }

    private static void UidExampleScopeIgnoresSiblingStaleAssociation(DocfxTestHost h, string repo)
    {
        CreateRepository(repo);
        Write(repo, FirstPage, """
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
        var pageText = File.ReadAllText(Full(repo, FirstPage)).Replace("\r\n", "\n", StringComparison.Ordinal);
        var firstStart = pageText.IndexOf("```csharp\n", StringComparison.Ordinal) + "```csharp\n".Length;
        var firstCode = pageText[firstStart..pageText.IndexOf("\n```", firstStart, StringComparison.Ordinal)];
        var secondStart = pageText.IndexOf("```csharp\n", firstStart, StringComparison.Ordinal) + "```csharp\n".Length;
        var secondCode = pageText[secondStart..pageText.IndexOf("\n```", secondStart, StringComparison.Ordinal)];
        var box01Page = File.ReadAllText(Full(repo, ".docfx/api/types/Acme.P00.Box01.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var box01Start = box01Page.IndexOf("```csharp\n", StringComparison.Ordinal) + "```csharp\n".Length;
        var box01Code = box01Page[box01Start..box01Page.IndexOf("\n```", box01Start, StringComparison.Ordinal)];
        File.WriteAllText(Full(repo, Settings), new JsonObject
        {
            ["examples"] = new JsonArray(
                Recipe("Acme.P00.Box00", 1, firstCode, "1.0.0"),
                Recipe("Acme.P00.Box00", 2, secondCode, "1.0.0"),
                Recipe("Acme.P00.Box01", 1, box01Code, "1.0.0"))
        }.ToJsonString());
        Commit(repo);
        var enriched = Generate(repo);
        h.Equal(0, enriched.ExitCode, "both examples on the page are enriched: " + enriched.StdErr + enriched.StdOut);
        Commit(repo);

        // Corrupt only the second example's association link on the shared page.
        var enrichedPage = File.ReadAllText(Full(repo, FirstPage));
        var secondAttr = enrichedPage.LastIndexOf("data-example-id=\"", StringComparison.Ordinal);
        var secondValueStart = secondAttr + "data-example-id=\"".Length;
        var secondValueEnd = enrichedPage.IndexOf('"', secondValueStart);
        var staleId = "deadbeefdeadbeefdeadbeef";
        var mutated = enrichedPage[..secondValueStart] + staleId + enrichedPage[secondValueEnd..];
        File.WriteAllText(Full(repo, FirstPage), mutated);

        // Scoped generation for #1 preserves #2, so #1 validation must not fail on #2's stale link.
        var scopedGen = Generate(repo, "--uid=Acme.P00.Box00#1");
        h.Equal(0, scopedGen.ExitCode, "scoped generation for #1 succeeds: " + scopedGen.StdErr + scopedGen.StdOut);
        var scopedFirst = Validate(h, repo, [.. Csrun, "--uid", "Acme.P00.Box00#1"]);
        h.Equal("", Paths(scopedFirst, "RUN_ACTION_ASSOCIATION_STALE"), "scoped #1 validation ignores sibling #2 stale link");
        h.Equal("", RunActionCodes(scopedFirst), "scoped #1 delivery has no run-action errors");

        // Selecting #2 or the whole type must still report #2's stale link.
        h.Equal(FirstPage, Paths(Validate(h, repo, [.. Csrun, "--uid", "Acme.P00.Box00#2"]), "RUN_ACTION_ASSOCIATION_STALE"),
            "scoped #2 validation reports its own stale link");
        h.Equal(FirstPage, Paths(Validate(h, repo, [.. Csrun, "--uid", "Acme.P00.Box00"]), "RUN_ACTION_ASSOCIATION_STALE"),
            "whole-type validation reports #2 stale link");
    }

    // 5. The toolbar goes into the consumer's own template when it already has a main.js.
    private static void ExistingTemplateIsReused(DocfxTestHost h, string repo)
    {
        CreateRepository(repo, "templates/brand");
        Write(repo, ".docfx/templates/brand/public/main.js", "export default { start() {} };\n");
        Commit(repo);
        WriteSettings(repo, "Box00", "Box01");
        h.Equal(0, Generate(repo).ExitCode, "generation reuses the consumer template");
        h.True(File.Exists(Full(repo, ".docfx/templates/brand/public/run-actions.js")), "the toolbar joins the existing template");
        var report = Validate(h, repo, Csrun);
        h.Equal("", Paths(report, Interim), "configured template assets are accepted");
        h.Equal("", RunActionCodes(report), "the configured template is complete");
        Write(repo, ".docfx/templates/modern/public/main.js", "import './run-actions.js';\n");
        h.Equal(".docfx/templates/modern/public/main.js", Paths(Validate(h, repo), Interim), "an overlay nobody configured is scratch");
    }

    private static void TemplateOutsideDocfxFolderIsReused(DocfxTestHost h, string repo)
    {
        CreateRepository(repo, "../templates/brand");
        Write(repo, "templates/brand/public/main.js", "export default { start() {} };\n");
        Commit(repo);
        WriteSettings(repo, "Box00", "Box01");
        h.Equal(0, Generate(repo).ExitCode, "generation reuses a template outside .docfx within the repo");
        h.True(File.Exists(Full(repo, "templates/brand/public/run-actions.js")), "the toolbar joins the repo-level template");
        var report = Validate(h, repo, Csrun);
        h.Equal("", Paths(report, Interim), "repo-level template assets are accepted");
        h.Equal("", RunActionCodes(report), "the repo-level template satisfies repair-csrun");

        File.Delete(Full(repo, "templates/brand/public/run-actions.js"));
        h.Equal("templates/brand/public/run-actions.js", Paths(Validate(h, repo, Csrun), "RUN_ACTION_SOURCE_MISSING"),
            "missing toolbar in the repo-level template is reported at its real path");
    }

    private static void RootWorkspace(DocfxTestHost h, string repo)
    {
        Write(repo, "src/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        Write(repo, "src/Lib/Thing.cs", "namespace Lib; public sealed class Thing { }");
        Write(repo, "docfx.json", "{\"metadata\":[{\"src\":[{\"files\":[\"src/**/*.csproj\"]}],\"dest\":\"api\"}],\"build\":{\"content\":[{\"files\":[\"api/**/*.yml\"]}],\"dest\":\"_site\"}}");
        InitializeGit(repo);
        Write(repo, "run-actions.settings.json", "{\"examples\":[]}");
        Write(repo, "run-actions/0123456789abcdef01234567/docker.ps1", "'docker'");
        Write(repo, "_site/index.html", "<html></html>");
        Write(repo, "samples/unrelated.ps1", "'consumer file'");
        h.Equal("_site/index.html|run-actions/0123456789abcdef01234567/docker.ps1", Paths(Validate(h, repo), Interim),
            "generated output is found when DocFX lives in the repository root");
    }

    // 9. Re-running agents.cs refreshes the managed block and nothing else.
    private static void ManagedBlockIsRefreshed(DocfxTestHost h, string repo, string agents)
    {
        CliResult RunAgents(params string[] args) => Start("dotnet", repo, [agents, "--repo-root", repo, .. args]);

        Directory.CreateDirectory(repo);
        var path = Path.Combine(repo, "AGENTS.md");
        const string before = "# House rules\r\n\r\nKeep this.\r\n\r\n";
        const string after = "\r\n\r\n## More rules\r\n\r\nrun-actions.settings.json is ours.\r\n";
        File.WriteAllText(path, before + "<!-- dotnet-docfx-digest:start -->\r\nOld managed text.\r\n<!-- dotnet-docfx-digest:end -->" + after);
        var refreshed = RunAgents();
        h.Equal(0, refreshed.ExitCode, "the managed block is refreshed: " + refreshed.StdErr + refreshed.StdOut);
        var text = File.ReadAllText(path);
        h.True(text.StartsWith(before, StringComparison.Ordinal) && text.EndsWith(after, StringComparison.Ordinal), "unmanaged guidance is byte-identical");
        h.False(text.Contains("Old managed text.", StringComparison.Ordinal), "the old managed text is replaced");
        var managed = text[before.Length..^after.Length];
        foreach (var name in (string[])["run-actions.settings.json", "run-actions.manifest.json", "BuildRunActions.ps1", "run-actions/"])
        {
            h.Contains(name, managed, "the managed block names the run-action contract");
        }

        h.Equal(0, RunAgents("--check").ExitCode, "a second run has nothing to change");
    }

    private static readonly string[] Csrun = ["--operation", "repair-csrun"];

    private static string ScriptsDirectory([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../../skills/dotnet-docfx-digest/scripts"));

    private static JsonObject Validate(DocfxTestHost h, string repo, params string[] args)
    {
        var result = Start("dotnet", repo, [h.Assembly.Location, "--repo-root", repo, .. args, "--json", "--quiet"]);
        return (JsonNode.Parse(result.StdOut) ?? throw new InvalidOperationException(result.StdErr)).AsObject();
    }

    private static CliResult Generate(string repo, params string[] args) =>
        Start("pwsh", repo, ["-NoProfile", "-NonInteractive", "-File", Path.Combine(ScriptsDirectory(), "generate-run-actions.ps1"), "-RepoRoot", repo, .. args]);

    // A private copy is built once, so another build of agents.cs on the same machine cannot interfere.
    private static string BuildAgents(DocfxTestHost h, string directory)
    {
        Directory.CreateDirectory(directory);
        File.Copy(Path.Combine(ScriptsDirectory(), "agents.cs"), Path.Combine(directory, "agents.cs"));
        var output = Path.Combine(directory, "out");
        var build = Start("dotnet", directory, "build", Path.Combine(directory, "agents.cs"), "--output", output);
        h.Equal(0, build.ExitCode, "agents.cs builds: " + build.StdErr + build.StdOut);
        return Path.Combine(output, "agents.dll");
    }

    private static CliResult Start(string executable, string workingDirectory, params string[] args)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory
        };
        foreach (var argument in args)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"{executable} did not finish within 3 minutes.");
        }

        return new CliResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    private static string Git(string repo, params string[] args)
    {
        var result = Start("git", repo, ["-c", "core.autocrlf=false", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", .. args]);
        return result.ExitCode == 0 ? result.StdOut.Trim() : throw new InvalidOperationException($"git {string.Join(' ', args)}: {result.StdErr}");
    }

    private static void InitializeGit(string repo)
    {
        Git(repo, "init", "--quiet");
        Commit(repo);
    }

    private static void Commit(string repo)
    {
        Git(repo, "add", "--all");
        Git(repo, "commit", "--quiet", "--message", "fixture");
    }

    private static void CreateRepository(string repo, string? template = null)
    {
        WorkPacketCliTests.CreateRepository(repo, projects: 1, examplesPerProject: 2);
        if (template is not null)
        {
            EditConfig(repo, config => config["build"]!["template"]!.AsArray().Add(template));
        }

        InitializeGit(repo);
    }

    private static void EditConfig(string repo, Action<JsonNode> edit)
    {
        var path = Full(repo, ".docfx/docfx.json");
        var config = JsonNode.Parse(File.ReadAllText(path))!;
        edit(config);
        File.WriteAllText(path, config.ToJsonString());
    }

    private static void WriteSettings(string repo, params string[] types) => WriteSettingsVersion(repo, "1.0.0", types);

    private static void WriteSettingsVersion(string repo, string version, params string[] types)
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

    private static JsonNode Recipe(string uid, int ordinal, string code, string version) => new JsonObject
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

    private static string Entry(string repo, string type) =>
        JsonNode.Parse(File.ReadAllText(Full(repo, Manifest)))!["examples"]!.AsArray().Single(e => Text(e!, "uid") == $"Acme.P00.{type}")!.ToJsonString();

    private static void Write(string repo, string path, string content)
    {
        var full = Full(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static string Full(string repo, string path) => Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));

    private static List<JsonNode> Errors(JsonObject report, string level = "errors") => report[level]!.AsArray().Select(e => e!).ToList();

    private static string Paths(JsonObject report, string code, string level = "errors") =>
        string.Join("|", Errors(report, level).Where(e => Text(e, "code") == code).Select(e => Text(e, "path").Replace('\\', '/')).Distinct().Order(StringComparer.Ordinal));

    private static string RunActionCodes(JsonObject report) =>
        string.Join("|", Errors(report).Concat(Errors(report, "warnings"))
            .Where(e => Text(e, "code").StartsWith("RUN_ACTION_", StringComparison.Ordinal)).Select(e => $"{Text(e, "code")}: {Text(e, "message")}"));

    private static string Text(JsonNode node, string name) => node[name]?.GetValue<string>() ?? string.Empty;

    private static bool CanClaimCompletion(JsonObject report) => report["summary"]!["canClaimCompletion"]!.GetValue<bool>();
}
