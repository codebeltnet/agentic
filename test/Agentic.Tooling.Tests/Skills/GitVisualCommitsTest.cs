using System.Diagnostics;
using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.GitVisualCommits;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Deterministic in-process unit tests for <see cref="CommitRules"/> (subject, summary, and trailer verification)
/// plus representative out-of-process CLI, Git, and observability integration tests for <c>validate-commit</c>.
/// </summary>
public sealed class GitVisualCommitsTest(ITestOutputHelper output) : Test(output)
{
    private static readonly IReadOnlyList<int[]> EmojiRanges = CommitRules.ReadEmojiRanges();

    private static readonly Dictionary<string, string> MockGitHubAnswers = new(StringComparer.Ordinal)
    {
        ["user/12345"] = """{"login":"janedoe","type":"User"}""",
        ["user/223556219"] = """{"login":"Copilot","type":"Bot"}""",
        ["user/99999"] = """{"login":"otheruser","type":"User"}""",
        ["user/77777"] = """{"login":"migrated","type":"Mannequin"}""",
        ["users/janedoe"] = """{"login":"janedoe","type":"User","email":"jane@example.com"}""",
        ["users/a"] = """{"login":"a","type":"User","email":"ambiguous@example.com"}""",
        ["users/b"] = """{"login":"b","type":"User","email":"ambiguous@example.com"}""",
        ["users/mismatch"] = """{"login":"mismatch","type":"User","email":"different@example.com"}""",
        ["search/users?q=jane%40example.com%20in%3Aemail"] = """{"total_count":1,"items":[{"login":"janedoe"}]}""",
        ["search/users?q=mismatch%40example.com%20in%3Aemail"] = """{"total_count":1,"items":[{"login":"mismatch"}]}""",
        ["search/users?q=noreply%40anthropic.com%20in%3Aemail"] = """{"total_count":0,"items":[]}""",
        ["search/users?q=noreply%40freebuff.dev%20in%3Aemail"] = """{"total_count":0,"items":[]}""",
        ["search/users?q=ambiguous%40example.com%20in%3Aemail"] = """{"total_count":2,"items":[{"login":"a"},{"login":"b"}]}""",
    };

    public static TheoryData<string, bool> ValidSubjects => new()
    {
        { "💬 update changelog for v10.0.10", false },
        { "🐛 handle OAuth callback failure", false },
        { "🐛 fix: handle missing release tag", true },
        { "💬 " + new string('a', 68), false },
        { "💰 update finance records", false },
        { "🪙 update finance records", false },
        { "💴 update finance records", false },
        { "💵 update finance records", false },
        { "💶 update finance records", false },
        { "💷 update finance records", false },
        { "💸 update finance records", false },
        { "💳 update finance records", false },
        { "🧾 update finance records", false },
        { "💹 update finance records", false },
        { "📋 update finance records", false },
        { "🧑🏽‍💻 update finance records", false },
        { "🇩🇰 update finance records", false },
        { "1️⃣ update finance records", false },
        { "⚡ update finance records", false },
        { "‼️ update budget", false },
        { "⁉️ update budget", false },
        { "‼ update budget", false },
        { "⁉ update budget", false },
        { "➕ update budget", false },
        { "#️⃣ update budget", false },
        { "*️⃣ update budget", false },
        { "⬆️ update Microsoft.Testing.Platform to 2.5.3", false },
        { "⬇️ downgrade Microsoft.EntityFrameworkCore to 10.0.0", false },
        { "🐛 guard against null input in RequestParser", false },
        { "📝 document installation prerequisites in README.md", false },
        { "♻️ extract InvoiceTotalCalculator from OrderService", false },
        { "⚡️ pool ArrayBufferWriter in JsonStreamSerializer", false },
        { "✅ add unit tests for OrderService discount edge cases", false },
        { "👷 cache NuGet packages in verify.yml workflow", false },
        { "🔒️ reject external redirect URLs in AuthController", false },
        { "🍱 refresh hero banner and icon branding assets", false },
        { "🔥 remove obsolete LegacyXmlFormatter and registration", false },
        { "🔧 align timeout defaults in appsettings.Production.json", false },
        { "✨ add HealthExportEndpoint for service diagnostics", false },
        { "⬆️ " + new string('a', 68), false },
    };

    public static TheoryData<string, bool, string> InvalidSubjects => new()
    {
        { "+ update budget", false, "one Unicode emoji sequence" },
        { "+️ update budget", false, "one Unicode emoji sequence" },
        { "∑ update budget", false, "one Unicode emoji sequence" },
        { "♜ update budget", false, "one Unicode emoji sequence" },
        { "$ update budget", false, "one Unicode emoji sequence" },
        { "1 update budget", false, "one Unicode emoji sequence" },
        { "# update budget", false, "one Unicode emoji sequence" },
        { "* update budget", false, "one Unicode emoji sequence" },
        { "money update budget", false, "one Unicode emoji sequence" },
        { ":moneybag: update budget", false, "one Unicode emoji sequence" },
        { "💰💸 update budget", false, "one Unicode emoji sequence" },
        { "📋 Update CHANGELOG for v10.0.10 with dependency and tooling updates", false, "lowercase letter" },
        { "💬 Update changelog", false, "lowercase letter" },
        { "💬  update changelog", false, "exactly one ASCII space" },
        { "💬 " + new string('a', 69), false, "the maximum is 70" },
        { "💬 docs: update changelog", false, "prefix is forbidden" },
        { "🐛 feat: handle missing release tag", true, "Prefix 'feat:' is not allowed" },
        { "💬 update changelog\nsecond line", false, "exactly one line" },
        { "💬 update changelog ", false, "leading or trailing whitespace" },
        { "🐛 handle missing tag", true, "Combo mode requires" },
        { "🧪 ValidateSkillTemplates coverage", false, "Description must begin with a lowercase letter." },
        { "⬆️ " + new string('a', 69), false, "the maximum is 70" },
        { "```text\n⬆️ update Microsoft.Testing.Platform to 2.5.3\n```", false, "exactly one line" },
        { "`⬆️ update Microsoft.Testing.Platform to 2.5.3`", false, "one Unicode emoji sequence" },
        { "- ⬆️ update Microsoft.Testing.Platform to 2.5.3", false, "one Unicode emoji sequence" },
        { "# ⬆️ update Microsoft.Testing.Platform to 2.5.3", false, "one Unicode emoji sequence" },
    };

    [Theory]
    [MemberData(nameof(ValidSubjects))]
    public void CheckSubject_ShouldAcceptValidSubjects(string subject, bool prefixRequired)
    {
        var (errors, result) = CommitRules.CheckSubject(subject, prefixRequired, EmojiRanges);

        Assert.Empty(errors);
        Assert.True(result["Valid"]!.GetValue<bool>());
        Assert.Equal(subject, result["Subject"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(InvalidSubjects))]
    public void CheckSubject_ShouldRejectInvalidSubjects(string subject, bool prefixRequired, string expectedError)
    {
        var (errors, _) = CommitRules.CheckSubject(subject, prefixRequired, EmojiRanges);

        Assert.NotEmpty(errors);
        Assert.Contains(errors, error => error.Contains(expectedError, StringComparison.OrdinalIgnoreCase));
    }

    public static TheoryData<string[], bool, int> ValidSummaries => new()
    {
        {
            [
                "✨ add validate-commit summary capability",
                "🧪 add ValidateSkillTemplates coverage",
                "📝 refresh README.md install steps",
                "🐛 handle OAuth callback failure",
                "💬 update CHANGELOG for v0.16.1",
                "⬆️ bump .NET SDK to 10.0.200",
            ],
            false,
            6
        },
        {
            [
                "🧪 ValidateSkillTemplates covers new contracts",
                "📝 README.md explains installation",
                "⬆️ .NET SDK moves to 11",
            ],
            false,
            3
        },
        { ["📝 docs: README.md explains installation"], true, 1 },
        { ["💬 " + new string('a', 70)], false, 1 },
        { ["🐛 fix: handle missing release tag", "📝 docs: clarify step 2"], true, 2 },
    };

    public static TheoryData<string[], bool, string[]> InvalidSummaries => new()
    {
        { ["📝 clarify step 2\n♻️ consolidate scope rules"], false, ["Line 1: Line must be exactly one line."] },
        { ["📝 clarify step 2", "💬 " + new string('a', 71)], false, ["Line 2: Line is 73 characters; the maximum is 72."] },
        { ["📝 Update docs"], false, ["Line 1: Description must begin with a lowercase letter or a case-sensitive identifier"] },
        { ["📝 Update, simplify and document rules"], false, ["Line 1: Description must begin with a lowercase letter or a case-sensitive identifier"] },
        { ["📝 clarify step 2", "- add thing"], false, ["Line 2: Line must begin with one Unicode emoji sequence"] },
        { ["📝 clarify step 2", "", "♻️ consolidate scope rules"], false, ["Line 2: Line must use the exact form"] },
        { ["📝 docs: clarify step 2"], false, ["Line 1: A conventional prefix is forbidden"] },
        { ["📝 Update docs", "♻️ consolidate scope rules", "add thing"], false, ["Line 1:", "Line 3:"] },
    };

    [Theory]
    [MemberData(nameof(ValidSummaries))]
    public void CheckSummary_ShouldAcceptValidSummaries(string[] lines, bool prefixRequired, int expectedCount)
    {
        var (errors, result) = CommitRules.CheckSummary(lines, prefixRequired, EmojiRanges);

        Assert.Empty(errors);
        Assert.True(result["Valid"]!.GetValue<bool>());
        Assert.Equal(expectedCount, result["LineCount"]!.GetValue<int>());
        Assert.Equal(CommitRules.SummaryMaxLength, result["MaxLength"]!.GetValue<int>());
    }

    [Theory]
    [MemberData(nameof(InvalidSummaries))]
    public void CheckSummary_ShouldReportEveryInvalidLine(string[] lines, bool prefixRequired, string[] expectedErrors)
    {
        var (errors, _) = CommitRules.CheckSummary(lines, prefixRequired, EmojiRanges);

        Assert.NotEmpty(errors);
        var joined = string.Join('\n', errors);
        foreach (var expected in expectedErrors)
        {
            Assert.Contains(expected, joined, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("🐛 fix parser edge case\n\nPreserve empty trailing segments.", 0)]
    [InlineData("", 0)]
    [InlineData("🐛 fix parser\n\nCo-Authored-By: Claude <noreply@anthropic.com>", 1)]
    [InlineData("🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>\nCo-Authored-By: Claude <noreply@anthropic.com>", 2)]
    public void GetTrailerLines_ShouldExtractCoAuthoredByTrailersCaseInsensitively(string message, int expectedCount)
    {
        Assert.Equal(expectedCount, CommitRules.GetTrailerLines(message).Count);
    }

    [Theory]
    [InlineData("Co-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>", "janedoe")]
    [InlineData("Co-authored-by: Jane Doe <janedoe@users.noreply.github.com>", "janedoe")]
    [InlineData("Co-authored-by: Jane Doe <jane@example.com>", "janedoe")]
    public async Task VerifyTrailersAsync_ShouldAllowVerifiedGitHubUsers(string trailer, string expectedLogin)
    {
        var (errors, verified) = await CommitRules.VerifyTrailersAsync([trailer], MockLookupAsync);

        Assert.Empty(errors);
        var entry = Assert.Single(verified);
        Assert.Equal(expectedLogin, entry!["Login"]!.GetValue<string>());
        Assert.Equal("User", entry["Type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>", new[] { "GitHub Bot", "@Copilot", "remove this trailer" })]
    [InlineData("Co-Authored-By: Claude <noreply@anthropic.com>", new[] { "could not be deterministically resolved", "remove this trailer" })]
    [InlineData("Co-Authored-By: Freebuff <noreply@freebuff.dev>", new[] { "could not be deterministically resolved", "remove this trailer" })]
    [InlineData("Co-authored-by: Migrated <77777+migrated@users.noreply.github.com>", new[] { "GitHub Mannequin", "remove this trailer" })]
    [InlineData("Co-authored-by: Jane <99999+janedoe@users.noreply.github.com>", new[] { "does not match", "remove this trailer" })]
    [InlineData("Co-authored-by: Mismatch <mismatch@example.com>", new[] { "does not match the verified public email", "remove this trailer" })]
    [InlineData("Co-authored-by: Ambiguous <ambiguous@example.com>", new[] { "matched multiple GitHub accounts and is ambiguous", "remove this trailer" })]
    [InlineData("Co-authored-by: Claude", new[] { "Malformed Co-authored-by trailer" })]
    public async Task VerifyTrailersAsync_ShouldRejectUnverifiedBotAmbiguousAndMalformedTrailers(string trailer, string[] expectedFragments)
    {
        var (errors, _) = await CommitRules.VerifyTrailersAsync([trailer], MockLookupAsync);

        var joined = string.Join('\n', errors);
        foreach (var fragment in expectedFragments)
        {
            Assert.Contains(fragment, joined, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task VerifyTrailersAsync_ShouldFailClosedWhenLookupThrowsAndWhenAnyTrailerFails()
    {
        var (throwingErrors, _) = await CommitRules.VerifyTrailersAsync(
            ["Co-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>"],
            _ => throw new InvalidOperationException("gh: authentication required"));
        Assert.Contains(throwingErrors, e => e.Contains("could not be verified", StringComparison.OrdinalIgnoreCase));

        var (mixedErrors, _) = await CommitRules.VerifyTrailersAsync(
            [
                "Co-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>",
                "Co-Authored-By: Claude <noreply@anthropic.com>",
            ],
            MockLookupAsync);
        Assert.Contains(mixedErrors, e => e.Contains("could not be deterministically resolved", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(new[] { "lint" }, "Unknown command 'lint'")]
    [InlineData(new[] { "subject", "--subject", "💬 update", "--force" }, "Unknown option '--force'")]
    [InlineData(new[] { "subject" }, "Missing --subject")]
    [InlineData(new[] { "summary" }, "Missing --line")]
    [InlineData(new[] { "subject", "--subject", "💬 update", "--prefix-mode", "Maybe" }, "Forbidden or Required")]
    [InlineData(new[] { "trailers", "--message", "x", "--commit", "HEAD" }, "exactly one of --message or --commit")]
    [InlineData(new[] { "trailers", "--message" }, "needs a value")]
    public async Task Cli_ShouldRejectInvalidArgumentsWithoutWritingStdout(string[] arguments, string expectedError)
    {
        using var state = new TempDirectory();
        var result = await RunCliAsync(arguments, state.Path, "never", state.Path);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(result.Stdout.Trim());
        Assert.Contains(expectedError, result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(state.File("gh-calls.log")));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldForbidTrailersByDefaultAndFailClosedWhenGhIsMissing()
    {
        using var state = new TempDirectory();
        const string message = "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>";

        var forbidden = await RunCliAsync(["trailers", "--message", message], state.Path, "never", state.Path);
        Assert.NotEqual(0, forbidden.ExitCode);
        Assert.Contains("forbidden by default", forbidden.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(state.File("gh-calls.log")));

        var missingGh = await RunCliAsync(["trailers", "--message", message, "--allow-verified-co-authors"], state.Path, "missing", state.Path);
        Assert.NotEqual(0, missingGh.ExitCode);
        Assert.Contains("gh) is unavailable", missingGh.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldValidateCommitHeadCleanInjectedTrailerAndUnknownRef()
    {
        var ct = TestContext.Current.CancellationToken;
        using var root = new TempDirectory();
        var repo = Directory.CreateDirectory(root.File("repository")).FullName;

        async Task GitAsync(params string[] args)
        {
            var r = await SkillScript.RunAsync("git", args, repo, CreateGitEnv(root.Path), ct);
            Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        }

        await GitAsync("init", "-q");
        File.WriteAllText(Path.Combine(repo, "sample.txt"), "one");
        await GitAsync("add", "sample.txt");
        await GitAsync("commit", "-q", "-m", "📝 add sample file", "-m", "Keep commit body free of trailers.");

        // Run from another folder so --repository-path must select the repository.
        var clean = await RunCliAsync(["trailers", "--commit", "HEAD", "--repository-path", repo], root.Path, "never", root.Path);
        Assert.Equal(0, clean.ExitCode);
        var json = JsonNode.Parse(clean.Stdout)!;
        Assert.True(json["Valid"]!.GetValue<bool>());
        Assert.Equal(0, json["TrailerCount"]!.GetValue<int>());

        File.WriteAllText(Path.Combine(repo, "sample.txt"), "two");
        await GitAsync("add", "sample.txt");
        await GitAsync("commit", "-q", "-m", "🐛 update sample file", "-m", "Injected trailer test.\n\nCo-Authored-By: Claude <noreply@anthropic.com>");

        var injected = await RunCliAsync(["trailers", "-Commit", "HEAD"], repo, "never", root.Path);
        Assert.NotEqual(0, injected.ExitCode);
        Assert.Contains("forbidden by default", injected.Stderr, StringComparison.Ordinal);

        var unknown = await RunCliAsync(["trailers", "--commit", "no-such-ref"], repo, "never", root.Path);
        Assert.NotEqual(0, unknown.ExitCode);
        Assert.Contains("Failed to read commit message for 'no-such-ref'", unknown.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldEmitObservabilityProgressQuietHeartbeatsAndTimeout()
    {
        using var state = new TempDirectory();
        const string verifiedMessage = "🐛 fix parser\n\nCo-authored-by: Jane Doe <12345+janedoe@users.noreply.github.com>";

        var progressPath = state.File("progress.json");
        var ok = await RunCliAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--progress-file", progressPath], state.Path, "mock", state.Path);
        Assert.Equal(0, ok.ExitCode);
        Assert.True(JsonNode.Parse(ok.Stdout)?["Valid"]?.GetValue<bool>());
        foreach (var marker in new[] { "[START]", "[PROGRESS]", "[COMPLETE]", "progressFile=" })
        {
            Assert.Contains(marker, ok.Stderr, StringComparison.Ordinal);
        }

        Assert.DoesNotContain('\u001b', ok.Stderr);
        var snapshot = JsonNode.Parse(File.ReadAllText(progressPath))!;
        Assert.Equal("codebeltnet/agentic/progress/1", (string?)snapshot["schema"]);
        Assert.Equal("succeeded", (string?)snapshot["state"]);
        Assert.Null(snapshot["staleAfterUtc"]);
        Assert.Equal(1, (int?)snapshot["counts"]?["completed"]);

        var quiet = await RunCliAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--quiet", "--progress-file", state.File("quiet.json")], state.Path, "mock", state.Path);
        Assert.Equal(0, quiet.ExitCode);
        Assert.Equal(ok.Stdout, quiet.Stdout);
        Assert.DoesNotContain("[START]", quiet.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("[PROGRESS]", quiet.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("[HEARTBEAT]", quiet.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", quiet.Stderr, StringComparison.Ordinal);

        var failPath = state.File("failed.json");
        var failed = await RunCliAsync(["trailers", "--message", verifiedMessage, "--progress-file", failPath], state.Path, "never", state.Path);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("forbidden by default", failed.Stderr, StringComparison.Ordinal);
        Assert.Contains("[FAILED]", failed.Stderr, StringComparison.Ordinal);
        Assert.Equal("failed", (string?)JsonNode.Parse(File.ReadAllText(failPath))?["state"]);

        var foreign = state.File("foreign.json");
        File.WriteAllText(foreign, """{"mine":true}""");
        var foreignRun = await RunCliAsync(["trailers", "--message", verifiedMessage, "--progress-file", foreign], state.Path, "never", state.Path);
        Assert.NotEqual(0, foreignRun.ExitCode);
        Assert.Equal("""{"mine":true}""", File.ReadAllText(foreign));

        var slow = await RunCliAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--heartbeat-seconds", "1", "--progress-file", state.File("slow.json")], state.Path, "slow", state.Path);
        Assert.Equal(0, slow.ExitCode);
        Assert.Contains("[HEARTBEAT]", slow.Stderr, StringComparison.Ordinal);

        var noBeat = await RunCliAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--heartbeat-seconds", "1", "--no-heartbeat", "--progress-file", state.File("nobeat.json")], state.Path, "slow", state.Path);
        Assert.Equal(0, noBeat.ExitCode);
        Assert.DoesNotContain("[HEARTBEAT]", noBeat.Stderr, StringComparison.Ordinal);

        var timeoutPath = state.File("timeout.json");
        var clock = Stopwatch.StartNew();
        var timedOut = await RunCliAsync(["trailers", "--message", verifiedMessage, "--allow-verified-co-authors", "--timeout-seconds", "3", "--heartbeat-seconds", "1", "--progress-file", timeoutPath], state.Path, "hang", state.Path);
        Assert.NotEqual(0, timedOut.ExitCode);
        Assert.Empty(timedOut.Stdout.Trim());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"Timeout took too long: {clock.Elapsed}");
        Assert.Contains("[HEARTBEAT]", timedOut.Stderr, StringComparison.Ordinal);
        Assert.Contains("[FAILED]", timedOut.Stderr, StringComparison.Ordinal);
        Assert.Contains("timed out", timedOut.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("failed", (string?)JsonNode.Parse(File.ReadAllText(timeoutPath))?["state"]);
    }

    private static Task<JsonNode?> MockLookupAsync(string endpoint) =>
        MockGitHubAnswers.TryGetValue(endpoint, out var answer)
            ? Task.FromResult(JsonNode.Parse(answer))
            : throw new InvalidOperationException($"HTTP 404 Not Found for {endpoint}");

    private static readonly string DotnetExecutable = Agentic.Tooling.Execution.ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

    private static Task<SkillScriptResult> RunCliAsync(string[] arguments, string directory, string resolver, string state)
    {
        var env = CreateGitEnv(state);
        var noGh = Directory.CreateDirectory(Path.Combine(state, "no-gh")).FullName;
        var fakeGhDir = Path.GetDirectoryName(FakeGitHubExecutable())!;
        env["PATH"] = resolver == "missing" ? noGh : fakeGhDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        env["COMMIT_TEST_STATE"] = state;
        env["COMMIT_TEST_RESOLVER"] = resolver;
        return SkillScript.RunAsync(DotnetExecutable, [.. AgenticCli.Command("validate-commit"), .. arguments], directory, env, TestContext.Current.CancellationToken);
    }

    private static Dictionary<string, string> CreateGitEnv(string state)
    {
        var config = Path.Combine(state, "gitconfig");
        if (!File.Exists(config))
        {
            File.WriteAllText(config, "[user]\n\tname = Test User\n\temail = test@example.com\n[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n[core]\n\tautocrlf = false\n");
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_CONFIG_GLOBAL"] = config,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
        };
    }

    private static string FakeGitHubExecutable()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var tfm = output.Name;
        var configuration = output.Parent!.Name;
        var testRoot = output.Parent.Parent!.Parent!.Parent!.FullName;
        var name = OperatingSystem.IsWindows() ? "gh.exe" : "gh";
        var path = Path.Combine(testRoot, "Agentic.Tooling.FakeGitHub", "bin", configuration, tfm, name);
        return File.Exists(path) ? path : throw new FileNotFoundException("Build Agentic.Tooling.FakeGitHub first.", path);
    }
}
