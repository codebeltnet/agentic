using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Black-box command-line tests of the work queue. The reviews written here are deterministic doubles for
// queue mechanics; they are not evidence that any example was verified.
internal static class WorkPacketCliTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-work-packet-cli");
        try
        {
            RepairLoopContinuesThroughEveryProject(h, Path.Combine(root, "loop"));
            ProgressFileNeverReplacesReviews(h, Path.Combine(root, "overlap"));
            KilledCommandsResume(h, Path.Combine(root, "killed"));
            EveryConsumerApiIsListedForOneExample(h, Path.Combine(root, "consumers"));
            LargeRepositoryStartsWithBoundedOutput(h, Path.Combine(root, "large"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record CliResult(int ExitCode, string StdOut, string StdErr)
    {
        public JsonObject Json => JsonNode.Parse(StdOut)!.AsObject();
    }

    private static CliResult Invoke(DocfxTestHost h, string repo, params string[] args)
    {
        using var process = Start(h, repo, args);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException("The validator did not finish within 3 minutes.");
        }

        return new CliResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    private static Process Start(DocfxTestHost h, string repo, string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = repo
        };
        foreach (var argument in (string[])[h.Assembly.Location, "--repo-root", repo, .. args])
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Start(start)!;
    }

    private static void ProgressFileNeverReplacesReviews(DocfxTestHost h, string repo)
    {
        CreateRepository(repo, projects: 1, examplesPerProject: 2);
        Directory.CreateDirectory(Path.Combine(repo, "session"));
        var ledger = Path.Combine(repo, "session", "ledger.json");
        string[] queue = ["--operation", "repair", "--behavioral-ledger", "session/ledger.json", "--quiet"];

        void Refused(string path, params string[] args)
        {
            var before = File.Exists(path) ? File.ReadAllText(path) : null;
            var result = Invoke(h, repo, [.. args, "--progress-file", path]);
            h.Equal(2, result.ExitCode, "an overlapping progress file is refused: " + result.StdErr);
            h.Equal(string.Empty, result.StdOut, "a refused command prints nothing on stdout");
            h.Contains("[FAILED]", result.StdErr, "the refusal is reported on stderr");
            h.True(before == (File.Exists(path) ? File.ReadAllText(path) : null), "the file is left unchanged");
        }

        Refused(ledger, [.. queue, "--next-packet"]);
        var first = Invoke(h, repo, [.. queue, "--next-packet"]).Json;
        h.Equal(0, Save(h, repo, queue, [.. Examples(first).Take(1)]).ExitCode, "a review is saved");
        Refused(ledger, [.. queue, "--next-packet"]);
        var reviews = Path.GetFullPath(Path.Combine(repo, "..", "reviews.json"));
        Refused(reviews, [.. queue, "--record-reviews", "../reviews.json"]);

        // The automatic ledger path is resolved after the first snapshot, so only the file itself can reveal the overlap.
        string[] automatic = ["--operation", "repair", "--next-packet", "--quiet"];
        var autoLedger = Invoke(h, repo, automatic).Json["session"]!["ledger"]!.GetValue<string>();
        Refused(Path.GetFullPath(autoLedger, repo), automatic);

        var progress = Path.Combine(repo, "session", "progress.json");
        h.Equal(0, Invoke(h, repo, [.. queue, "--next-packet", "--progress-file", progress]).ExitCode, "a separate progress file is accepted");
        var resumed = Invoke(h, repo, [.. queue, "--next-packet", "--progress-file", progress]);
        h.Equal(0, resumed.ExitCode, "an earlier snapshot is replaced: " + resumed.StdErr);
        h.Equal(1, Number(resumed.Json, "behaviorVerified"), "the saved review survives");
    }

    // Kills real commands at different moments. The saved reviews must survive, and the next command must resume.
    private static void KilledCommandsResume(DocfxTestHost h, string repo)
    {
        CreateRepository(repo, projects: 3, examplesPerProject: 4);
        var ledger = Path.Combine(repo, "..", "killed-session", "ledger.json");
        string[] queue = ["--operation", "repair", "--behavioral-ledger", ledger, "--quiet"];
        var first = Invoke(h, repo, [.. queue, "--next-packet"]).Json;
        var expected = Save(h, repo, queue, [.. Examples(first).Take(2)]).Json;
        foreach (var delay in new[] { 50, 300, 600, 900, 1200 })
        {
            using var process = Start(h, repo, [.. queue, "--next-packet"]);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit(delay);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit();
            Task.WaitAll(stdout, stderr);
        }

        var resumed = Invoke(h, repo, [.. queue, "--next-packet"]);
        h.Equal(0, resumed.ExitCode, "the queue resumes after its commands were killed: " + resumed.StdErr);
        h.Equal(2, Number(resumed.Json, "behaviorVerified"), "saved reviews survive");
        h.Equal(string.Join('|', Examples(expected).Select(e => Text(e, "exampleId"))), string.Join('|', Examples(resumed.Json).Select(e => Text(e, "exampleId"))), "the same packet comes back");
        h.True(Text(resumed.Json, "nextAction").Length > 0 && Text(resumed.Json["commands"]!, "save").Length > 0, "the resumed packet has a next step");
    }

    private static void EveryConsumerApiIsListedForOneExample(DocfxTestHost h, string repo)
    {
        CreateRepository(repo, projects: 1, examplesPerProject: 2);
        var methods = string.Join("\n", Enumerable.Range(0, 40).Select(i =>
            $"    /// <summary>Reads a value.</summary>\n    public static int Read{i:00}(int value) => new Box00().Read(value);"));
        File.WriteAllText(Path.Combine(repo, "src", "Acme.P00", "Readers.cs"),
            "namespace Acme.P00;\n\n/// <summary>Reads values.</summary>\npublic static class Readers\n{\n" + methods + "\n}\n");
        var ledger = Path.Combine(repo, "..", "consumers-session", "ledger.json");
        var packet = Invoke(h, repo, "--operation", "repair", "--behavioral-ledger", ledger, "--next-packet", "--quiet").Json;
        var direct = Text(Examples(packet).Single(e => Text(e, "exampleId") == "Acme.P00.Box00#1")["consumerApis"]!, "direct");
        h.Contains("36 more, listed by commands.consumerApis", direct, "the packet says that more APIs exist");
        h.Contains("--consumer-apis '<exampleId>'", Text(packet["commands"]!, "consumerApis"), "the packet names the command that lists them");

        var before = File.ReadAllText(ledger);
        var all = Invoke(h, repo, "--operation", "repair", "--consumer-apis", "Acme.P00.Box00#1", "--quiet");
        h.Equal(0, all.ExitCode, "consumer APIs can be listed: " + all.StdErr);
        h.Equal(40, all.Json["count"]!.GetValue<int>(), "every consumer API is counted");
        for (var i = 0; i < 40; i++)
        {
            h.Contains($"Read{i:00} (", all.StdOut, "every consumer API is listed");
        }

        h.True(all.StdOut.Length < 8_000, $"the list stays compact ({all.StdOut.Length})");
        h.Equal(before, File.ReadAllText(ledger), "listing consumer APIs changes nothing");
        h.Equal(1, Invoke(h, repo, "--operation", "repair", "--consumer-apis", "Acme.P00.Nope#1", "--quiet").ExitCode, "an unknown example is refused");
    }

    private static void RepairLoopContinuesThroughEveryProject(DocfxTestHost h, string repo)
    {
        CreateRepository(repo, projects: 3, examplesPerProject: 2);
        var ledger = Path.Combine(repo, "..", "loop-session", "ledger.json");
        string[] queue = ["--operation", "repair", "--behavioral-ledger", ledger];

        // Ordinary reports must point at the queue instead of ending in a bare failure.
        var report = Invoke(h, repo, "--operation", "repair", "--json", "--quiet");
        h.Equal(1, report.ExitCode, "a repair without reviews still fails its gate");
        h.Equal("work-remaining", report.Json["nextAction"]!["state"]!.GetValue<string>(), "the report names the remaining work");
        h.False(report.Json["nextAction"]!["stopAllowed"]!.GetValue<bool>(), "the report is not a stopping point");
        h.Contains("--next-packet", report.Json["nextAction"]!["command"]!.GetValue<string>(), "the report names the next command");
        h.False(report.Json["summary"]!["canClaimCompletion"]!.GetValue<bool>(), "the gate is unchanged");
        var console = Invoke(h, repo, "--operation", "repair", "--quiet");
        h.Contains("[next] work-remaining", console.StdOut, "the console report names the next action");

        var progressFile = Path.Combine(repo, "..", "loop-session", "progress.json");
        var first = Invoke(h, repo, [.. queue, "--next-packet", "--progress-file", progressFile]);
        h.Equal(0, first.ExitCode, "issuing work succeeds: " + first.StdErr);
        h.Equal("review", Text(first.Json, "phase"), "the queue starts with reviews");
        h.True(first.Json["commands"]!["finalGate"] is null, "active review packets do not advertise the expensive final gate");
        h.Contains("[START]", first.StdErr, "progress starts on stderr");
        h.Contains("[COMPLETE]", first.StdErr, "progress ends on stderr");
        h.Equal(6, Number(first.Json, "examples"), "the whole repository is in scope");
        h.True(File.Exists(progressFile), "work-packet command writes an atomic JSON progress file");
        var progressDoc = JsonNode.Parse(File.ReadAllText(progressFile))!.AsObject();
        h.Equal("codebeltnet/agentic/progress/1", Text(progressDoc, "schema"), "CLI progress file uses repository progress schema");
        h.Equal("succeeded", Text(progressDoc, "state"), "CLI progress file records terminal succeeded state");
        h.True(progressDoc["pid"]!.GetValue<int>() > 0, "CLI progress file records pid");
        h.True(!string.IsNullOrWhiteSpace(Text(progressDoc, "operationId")), "CLI progress file records operationId");
        h.True(progressDoc["staleAfterUtc"] is null, "CLI terminal progress file clears staleAfterUtc");
        h.Equal(0, progressDoc["outcome"]!["exitCode"]!.GetValue<int>(), "CLI terminal progress file records exitCode");

        var quiet = Invoke(h, repo, [.. queue, "--next-packet", "--quiet"]);
        h.False(quiet.StdErr.Contains("[START]", StringComparison.Ordinal), "--quiet removes the start line");
        h.True(quiet.Json["session"]!["resumed"]!.GetValue<bool>(), "a new process resumes the session");
        h.Equal(Text(Examples(first.Json)[0], "exampleId"), Text(Examples(quiet.Json)[0], "exampleId"), "a new process continues the same packet");

        // Editing a page after the packet was issued must invalidate the review that was written against it.
        var stale = Examples(quiet.Json)[0];
        var page = Path.Combine(repo, Text(stale, "file").Replace('/', Path.DirectorySeparatorChar));
        File.WriteAllText(page, File.ReadAllText(page).Replace("prints the value", "prints the stored value", StringComparison.Ordinal));
        var rejected = Save(h, repo, queue, Examples(quiet.Json));
        h.Equal(1, rejected.ExitCode, "a review of an outdated revision is rejected");
        h.Contains("[FAILED]", rejected.StdErr, "a rejected review is reported on stderr");
        h.Equal(1, rejected.Json["saved"]!.AsArray().Count(s => !s!["saved"]!.GetValue<bool>()), "only the outdated review is rejected");
        h.Equal(Text(stale, "exampleId"), Text(Examples(rejected.Json)[0], "exampleId"), "the outdated example is issued again");

        var current = rejected.Json;
        var projects = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < 10 && Text(current, "phase") == "review"; i++)
        {
            projects.Add(current["packet"]!["project"]!.GetValue<string>());
            var saved = Save(h, repo, queue, Examples(current));
            h.Equal(0, saved.ExitCode, "current reviews are saved: " + saved.StdOut);
            current = saved.Json;
        }

        h.Equal(3, projects.Count, "every project was issued");

        // The fixture pages repeat one template on purpose: saved reviews must not hide the documentation checks.
        h.Equal("repair-diagnostics", Text(current, "phase"), "saved reviews lead to the remaining documentation problems");
        h.True(current["diagnostics"]!["byCode"]!["EXAMPLE_TEMPLATE_REPETITION"] is not null, "the remaining problems are listed");
        h.False(current["stopAllowed"]!.GetValue<bool>(), "documentation problems are not a stopping point");
        h.False(current["canClaimCompletion"]!.GetValue<bool>(), "the queue itself never claims completion");

        // The ledger satisfies the unchanged behavioral gate, and the remaining gates still block completion.
        var gate = Invoke(h, repo, [.. queue, "--json", "--quiet"]);
        h.Equal(0, gate.Json["summary"]!["examplesUnreviewed"]!.GetValue<int>(), "the existing gate accepts the recorded evidence");
        h.False(gate.Json["errors"]!.AsArray().Any(e => Text(e!, "code").StartsWith("BEHAVIORAL_", StringComparison.Ordinal)), "no behavioral diagnostics remain");
        h.False(gate.Json["summary"]!["canClaimCompletion"]!.GetValue<bool>(), "the other gates still prevent completion");
        h.Equal("repair-diagnostics", gate.Json["nextAction"]!["state"]!.GetValue<string>(), "the report asks for the remaining repairs");

        // New work reopens the queue.
        File.WriteAllText(page, File.ReadAllText(page).Replace("the stored value", "the saved value", StringComparison.Ordinal));
        var failedGate = Invoke(h, repo, [.. queue, "--json", "--quiet"]).Json;
        h.Equal("work-remaining", failedGate["nextAction"]!["state"]!.GetValue<string>(), "a gate that finds stale evidence sends the work back to the queue");
        h.Contains("loop-session/ledger.json --next-packet", failedGate["nextAction"]!["command"]!.GetValue<string>(), "the gate keeps the same ledger");
        var reopened = Invoke(h, repo, [.. queue, "--next-packet", "--quiet"]).Json;
        h.Equal("review", Text(reopened, "phase"), "an edited example re-enters the queue");
        h.Equal(1, Examples(reopened).Count, "only the edited example re-enters");
        h.Equal(0, Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(ledger))!, "*.tmp-*").Length, "ledger writes leave no temporary files");
        h.False(File.Exists(ledger + ".lock"), "the lock is released");
    }

    private static void LargeRepositoryStartsWithBoundedOutput(DocfxTestHost h, string repo)
    {
        CreateRepository(repo, projects: 38, examplesPerProject: 15);
        var elapsed = Stopwatch.StartNew();
        var first = Invoke(h, repo, "--operation", "repair-csrun", "--behavioral-ledger", Path.Combine(repo, "..", "large-session", "ledger.json"), "--next-packet");
        h.Equal(0, first.ExitCode, "a large repository issues work: " + first.StdErr);
        h.Equal(570, Number(first.Json, "examples"), "the scope is the whole repository");
        h.Equal(570, Number(first.Json, "unreviewed"), "nothing is assumed to be reviewed");
        h.True(Examples(first.Json).Count is >= 1 and <= 15, "the first packet is bounded");
        h.True(first.StdOut.Length < 32_000, $"the packet stays small ({first.StdOut.Length})");
        h.True(elapsed.Elapsed < TimeSpan.FromMinutes(1), $"the first packet is issued quickly ({elapsed.Elapsed})");
        h.Contains("--uid=", Text(first.Json["commands"]!, "runActions"), "run-action selectors use one argument per UID");

        var init = Invoke(h, repo, "--operation", "repair-csrun", "--init-behavioral-ledger", Path.Combine(repo, "..", "large-init", "ledger.json"), "--json", "--quiet");
        h.Equal(1, init.ExitCode, "initialization is still incomplete");
        h.Equal(570, init.Json["summary"]!["examplesUnreviewed"]!.GetValue<int>(), "bounded output keeps the full counts");
        h.Equal(570, init.Json["summary"]!["remainingDiagnosticsByCode"]!["BEHAVIORAL_REVIEW_INCOMPLETE"]!.GetValue<int>(), "bounded output keeps the full diagnostic counts");
        h.Equal(10, init.Json["errors"]!.AsArray().Count(e => Text(e!, "code") == "BEHAVIORAL_REVIEW_INCOMPLETE"), "repeated diagnostics are bounded");
        h.True(init.Json["omittedFromOutput"]!.AsArray().Count > 0, "omissions are listed");
        h.True(init.StdOut.Length < 150_000, $"the initialization report stays readable ({init.StdOut.Length})");
        h.Equal("work-remaining", init.Json["nextAction"]!["state"]!.GetValue<string>(), "initialization names the next work");
    }

    private static CliResult Save(DocfxTestHost h, string repo, string[] queue, List<JsonObject> examples)
    {
        var reviews = new JsonArray(examples.Select(e => (JsonNode)new JsonObject
        {
            ["exampleId"] = Text(e, "exampleId"),
            ["revision"] = Text(e, "revision"),
            ["documentedOperation"] = "Synthetic documented operation",
            ["consumerScenario"] = "Synthetic consumer scenario",
            ["authoritativeEvidence"] = "src/Synthetic.cs: deterministic double for queue mechanics",
            ["expectedObservation"] = "Synthetic expected observation",
            ["actualObservation"] = "Synthetic actual observation",
            ["executionCommand"] = "dotnet run synthetic.cs",
            ["disposition"] = "verified-behavior"
        }).ToArray());
        var path = Path.Combine(repo, "..", "reviews.json");
        File.WriteAllText(path, new JsonObject { ["reviews"] = reviews }.ToJsonString());
        return Invoke(h, repo, [.. queue, "--record-reviews", path]);
    }

    private static List<JsonObject> Examples(JsonObject response) => response["packet"]!["examples"]!.AsArray().Select(e => e!.AsObject()).ToList();

    private static string Text(JsonNode node, string name) => node[name]!.GetValue<string>();

    private static int Number(JsonObject response, string name) => response["progress"]![name]!.GetValue<int>();

    internal static void CreateRepository(string repo, int projects, int examplesPerProject)
    {
        void Write(string path, string content)
        {
            var full = Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content.Replace("\r\n", "\n"), new UTF8Encoding(false));
        }

        Write(".docfx/docfx.json", $$"""
            {
              "metadata": [ { "src": [ { "files": ["**/*.csproj"], "src": "../src" } ], "dest": "api" } ],
              "build": {
                "content": [ { "files": ["api/**/*.yml"], "exclude": ["api/namespaces/**", "api/types/**"] } ],
                "overwrite": [ { "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] } ],
                "dest": "_site",
                "template": ["default", "modern"]
              }
            }
            """);
        Write(".docfx/includes/availability.md", "Available on .NET 10.0.\n");
        for (var p = 0; p < projects; p++)
        {
            var ns = $"Acme.P{p:00}";
            Write($"src/{ns}/{ns}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <GenerateDocumentationFile>true</GenerateDocumentationFile>
                  </PropertyGroup>
                </Project>
                """);
            Write($".docfx/api/namespaces/{ns}.md", $"""
                ---
                uid: {ns}
                summary: *content
                ---
                The `{ns}` namespace stores small values for command-line reports and gives them back unchanged. Use it when a report needs a value without external dependencies. Start with `Box00`.

                [!INCLUDE [availability](../../includes/availability.md)]
                """);
            for (var e = 0; e < examplesPerProject; e++)
            {
                var type = $"Box{e:00}";
                Write($"src/{ns}/{type}.cs", $$"""
                    namespace {{ns}};

                    /// <summary>Stores a value for a report.</summary>
                    public sealed class {{type}}
                    {
                        /// <summary>Returns the value plus a fixed offset.</summary>
                        public int Read(int value) => value + {{e}};
                    }
                    """);
                Write($".docfx/api/types/{ns}.{type}.md", $$"""
                    ---
                    uid: {{ns}}.{{type}}
                    example:
                    - *content
                    ---
                    The following program creates a `{{type}}`, reads `3`, and prints the value to standard output.

                    ```csharp
                    // Program.cs
                    using System;
                    using {{ns}};

                    var box = new {{type}}();
                    Console.WriteLine($"Value={box.Read(3)}");
                    ```
                    """);
            }
        }
    }
}
